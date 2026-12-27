using System.Drawing;
using Encoder = System.Drawing.Imaging.Encoder;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using Glide.Core;
using static Glide.App.Native;

namespace Glide.App;

/// <summary>The real Windows desktop behind the agent.</summary>
internal sealed class Desktop(Func<GlideSettings> settings, Overlay overlay) : IDesktop
{
    private readonly Uia uia = new();
    private volatile nint lastExternal;

    /// <summary>Called with a point about to be clicked, so Glide's own bar can get out of the way.</summary>
    public Action<Pt> StepAside { get; set; } = _ => { };

    /// <summary>Remembers the user's window whenever Glide's own bar takes the focus.</summary>
    public void ForegroundChanged(nint w) { if (w != 0 && !IsOurs(w) && Launcher.IsAppWindow(w)) lastExternal = w; }

    /// <summary>The window the user means: the one in front, or the one that was before Glide's bar.</summary>
    private nint Target()
    {
        var w = GetForegroundWindow();
        if (w != 0 && !IsOurs(w)) return w;
        return lastExternal != 0 && IsWindow(lastExternal) ? lastExternal : OpenWindows().FirstOrDefault(Launcher.IsAppWindow);
    }

    public (string App, string Process) Front() => AppOf(Target());

    public async Task<Core.Screen> Observe(ScreenshotMode mode, int maxWidth, CancellationToken ct)
    {
        var read = Task.Run(() => Read(mode, maxWidth), ct);
        // An app that doesn't answer must not hang the assistant: go by the picture then.
        if (await Task.WhenAny(read, Task.Delay(6000, ct)) == read) return await read;
        ct.ThrowIfCancellationRequested();
        return await Task.Run(() => Assemble(Target(), [], true, mode != ScreenshotMode.Never, maxWidth), ct);
    }

    private Core.Screen Read(ScreenshotMode mode, int maxWidth)
    {
        var w = Target();
        if (w == 0) return Assemble(w, [], false, mode != ScreenshotMode.Never, maxWidth);
        int pid = Pid(w);
        var popups = OpenWindows().TakeWhile(x => x != w).Where(x => Pid(x) == pid && Frame(x) is { W: > 8, H: > 8 }).Take(4).ToList();
        var (elements, truncated) = uia.Read(w, popups);
        return Assemble(w, elements, truncated, mode == ScreenshotMode.Always || (mode == ScreenshotMode.WhenSparse && elements.Count < Agent.SparseElements), maxWidth);
    }

    private static Core.Screen Assemble(nint w, List<Element> elements, bool truncated, bool screenshot, int maxWidth)
    {
        var (app, process) = AppOf(w);
        var canvas = Canvas.Fit(MonitorArea(w), maxWidth);
        return new Core.Screen
        {
            App = app, Process = process, Pid = w == 0 ? 0 : Pid(w), Window = w == 0 ? "" : Title(w), Canvas = canvas, Elements = elements, Truncated = truncated,
            Cursor = Input.Position, Jpeg = screenshot ? Capture(canvas) : null,
            RunningApps = OpenWindows().Where(Launcher.IsAppWindow).Select(x => AppOf(x).App).Where(n => n.Length > 0).Distinct().ToList(),
        };
    }

    /// <summary>A picture of the monitor at the canvas's size. Glide's own windows are left out by Windows itself.</summary>
    internal static byte[]? Capture(Canvas canvas)
    {
        try
        {
            var a = canvas.Area;
            using var full = new Bitmap((int)a.W, (int)a.H, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(full)) g.CopyFromScreen((int)a.X, (int)a.Y, 0, 0, full.Size);
            using var small = new Bitmap(canvas.Width, canvas.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(small)) { g.InterpolationMode = InterpolationMode.HighQualityBilinear; g.DrawImage(full, 0, 0, small.Width, small.Height); }
            using var stream = new MemoryStream();
            using var quality = new EncoderParameters(1) { Param = { [0] = new EncoderParameter(Encoder.Quality, 72L) } };
            small.Save(stream, ImageCodecInfo.GetImageEncoders().First(c => c.MimeType == "image/jpeg"), quality);
            return stream.ToArray();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or ArgumentException or ExternalException) { return null; } // Locked, or a permission prompt.
    }

    public Task<Element?> Live(int id, CancellationToken ct) => Task.Run(() => uia.Live(id), ct);
    public Task<Element?> LiveFocus(CancellationToken ct) => Task.Run(uia.Focused, ct);
    public Task<Element?> DefaultButton(CancellationToken ct) => Task.Run(uia.DefaultButton, ct);
    public Task<bool> Focus(int id, CancellationToken ct) => Task.Run(() => uia.Focus(id), ct);

    public async Task PrepareKeyboard(CancellationToken ct)
    {
        await Input.ModifiersReleased(ct);
        var w = Target();
        if (w == 0) throw new StepFailedException("no window is open to type into");
        if (!await Task.Run(() => Launcher.BringToFront(w), ct)) throw new StepFailedException($"{AppOf(w).App} didn't come to the front, so keys would go elsewhere");
    }

    private Task Travel(Pt to, CancellationToken ct) { StepAside(to); return Input.Travel(to, settings().PointerTravel, ct); }

    public async Task Click(Pt at, MouseButton button, int count, Mods mods, CancellationToken ct)
    {
        await Input.ModifiersReleased(ct);
        await Travel(at, ct);
        await Input.Click(button, count, mods, ct);
        await Task.Delay(40, ct);
    }

    public Task Move(Pt at, CancellationToken ct) => Travel(at, ct);

    public async Task Drag(Pt from, Pt to, CancellationToken ct)
    {
        await Travel(from, ct);
        StepAside(to);
        await Input.Drag(to, TimeSpan.FromSeconds(Math.Max(0.2, settings().PointerTravel.TotalSeconds * 1.5)), ct);
    }

    public async Task Scroll(Pt? at, int dx, int dy, CancellationToken ct)
    {
        // The wheel goes to whatever is under the pointer, which may be Glide's bar or another window.
        var target = Target();
        var p = at ?? (Frame(target).Contains(Input.Position) ? Input.Position : Frame(target).Center);
        await Travel(p, ct);
        await Input.Scroll(dx, dy, ct);
    }

    public Task Type(string text, CancellationToken ct) => Input.Type(text, ct);
    public async Task Press(KeyCombo combo, CancellationToken ct) { await Input.Press(combo, ct); await Task.Delay(25, ct); }

    public Task<string> Open(string what, Func<string, Task> approve, CancellationToken ct) => Launcher.Open(what, approve, url => LoadInTab(url, ct), ct);

    /// <summary>Like typing in the address bar, so "open YouTube" and then "play a video" stay in one tab.</summary>
    private async Task<bool> LoadInTab(string url, CancellationToken ct)
    {
        if (!KnownApps.Browsers.Contains(Front().Process)) return false;
        await PrepareKeyboard(ct);
        await Press(new KeyCombo(Mods.Ctrl, "l"), ct);
        for (int i = 0; ; i++)
        {
            if (await LiveFocus(ct) is { Role: "field" or "combobox" }) break;
            if (i == 10) return false;
            await Task.Delay(40, ct);
        }
        await Input.Type(url, ct);
        // Delete drops the browser's own completion, so exactly this address loads.
        await Press(new KeyCombo(Mods.None, "delete"), ct);
        await Press(new KeyCombo(Mods.None, "enter"), ct);
        return true;
    }

    public void Show(DrawKind kind, Box? around, IReadOnlyList<Pt> points, string? label, string? color) => overlay.Add(kind, around, points, label, color);
    public void ClearDrawings() => overlay.Clear();
}
