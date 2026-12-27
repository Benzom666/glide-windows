using System.Diagnostics;
using System.IO;
using Glide.Core;
using static Glide.App.Native;

namespace Glide.App;

/// <summary>Opens apps, addresses, files and folders, and brings windows to the front.</summary>
internal static class Launcher
{
    private static readonly Dictionary<string, string> Known = new()
    {
        ["settings"] = "ms-settings:", ["file explorer"] = "explorer.exe", ["explorer"] = "explorer.exe", ["files"] = "explorer.exe", ["notepad"] = "notepad.exe",
        ["calculator"] = "calc.exe", ["paint"] = "mspaint.exe", ["task manager"] = "taskmgr.exe", ["command prompt"] = "cmd.exe", ["powershell"] = "powershell.exe",
        ["control panel"] = "control.exe",
    };

    private static readonly HashSet<string> SafeSchemes = ["http", "https", "mailto", "ms-settings"];
    /// <summary>Files that show something. Anything else could run code, so opening it asks first.</summary>
    private static readonly HashSet<string> Documents =
    [
        ".txt", ".md", ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".csv", ".ppt", ".pptx", ".odt", ".ods", ".rtf", ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp",
        ".heic", ".mp3", ".wav", ".flac", ".m4a", ".mp4", ".mov", ".mkv", ".avi", ".webm", ".zip", ".json", ".xml", ".log",
    ];

    public static bool BringToFront(nint w)
    {
        if (GetForegroundWindow() == w) return true;
        if (IsIconic(w)) ShowWindow(w, 9);
        for (int i = 0; i < 5; i++)
        {
            Input.AllowForeground();
            SetForegroundWindow(w);
            Thread.Sleep(30);
            if (GetForegroundWindow() == w) return true;
        }
        return false;
    }

    /// <param name="loadInTab">Loads an address in the current tab of the browser in front; false when there is none.</param>
    public static async Task<string> Open(string what, Func<string, Task> approve, Func<string, Task<bool>> loadInTab, CancellationToken ct)
    {
        what = Environment.ExpandEnvironmentVariables(what.Trim().Trim('"'));
        if (what.Length == 0) throw new StepFailedException("open needs an app name or address");
        if (InstantCommands.IsAddress(what) && !File.Exists(what)) return await OpenAddress(what.Contains("://") ? what : "https://" + what, loadInTab, ct);
        if (Uri.TryCreate(what, UriKind.Absolute, out var uri) && !uri.IsFile && what.IndexOf(':') > 1)
        {
            if (uri.Scheme is "http" or "https") return await OpenAddress(what, loadInTab, ct);
            if (!SafeSchemes.Contains(uri.Scheme)) await approve($"Open “{Text.Short(what, 60)}” in another app?");
            return await Start(what, null, what, ct);
        }
        if (what.StartsWith(@"\\") || what.StartsWith("//")) await approve($"Open the network location “{Text.Short(what, 60)}”?");
        if (Path.IsPathFullyQualified(what))
        {
            if (Directory.Exists(what)) return await Start("explorer.exe", what, what, ct);
            if (!File.Exists(what)) throw new StepFailedException($"there is no file or folder {what}");
            if (!Documents.Contains(Path.GetExtension(what).ToLowerInvariant())) await approve($"Open “{Text.Short(what, 60)}”? It may run a program.");
            return await Start(what, null, Path.GetFileNameWithoutExtension(what), ct);
        }

        var name = what.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? what[..^4] : what;
        // Already running: switch to it.
        var window = OpenWindows().Where(IsAppWindow).FirstOrDefault(w => AppOf(w) is var a && (Same(a.App, name) || Same(a.Process, name)));
        if (window != 0)
            return BringToFront(window) ? $"switched to {AppOf(window).App}" : throw new StepFailedException($"Windows didn't let {name} come to the front; click its window in the taskbar");
        if (Known.TryGetValue(name.ToLowerInvariant(), out var command)) return await Start(command, null, name, ct);
        if (Best(name, await StartMenu()) is not { } app) throw new StepFailedException($"no app called “{name}” is installed");
        return await Start("explorer.exe", $"shell:AppsFolder\\{app.Id}", app.Name, ct);
    }

    private static async Task<string> OpenAddress(string url, Func<string, Task<bool>> loadInTab, CancellationToken ct) =>
        await loadInTab(url) ? $"opened {Text.Short(url, 80)} in the current tab" : await Start(url, null, url, ct);

    /// <summary>Starts something and waits until its window is in front.</summary>
    private static async Task<string> Start(string file, string? argument, string name, CancellationToken ct)
    {
        var before = OpenWindows().ToHashSet();
        var front = GetForegroundWindow();
        try
        {
            var info = new ProcessStartInfo(file) { UseShellExecute = true, WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
            if (argument is not null) info.ArgumentList.Add(argument);
            Input.AllowForeground(); // Lets the new app come to the front.
            Process.Start(info)?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException) { throw new StepFailedException($"couldn't open {name}: {e.Message}"); }

        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(8))
        {
            await Task.Delay(100, ct);
            var now = GetForegroundWindow();
            if (now != 0 && now != front && !IsOurs(now) && IsAppWindow(now)) return $"opened {Text.Short(name, 60)}; {AppOf(now).App} is in front";
            // Windows kept the new window behind the old one.
            if (watch.Elapsed > TimeSpan.FromSeconds(1) && OpenWindows().FirstOrDefault(w => !before.Contains(w) && !IsOurs(w) && IsAppWindow(w)) is var fresh and not 0 && BringToFront(fresh))
                return $"opened {Text.Short(name, 60)}; {AppOf(fresh).App} is in front";
        }
        return $"started {Text.Short(name, 60)}, but no new window came to the front yet";
    }

    public static bool IsAppWindow(nint w)
    {
        if (Title(w).Length == 0 || IsOurs(w) || ClassName(w) is "Progman" or "WorkerW" or "Shell_TrayWnd") return false;
        const int ToolWindow = 0x80;
        return (GetWindowLongPtr(w, -20) & ToolWindow) == 0 && Frame(w) is { W: > 1, H: > 1 };
    }

    private static string Compact(string s) => string.Concat(s.ToLowerInvariant().Where(char.IsLetterOrDigit));

    private static bool Same(string app, string wanted)
    {
        string a = Compact(app), b = Compact(wanted);
        if (b.Length == 0 || a.Length == 0) return false;
        // "chrome" finds "Google Chrome", but "note" doesn't find "Notepad".
        return a == b || app.ToLowerInvariant().Split(' ', '-').Contains(wanted.ToLowerInvariant());
    }

    internal static (string Name, string Id)? Best(string wanted, List<(string Name, string Id)> apps)
    {
        var b = Compact(wanted);
        if (b.Length == 0) return null;
        return apps.Select(a => (App: a, Name: Compact(a.Name)))
            .Select(a => (a.App, Score: a.Name == b ? 0 : Same(a.App.Name, wanted) ? 1 : a.Name.StartsWith(b) ? 2 : a.Name.Contains(b) && b.Length > 3 ? 3 : 9))
            .Where(a => a.Score < 9 && !a.App.Name.Contains("uninstall", StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => a.Score).ThenBy(a => a.App.Name.Length).Select(a => ((string, string)?)a.App).FirstOrDefault();
    }

    /// <summary>Everything in the Start menu's app list, Store apps included.</summary>
    internal static Task<List<(string Name, string Id)>> StartMenu()
    {
        var done = new TaskCompletionSource<List<(string, string)>>();
        var thread = new Thread(() =>
        {
            var apps = new List<(string, string)>();
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
                foreach (dynamic item in shell.NameSpace("shell:AppsFolder").Items()) apps.Add(((string)item.Name, (string)item.Path));
            }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException) { }
            done.SetResult(apps);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return done.Task;
    }
}
