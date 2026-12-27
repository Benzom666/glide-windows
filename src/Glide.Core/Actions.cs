namespace Glide.Core;

public readonly record struct Pt(double X, double Y);

public readonly record struct Box(double X, double Y, double W, double H)
{
    public Pt Center => new(X + W / 2, Y + H / 2);
    public bool Contains(Pt p) => p.X >= X && p.Y >= Y && p.X < X + W && p.Y < Y + H;
}

/// <summary>Where an action points: element <c>#12</c> of the latest screen, or a point in canvas pixels.</summary>
public abstract record Target
{
    public sealed record Element(int Id) : Target { public override string ToString() => $"#{Id}"; }
    public sealed record Point(Pt At) : Target { public override string ToString() => $"{Math.Round(At.X)},{Math.Round(At.Y)}"; }
}

public enum MouseButton { Left, Right, Middle }

[Flags]
public enum Mods { None = 0, Ctrl = 1, Shift = 2, Alt = 4, Win = 8 }

/// <summary>One key press with modifiers, e.g. <c>ctrl+shift+t</c>, optionally repeated (<c>tab*3</c>).</summary>
public sealed record KeyCombo(Mods Mods, string Key, int Repeat = 1)
{
    public override string ToString()
    {
        var parts = new List<string>();
        if (Mods.HasFlag(Mods.Ctrl)) parts.Add("Ctrl");
        if (Mods.HasFlag(Mods.Alt)) parts.Add("Alt");
        if (Mods.HasFlag(Mods.Shift)) parts.Add("Shift");
        if (Mods.HasFlag(Mods.Win)) parts.Add("Win");
        if (Key.Length > 0) parts.Add(Key.Length == 1 ? Key.ToUpperInvariant() : char.ToUpperInvariant(Key[0]) + Key[1..]);
        return string.Join("+", parts) + (Repeat > 1 ? $"×{Repeat}" : "");
    }
}

public enum DrawKind { Circle, Arrow, Box, Highlight, Note, Path }

/// <summary>An on-screen drawing that points something out to the user.</summary>
public sealed record Drawing(DrawKind Kind, Target? Target = null, Box? Rect = null, IReadOnlyList<Pt>? Points = null,
                             string? Label = null, string? Color = null);

/// <summary>One command from the model's reply. Each line of the reply is exactly one action.</summary>
public abstract record GlideAction
{
    public sealed record Click(Target At, MouseButton Button = MouseButton.Left, int Count = 1, Mods Mods = Mods.None) : GlideAction;
    public sealed record Move(Target At) : GlideAction;
    public sealed record Drag(Target From, Target To) : GlideAction;
    /// <summary>Scroll by lines: positive Dy reveals content below, positive Dx content to the right.</summary>
    public sealed record Scroll(Target? At, int Dx, int Dy) : GlideAction;
    public sealed record TypeText(string Text) : GlideAction;
    public sealed record SetText(Target At, string Text) : GlideAction;
    public sealed record Keys(IReadOnlyList<KeyCombo> Combos) : GlideAction
    {
        public bool Equals(Keys? other) => other is not null && Combos.SequenceEqual(other.Combos);
        public override int GetHashCode() => Combos.Count;
    }
    public sealed record Open(string What) : GlideAction;
    public sealed record Wait(int Ms) : GlideAction;
    public sealed record Look(bool Screenshot) : GlideAction;
    public sealed record Say(string Text) : GlideAction;
    public sealed record Draw(Drawing Drawing) : GlideAction;
    public sealed record ClearDrawings : GlideAction;
    public sealed record Confirm(string Question) : GlideAction;
    public sealed record Done : GlideAction;

    /// <summary>True for actions that change the UI or move the pointer.</summary>
    public bool TouchesUI => this is Click or Move or Drag or Scroll or TypeText or SetText or Keys or Open;

    public string Describe() => this switch
    {
        Click c => (c.Button == MouseButton.Right ? "Right-click" : c.Count == 2 ? "Double-click" : c.Count >= 3 ? "Triple-click" : "Click")
                   + $" {c.At}" + (c.Mods == Mods.None ? "" : $" with {new KeyCombo(c.Mods, "")}"),
        Move m => $"Move to {m.At}",
        Drag d => $"Drag {d.From} → {d.To}",
        Scroll s => $"Scroll {(s.Dy > 0 ? "down" : s.Dy < 0 ? "up" : s.Dx > 0 ? "right" : "left")} {Math.Max(Math.Abs(s.Dx), Math.Abs(s.Dy))}"
                    + (s.At is null ? "" : $" at {s.At}"),
        TypeText t => $"Type “{Text.Short(t.Text, 40)}”",
        SetText t => $"Set {t.At} to “{Text.Short(t.Text, 32)}”",
        Keys k => "Press " + string.Join(" ", k.Combos),
        Open o => $"Open {Text.Short(o.What, 48)}",
        Wait w => $"Wait {w.Ms} ms",
        Look l => l.Screenshot ? "Take a screenshot" : "Look at the screen",
        Say s => Text.Short(s.Text, 60),
        Draw d => $"Draw {d.Drawing.Kind.ToString().ToLowerInvariant()}",
        ClearDrawings => "Clear drawings",
        Confirm c => $"Confirm: {Text.Short(c.Question, 60)}",
        _ => "Done",
    };
}

public static class Text
{
    public static string Short(string s, int max)
    {
        var flat = s.Replace("\r", "").Replace("\n", " ⏎ ");
        return flat.Length <= max ? flat : flat[..(max - 1)] + "…";
    }

    /// <summary>
    /// Makes screen text safe to quote on one line: control characters and runs of spaces become one space,
    /// invisible characters are dropped, <c>"</c> becomes <c>'</c>, and a <c>&lt;</c> that could open a tag becomes
    /// <c>‹</c>, so on-screen text can never look like the end of the screen block or a message from the user.
    /// </summary>
    public static string Clean(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var b = new System.Text.StringBuilder(Math.Min(s.Length, max + 8));
        bool space = false;
        for (int i = 0; i < s.Length && b.Length <= max; i++)
        {
            char c = s[i];
            var category = char.GetUnicodeCategory(c);
            if (category == System.Globalization.UnicodeCategory.Format) continue;
            if (char.IsControl(c) || char.IsWhiteSpace(c)) { space = b.Length > 0; continue; }
            if (space) { b.Append(' '); space = false; }
            if (c == '"') b.Append('\'');
            else if (c == '<' && NextStartsTag(s, i + 1)) b.Append('‹');
            else b.Append(c);
        }
        return b.Length > max ? b.ToString(0, max - 1) + "…" : b.ToString();
    }

    /// <summary>Skips invisible characters, which are dropped from the output, before judging what follows.</summary>
    private static bool NextStartsTag(string s, int i)
    {
        while (i < s.Length && char.GetUnicodeCategory(s[i]) == System.Globalization.UnicodeCategory.Format) i++;
        return i < s.Length && (s[i] is '/' or '!' or '?' || char.IsLetter(s[i]));
    }

    /// <summary>The words of a label, lowercased, without invisible characters.</summary>
    public static List<string> Words(string? label)
    {
        var words = new List<string>();
        var word = new System.Text.StringBuilder();
        foreach (var c in label ?? "")
        {
            if (char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) continue;
            if (char.IsLetter(c)) { word.Append(char.ToLowerInvariant(c)); continue; }
            if (word.Length > 0) { words.Add(word.ToString()); word.Clear(); }
        }
        if (word.Length > 0) words.Add(word.ToString());
        return words;
    }
}
