namespace Glide.Core;

/// <summary>One UI element of the window in front, read through UI Automation.</summary>
public sealed record Element
{
    public required int Id { get; init; }
    /// <summary>Short role name: button, field, textarea, link, menuitem, …</summary>
    public required string Role { get; init; }
    public string Label { get; init; } = "";
    /// <summary>Current value. Never read for password fields.</summary>
    public string? Value { get; init; }
    /// <summary>Frame in physical screen pixels.</summary>
    public Box Frame { get; init; }
    public bool Enabled { get; init; } = true;
    public bool Focused { get; init; }
    public bool Selected { get; init; }
    /// <summary>"dialog" or "menu" when the element is in one that is on top of the window.</summary>
    public string? Layer { get; init; }
    /// <summary>The text of the dialog the element is in, for judging what its buttons confirm.</summary>
    public string? Dialog { get; init; }

    public bool IsTextInput => Role is "field" or "textarea" or "password" or "combobox";
}

/// <summary>Maps the captured area to the canvas (the screenshot's pixels), the space the model works in.</summary>
public sealed record Canvas(Box Area, int Width, int Height)
{
    public static Canvas Fit(Box area, int maxLongEdge)
    {
        double scale = Math.Min(1, maxLongEdge / Math.Max(1, Math.Max(area.W, area.H)));
        return new Canvas(area, Math.Max(1, (int)Math.Round(area.W * scale)), Math.Max(1, (int)Math.Round(area.H * scale)));
    }

    private double Sx => Area.W > 0 ? Width / Area.W : 1;
    private double Sy => Area.H > 0 ? Height / Area.H : 1;
    public Pt ToCanvas(Pt p) => new((p.X - Area.X) * Sx, (p.Y - Area.Y) * Sy);
    public Pt ToScreen(Pt p) => new(Area.X + p.X / Sx, Area.Y + p.Y / Sy);
    public Box ToCanvas(Box b) { var o = ToCanvas(new Pt(b.X, b.Y)); return new Box(o.X, o.Y, b.W * Sx, b.H * Sy); }
    public Box ToScreen(Box b) { var o = ToScreen(new Pt(b.X, b.Y)); return new Box(o.X, o.Y, b.W / Sx, b.H / Sy); }
    public bool Contains(Pt canvas) => canvas.X >= -1 && canvas.Y >= -1 && canvas.X <= Width + 1 && canvas.Y <= Height + 1;
}

/// <summary>Everything the model is told about the screen at one moment.</summary>
public sealed record Screen
{
    public string App { get; init; } = "";
    /// <summary>Process name without ".exe", lowercased ("chrome"); identifies the app for shortcuts and notes.</summary>
    public string Process { get; init; } = "";
    public int Pid { get; init; }
    public string Window { get; init; } = "";
    public required Canvas Canvas { get; init; }
    public IReadOnlyList<Element> Elements { get; init; } = [];
    public Pt Cursor { get; init; }
    public byte[]? Jpeg { get; init; }
    public IReadOnlyList<string> RunningApps { get; init; } = [];
    public bool Truncated { get; init; }
    public DateTime Time { get; init; } = DateTime.Now;

    public Element? Focused => Elements.FirstOrDefault(e => e.Focused);

    /// <summary>A hash of what the screen shows, to notice that commands changed nothing. Null when there is too little to tell.</summary>
    public int? Fingerprint()
    {
        if (Elements.Count < 3) return null;
        var h = new HashCode();
        h.Add(App);
        h.Add(Window);
        foreach (var e in Elements)
        {
            h.Add(e.Role); h.Add(e.Label); h.Add(e.Value); h.Add(e.Focused); h.Add(e.Selected); h.Add(e.Enabled); h.Add(e.Layer);
            h.Add((int)e.Frame.X); h.Add((int)e.Frame.Y); h.Add((int)e.Frame.W); h.Add((int)e.Frame.H);
        }
        return h.ToHashCode();
    }

    /// <summary>The <c>&lt;screen&gt;</c> block the model reads.</summary>
    public string Format(IEnumerable<string>? feedback = null)
    {
        var o = new List<string> { $"<screen time=\"{Time:HH:mm:ss}\">" };
        o.Add($"app: {Text.Clean(App, 60)}" + (Window.Length > 0 ? $"  window: \"{Text.Clean(Window, 80)}\"" : ""));
        if (AppNotes.For(Process) is { } note) o.Add("app notes: " + note);
        var cursor = Canvas.ToCanvas(Cursor);
        o.Add($"canvas: {Canvas.Width}x{Canvas.Height}  cursor: {Math.Round(cursor.X)},{Math.Round(cursor.Y)}");
        if (Jpeg is not null) o.Add("screenshot: attached (same coordinate space as the canvas)");
        foreach (var dialog in Elements.Where(e => e.Layer == "dialog" && !string.IsNullOrEmpty(e.Dialog)).Select(e => e.Dialog!).Distinct().Take(2))
            o.Add($"open dialog: \"{Text.Clean(dialog, 120)}\"");
        if (Elements.Count == 0) o.Add("elements: none found — use a screenshot (`look screenshot`) and click by coordinates");
        else
        {
            bool showLayer = Elements.Any(e => e.Layer is null) || Elements.Select(e => e.Layer).Distinct().Count() > 1;
            o.Add("elements:");
            o.AddRange(Elements.Select(e => Line(e, showLayer)));
            if (Truncated) o.Add("… (list truncated; scroll or take a screenshot to see more)");
        }
        if (RunningApps.Count > 0) o.Add("running apps: " + string.Join(", ", RunningApps.Take(30).Select(a => Text.Clean(a, 60))));
        var results = feedback?.ToList() ?? [];
        if (results.Count > 0)
        {
            o.Add("results of your last commands:");
            o.AddRange(results.TakeLast(12).Select(f => "- " + Text.Clean(f, 300)));
        }
        o.Add("</screen>");
        return string.Join("\n", o);
    }

    private string Line(Element e, bool showLayer)
    {
        var s = new System.Text.StringBuilder($"#{e.Id} {e.Role}");
        var label = Text.Clean(e.Label, 70);
        if (label.Length > 0) s.Append($" \"{label}\"");
        if (e.Value is not null && e.Role != "password")
        {
            var value = Text.Clean(e.Value, 90);
            if (e.Role is "checkbox" or "radio" or "switch") s.Append(value == "1" ? " (on)" : value == "0" ? " (off)" : "");
            else if (value.Length > 0 && value != label) s.Append($" =\"{value}\"");
        }
        var c = Canvas.ToCanvas(e.Frame);
        s.Append($" @{Math.Round(c.Center.X)},{Math.Round(c.Center.Y)}");
        if (e.IsTextInput || c.W >= 160 || c.H >= 80) s.Append($" {Math.Round(c.W)}x{Math.Round(c.H)}");
        if (e.Focused) s.Append(" (focused)");
        if (e.Selected) s.Append(" (selected)");
        if (!e.Enabled) s.Append(" (disabled)");
        if (showLayer && e.Layer is not null && !(e.Layer == "menu" && e.Role == "menuitem")) s.Append($" (in {e.Layer})");
        return s.ToString();
    }
}

/// <summary>Process names of apps whose shortcuts Glide relies on.</summary>
public static class KnownApps
{
    public static readonly HashSet<string> Browsers = ["chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc", "zen", "chromium"];
    /// <summary>Apps where Ctrl+T, Ctrl+W and Ctrl+Tab mean tabs.</summary>
    public static readonly HashSet<string> Tabbed = [.. Browsers, "explorer"];
    public static readonly HashSet<string> Messaging =
        ["slack", "discord", "whatsapp", "whatsapp.root", "telegram", "ms-teams", "teams", "signal", "messenger", "line", "wechat", "weixin", "skype"];
    public static readonly HashSet<string> MessagingNames =
        ["slack", "discord", "whatsapp", "telegram", "microsoft teams", "teams", "signal", "messenger", "line", "wechat", "skype"];
    public static readonly HashSet<string> Mail = ["outlook", "olk", "thunderbird"];
}

/// <summary>Short tips about an app's quirks, shown to the model while that app is in front.</summary>
public static class AppNotes
{
    private const string Browser = "Ctrl+L focuses the address bar; Ctrl+T opens a tab; type a URL then Enter to load it";
    private static readonly Dictionary<string, string> BuiltIn = new()
    {
        ["chrome"] = Browser, ["msedge"] = Browser, ["firefox"] = Browser, ["brave"] = Browser,
        ["explorer"] = "Ctrl+L focuses the path (type a folder path, then Enter); Delete moves the selection to the Recycle Bin (destructive); F2 renames",
        ["outlook"] = "Ctrl+N starts a message; Ctrl+Enter or Alt+S sends it (needs confirmation)",
        ["olk"] = "Ctrl+N starts a message; Ctrl+Enter sends it (needs confirmation)",
        ["slack"] = "Ctrl+K jumps to a channel or person; Enter sends a message; Shift+Enter adds a line break",
        ["discord"] = "Ctrl+K jumps to a channel or server; Enter sends a message",
        ["ms-teams"] = "Ctrl+E focuses search; Enter sends a message; Shift+Enter adds a line break",
        ["spotify"] = "Space plays or pauses; Ctrl+K focuses search",
        ["windowsterminal"] = "Enter runs the typed command: check commands before sending Enter; Ctrl+Shift+T opens a tab",
        ["code"] = "Ctrl+Shift+P opens the command palette; Ctrl+P opens a file by name",
        ["notepad"] = "Ctrl+N makes a document; Ctrl+S saves",
    };

    /// <summary>The user's own notes from AppNotes.json, keyed by process name. An empty string hides a built-in note.</summary>
    public static IReadOnlyDictionary<string, string> Custom { get; set; } = new Dictionary<string, string>();

    public static string? For(string process)
    {
        var note = Custom.GetValueOrDefault(process) ?? BuiltIn.GetValueOrDefault(process);
        return string.IsNullOrEmpty(note) ? null : Text.Clean(note, 300);
    }
}
