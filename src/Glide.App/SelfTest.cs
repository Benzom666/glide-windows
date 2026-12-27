using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Glide.Core;

namespace Glide.App;

/// <summary>
/// <c>Glide.exe --self-test report.txt</c>: drives a real Windows desktop (Notepad and a message box) with the same code
/// the assistant uses, with a scripted stand-in for Claude. It types and clicks, so don't use the PC while it runs.
/// </summary>
internal static class SelfTest
{
    private sealed class Script(params string[] replies) : IClaudeSession
    {
        private int next;
        public readonly List<string> Got = [];
        public bool IsRunning { get; private set; }
        public void Start(GlideSettings settings) => IsRunning = true;
        public void Stop() => IsRunning = false;
        public void Interrupt() { }
        public ClaudeTurn Send(string text, byte[]? jpeg)
        {
            Got.Add(text);
            var turn = new ClaudeTurn();
            var reply = next < replies.Length ? replies[next++] : "done";
            turn.Post(new ClaudeEvent.MessageStart());
            turn.Post(new ClaudeEvent.TextDelta(reply));
            turn.Post(new ClaudeEvent.MessageStop());
            turn.Post(new ClaudeEvent.Result(false, reply, 1, false));
            return turn;
        }
    }

    private sealed class Ui : IAgentUI
    {
        public readonly List<string> Asked = [], Errors = [];
        public void PhaseChanged(AgentPhase phase) { }
        public void Activity(string? text) { }
        public void Said(string text) { }
        public void Error(string text) => Errors.Add(text);
        public void TaskStarted(string instruction) { }
        public Task<bool> Confirm(string question, CancellationToken ct) { Asked.Add(question); return Task.FromResult(false); }
    }

    public static int Run(string report)
    {
        var lines = new List<string>();
        int failed = 0;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            try { await Checks(); }
            catch (Exception e) { failed++; lines.Add("FAIL  stopped early: " + e); }
            lines.Add(failed == 0 ? "ALL PASSED" : $"{failed} FAILED");
            File.WriteAllLines(report, lines);
            app.Shutdown();
        };
        app.Run();
        return failed == 0 ? 0 : 1;

        void Check(string name, bool ok, string detail = "") { if (!ok) failed++; lines.Add($"{(ok ? "ok  " : "FAIL")}  {name}{(detail.Length > 0 ? "  [" + detail + "]" : "")}"); }

        async Task Checks()
        {
            var ct = new CancellationTokenSource(TimeSpan.FromMinutes(2)).Token;
            var settings = new GlideSettings { InstantCommands = false };
            var overlay = new Overlay(() => settings);
            var panel = new Panel();
            var desktop = new Desktop(() => settings, overlay) { StepAside = panel.StepAside };
            using var hooks = new Hooks(() => { }, () => { });
            hooks.ForegroundChanged += desktop.ForegroundChanged;
            int userActs = 0;
            hooks.UserActed += () => userActs++;
            Check("Ctrl+Alt+Space can be registered", hooks.CallRegistered);

            var apps = await Launcher.StartMenu();
            Check("reads the Start menu's apps", apps.Count > 5, $"{apps.Count} apps");

            panel.Reveal(true);
            panel.Status("Self-test");
            await Task.Delay(300, ct);
            var said = await desktop.Open("notepad", _ => Task.CompletedTask, ct);
            await Task.Delay(1500, ct);
            Check("opens Notepad", desktop.Front().Process.Contains("notepad"), said);

            var watch = Stopwatch.StartNew();
            var screen = await desktop.Observe(ScreenshotMode.Always, 1280, ct);
            Check("reads Notepad's controls", screen.Elements.Any(e => e.Role == "textarea") && screen.Elements.Any(e => e.Role == "menuitem"), $"{screen.Elements.Count} elements in {watch.ElapsedMilliseconds} ms");
            Check("takes a screenshot", screen.Jpeg is { Length: > 3000 } j && j[0] == 0xFF && j[1] == 0xD8, $"{screen.Jpeg?.Length} bytes, {screen.Canvas.Width}x{screen.Canvas.Height}");
            var editor = screen.Elements.First(e => e.Role == "textarea");

            var before = Pixel(screen);
            overlay.Add(DrawKind.Highlight, editor.Frame, [], "note", "red");
            await Task.Delay(600, ct);
            var during = Pixel(await desktop.Observe(ScreenshotMode.Always, 1280, ct));
            Check("drawings stay out of screenshots", before == during, $"{before} / {during}");
            Check("drawings don't take the focus", desktop.Front().Process.Contains("notepad") && Native.GetForegroundWindow() is var w && !Native.IsOurs(w));
            overlay.Clear();

            string Pixel(Core.Screen s)
            {
                using var bitmap = new System.Drawing.Bitmap(new MemoryStream(s.Jpeg!));
                var p = s.Canvas.ToCanvas(editor.Frame.Center);
                var c = bitmap.GetPixel((int)p.X, (int)p.Y);
                return $"{c.R / 16},{c.G / 16},{c.B / 16}";
            }

            const string words = "Héllo, “Windows” 你好 🙂 C:\\temp";
            var ui = new Ui();
            var script = new Script($"click #{editor.Id}\ntype \"{words.Replace("\\", "\\\\")}\"\nkey enter\ntype \"second line\"\nlook", $"set #{editor.Id} \"replaced\"\nlook", "done");
            await Go(script, ui);
            Check("the agent loop clicks and types into Notepad", script.Got.Count > 1 && script.Got[1].Contains("Héllo") && script.Got[1].Contains("你好 🙂") && script.Got[1].Contains("second line"), Tail(script, 1));
            Check("set replaces a field's text", (await desktop.Live(editor.Id, ct))?.Value?.Trim() == "replaced", (await desktop.Live(editor.Id, ct))?.Value ?? "gone");
            Check("no errors", ui.Errors.Count == 0, string.Join("; ", ui.Errors));
            Check("Glide's own input isn't taken for the user's", userActs == 0, $"{userActs}");

            var at = editor.Frame.Center;
            await desktop.Move(at, ct);
            Check("the pointer lands on the pixel asked for", Math.Abs(Input.Position.X - at.X) <= 1 && Math.Abs(Input.Position.Y - at.Y) <= 1, $"{Input.Position} for {at}");
            await desktop.Press(KeyNames.ParseCombo("ctrl+a")!, ct);
            await desktop.Press(KeyNames.ParseCombo("delete")!, ct);
            await Task.Delay(200, ct);
            Check("shortcuts reach the app", string.IsNullOrWhiteSpace((await desktop.Live(editor.Id, ct))?.Value));

            // A classic message box, whose default button is Yes.
            using var box = Process.Start(new ProcessStartInfo("powershell.exe",
                ["-NoProfile", "-Command", "Add-Type -AssemblyName System.Windows.Forms; exit [int][Windows.Forms.MessageBox]::Show('Permanently delete this file?', 'Glide test', 'YesNo')"])
                { CreateNoWindow = true, UseShellExecute = false })!;
            nint dialog = 0;
            for (int i = 0; i < 100 && dialog == 0; i++) { await Task.Delay(100, ct); dialog = Native.OpenWindows().FirstOrDefault(x => Native.Title(x) == "Glide test"); }
            Launcher.BringToFront(dialog);
            await Task.Delay(400, ct);
            var asked = await desktop.Observe(ScreenshotMode.Never, 1280, ct);
            Check("reads a dialog and its warning", asked.Elements.Any(e => e.Role == "button" && e.Dialog?.Contains("Permanently delete") == true), asked.Window);
            Check("finds the button Enter would press", (await desktop.DefaultButton(ct))?.Label.Replace("&", "") == "Yes", (await desktop.DefaultButton(ct))?.Label ?? "none");
            var careful = new Ui();
            await Go(new Script("key enter\ndone"), careful);
            Check("asks before Enter confirms a deletion, and No leaves it alone", careful.Asked.Count == 1 && !box.HasExited, string.Join("; ", careful.Asked));
            if (asked.Elements.FirstOrDefault(e => e.Role == "button" && e.Label.Contains("No")) is { } no) await desktop.Click(no.Frame.Center, MouseButton.Left, 1, Mods.None, ct);
            Check("clicks the button it was asked to", box.WaitForExit(5000) && box.ExitCode == 7, box.HasExited ? $"exit {box.ExitCode}" : "still open");
            if (!box.HasExited) box.Kill();
            panel.Hide();

            async Task Go(Script s, Ui u)
            {
                var agent = new Agent(desktop, s, u, () => settings);
                agent.Submit("self-test");
                await agent.Current.WaitAsync(TimeSpan.FromSeconds(40));
            }
            static string Tail(Script s, int i) => s.Got.Count > i ? Core.Text.Short(s.Got[i].ReplaceLineEndings(" "), 400) : "no second turn";
        }
    }
}
