using System.Text.RegularExpressions;
using static Glide.Core.GlideAction;

namespace Glide.Core;

/// <summary>
/// Requests simple enough to run without asking the model: "open Notepad", "scroll down", "new tab". Anything this
/// grammar doesn't recognize exactly, or an <c>open</c> that fails, goes to the model.
/// </summary>
public static class InstantCommands
{
    private static readonly Dictionary<string, string> Global = new()
    {
        ["new window"] = "ctrl+n", ["open a new window"] = "ctrl+n", ["undo"] = "ctrl+z", ["redo"] = "ctrl+y", ["copy"] = "ctrl+c", ["copy that"] = "ctrl+c",
        ["paste"] = "ctrl+v", ["paste it"] = "ctrl+v", ["select all"] = "ctrl+a", ["save"] = "ctrl+s", ["save it"] = "ctrl+s", ["find"] = "ctrl+f",
        ["zoom in"] = "ctrl+=", ["zoom out"] = "ctrl+-",
    };

    private static readonly Dictionary<string, string> Tabs = new()
    {
        ["new tab"] = "ctrl+t", ["open a new tab"] = "ctrl+t", ["open new tab"] = "ctrl+t", ["close tab"] = "ctrl+w", ["close this tab"] = "ctrl+w",
        ["close the tab"] = "ctrl+w", ["next tab"] = "ctrl+tab", ["previous tab"] = "ctrl+shift+tab",
    };

    private static readonly Dictionary<string, string> Browser = new()
    {
        ["reload"] = "ctrl+r", ["reload the page"] = "ctrl+r", ["refresh"] = "ctrl+r", ["refresh the page"] = "ctrl+r", ["go back"] = "alt+left",
        ["go forward"] = "alt+right", ["reopen closed tab"] = "ctrl+shift+t",
    };

    public const int PageLines = 25;
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromSeconds(15);

    /// <param name="process">The app that will get the keys; null or empty when unknown or when Glide itself is in front.</param>
    public static GlideAction? For(string instruction, string? process, (DateTime At, int Dy)? lastScroll = null, DateTime? now = null)
    {
        var text = Normalize(instruction);
        if (text.Length is 0 or > 60) return null;
        if (Global.TryGetValue(text, out var keys)) return string.IsNullOrEmpty(process) ? null : Press(keys);
        // A gated phrase never falls through to "open" ("open new tab" in an app without tabs).
        if (Tabs.TryGetValue(text, out keys)) return process is not null && KnownApps.Tabbed.Contains(process) ? Press(keys) : null;
        if (Browser.TryGetValue(text, out keys)) return process is not null && KnownApps.Browsers.Contains(process) ? Press(keys) : null;
        if (lastScroll is { } last && last.Dy != 0 && (now ?? DateTime.UtcNow) - last.At <= RepeatWindow)
        {
            if (text is "again" or "more") return new Scroll(null, 0, last.Dy);
            if (text is "a little more" or "a bit more") return new Scroll(null, 0, last.Dy / 2 == 0 ? Math.Sign(last.Dy) : last.Dy / 2);
        }
        return ParseScroll(text) ?? ParseOpen(text, instruction);
    }

    private static GlideAction Press(string combo) => new Keys([KeyNames.ParseCombo(combo)!]);

    private static GlideAction? ParseScroll(string text)
    {
        foreach (var (direction, sign) in new[] { ("down", 1), ("up", -1) })
        {
            if (text == $"page {direction}") return new Scroll(null, 0, sign * PageLines);
            if (!text.StartsWith($"scroll {direction}")) continue;
            int? lines = text[$"scroll {direction}".Length..] switch
            {
                "" or " more" => 5, " a bit" or " a little" => 2, " a lot" => 15, " a page" => PageLines, _ => null,
            };
            if (lines is { } n) return new Scroll(null, 0, sign * n);
        }
        return null;
    }

    private static readonly HashSet<string> Blocked =
    [
        "the", "my", "a", "an", "this", "that", "it", "new", "and", "then", "in", "on", "with", "for", "to", "from", "of", "all", "last", "latest",
        "first", "next", "previous", "preferences", "file", "folder", "tab", "window", "email", "message", "link", "page", "document",
    ];

    /// <summary>Only a short name or address: "open the settings" or "open Edge and search for…" need the model.</summary>
    private static GlideAction? ParseOpen(string text, string original)
    {
        var verb = new[] { "open up ", "open ", "launch ", "start ", "switch to ", "go to " }.FirstOrDefault(text.StartsWith);
        if (verb is null) return null;
        var target = text[verb.Length..].Trim();
        var words = target.Split(' ');
        if (target.Length == 0 || words.Length > 3) return null;
        bool address = IsAddress(target);
        if (verb == "go to " && !address) return null;
        if (!address && (words.Any(Blocked.Contains) || !target.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '.' or '+'))) return null;
        // The user's own spelling, which is nicer to show.
        int at = original.LastIndexOf(target, StringComparison.OrdinalIgnoreCase);
        return new Open(at >= 0 ? original.Substring(at, target.Length) : target);
    }

    public static bool IsAddress(string s) =>
        s.StartsWith("http://") || s.StartsWith("https://")
        || (Regex.IsMatch(s, @"^[a-z0-9-]+(\.[a-z0-9-]+)*\.[a-z]{2,6}(/\S*)?$", RegexOptions.IgnoreCase) && !s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

    internal static string Normalize(string instruction)
    {
        var t = instruction.Trim().TrimEnd('.', '!', '?').ToLowerInvariant();
        foreach (var p in new[] { "please ", "can you ", "could you ", "hey glide ", "glide " }) if (t.StartsWith(p)) t = t[p.Length..];
        foreach (var s in new[] { " please", " for me" }) if (t.EndsWith(s)) t = t[..^s.Length];
        return string.Join(" ", t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
