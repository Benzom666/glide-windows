using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using static Glide.Core.GlideAction;

namespace Glide.Core;

public abstract record ParseResult
{
    public sealed record Command(GlideAction Action) : ParseResult;
    /// <summary>Not a command: natural language the model wrote anyway. Shown to the user.</summary>
    public sealed record Prose(string Text) : ParseResult;
    /// <summary>Looked like a command but could not be parsed. Reported back to the model.</summary>
    public sealed record Invalid(string Line, string Reason) : ParseResult;
}

/// <summary>Parses the Glide action language, one command per line. Lenient about list markers, backticks and quotes.</summary>
public static partial class ActionParser
{
    /// <summary>
    /// Why a line whose quote never closes is not run: typing the part before a line break and pressing a later
    /// <c>key enter</c> would send a half-written message.
    /// </summary>
    public const string UnterminatedQuote = "unterminated quote: nothing was typed; close the quote and use \\n for line breaks";

    [GeneratedRegex(@"^(?:[-*•]\s+|\d{1,2}[.)]\s+)")] private static partial Regex ListMarker();

    public static ParseResult? Parse(string raw)
    {
        var line = raw.Trim();
        if (line.Length == 0 || line.StartsWith("```") || line.StartsWith("//") || line == "#" || line.StartsWith("# ")) return null;
        line = ListMarker().Replace(line, "", 1);
        if (line.Length >= 2 && line[0] == '`' && line[^1] == '`') line = line[1..^1].Trim();
        if (line.Length == 0) return null;

        var tokens = Tokenize(line);
        if (tokens.Count == 0) return null;
        var first = tokens[0];
        var command = first.Text.ToLowerInvariant();
        while (command.Length > 1 && command[^1] is ':' or '.' or '!') command = command[..^1];
        var c = new Cursor(line, tokens.Skip(1).ToList());

        ParseResult Ok(GlideAction a) => new ParseResult.Command(a);
        ParseResult Bad(string reason) => new ParseResult.Invalid(line, reason);

        switch (command)
        {
            case "click" or "tap" or "leftclick" or "left-click" or "left_click": return ParseClick(c, line, 1, MouseButton.Left);
            case "doubleclick" or "double-click" or "double_click" or "dblclick": return ParseClick(c, line, 2, MouseButton.Left);
            case "tripleclick" or "triple-click" or "triple_click": return ParseClick(c, line, 3, MouseButton.Left);
            case "rightclick" or "right-click" or "right_click" or "contextclick": return ParseClick(c, line, 1, MouseButton.Right);
            case "middleclick" or "middle-click": return ParseClick(c, line, 1, MouseButton.Middle);

            case "move" or "hover" or "mouse" or "moveto":
                return c.Target() is { } m ? Ok(new Move(m)) : Bad("move needs a target like #12 or 640,400");

            case "drag" or "dragto":
            {
                var a = c.Target();
                c.Skip("to", "->", "→");
                var b = c.Target();
                return a is null || b is null ? Bad("drag needs two targets: drag #3 #9") : Ok(new Drag(a, b));
            }

            case "scroll" or "swipe": return Ok(ParseScroll(c));

            case "type" or "write" or "input" or "typetext":
            {
                if (LooksLikeSentence(first, c, line)) return new ParseResult.Prose(line);
                var (text, open) = c.Rest();
                if (string.IsNullOrEmpty(text)) return Bad("type needs text: type \"hello\"");
                return open ? Bad(UnterminatedQuote) : Ok(new TypeText(text));
            }

            case "set" or "fill" or "replace" or "settext":
            {
                if (c.Target() is not { } t) return Bad("set needs a target and text: set #7 \"hello\"");
                c.Skip("to", "=");
                var (text, open) = c.Rest();
                return open ? Bad(UnterminatedQuote) : Ok(new SetText(t, text ?? ""));
            }

            case "key" or "keys" or "press" or "hotkey" or "shortcut" or "keypress" or "keystroke": return ParseKeys(c, line);

            case "open" or "launch" or "goto" or "go" or "navigate" or "visit" or "activate":
            {
                c.Skip("to", "app");
                if (char.IsUpper(first.Text[0]) && c.Peek() is { Quoted: false } next
                    && next.Text.ToLowerInvariant() is "the" or "a" or "an" or "it" or "this" or "that" or "your" or "my" or "up" or "into")
                    return new ParseResult.Prose(line);
                var (target, _) = c.Rest();
                return string.IsNullOrEmpty(target) ? Bad("open needs an app name or URL: open \"Notepad\"") : Ok(new Open(target));
            }

            case "wait" or "sleep" or "pause" or "delay": return Ok(new Wait(Math.Clamp(c.Duration() ?? 500, 0, 15_000)));

            case "look" or "observe" or "refresh" or "inspect":
            {
                var rest = (c.Rest().Text ?? "").ToLowerInvariant();
                return Ok(new Look(rest.Contains("shot") || rest.Contains("image") || rest.Contains("screen")));
            }
            case "screenshot" or "snap" or "capture": return Ok(new Look(true));

            case "say" or "tell" or "reply" or "answer" or "respond" or "speak":
            {
                var (text, _) = c.Rest();
                return string.IsNullOrEmpty(text) ? null : Ok(new Say(text));
            }

            case "circle" or "ring" or "mark": return ParseDrawing(DrawKind.Circle, c, line);
            case "arrow" or "point" or "pointer" or "indicate": return ParseDrawing(DrawKind.Arrow, c, line);
            case "box" or "rect" or "rectangle" or "outline" or "frame": return ParseDrawing(DrawKind.Box, c, line);
            case "highlight" or "hl" or "emphasize": return ParseDrawing(DrawKind.Highlight, c, line);
            case "note" or "label" or "caption" or "annotate" or "text": return ParseNote(c, line);
            case "draw" or "path" or "line" or "scribble" or "sketch" or "polyline": return ParsePath(c, line);
            case "clear" or "erase" or "cleanup" or "clearall": return Ok(new ClearDrawings());

            case "confirm" or "ask" or "approve" or "askuser" or "ask_user":
            {
                var (text, _) = c.Rest();
                return Ok(new Confirm(string.IsNullOrEmpty(text) ? "Continue?" : text));
            }

            case "done" or "finish" or "finished" or "complete" or "completed" or "end" or "stop" or "exit": return Ok(new Done());

            default:
                return char.IsLetter(first.Text.FirstOrDefault()) && (line.Contains(' ') || line[^1] is '.' or '!' or '?')
                    ? new ParseResult.Prose(line) : Bad($"unknown command \"{first.Text}\"");
        }
    }

    /// <summary>A capitalized "Type" followed by unquoted words is a sentence, not a command.</summary>
    private static bool LooksLikeSentence(Token verb, Cursor rest, string line) =>
        char.IsUpper(verb.Text[0]) && rest.Peek() is { Quoted: false } && (rest.Remaining >= 2 || line[^1] is '.' or '!' or '?' or ':');

    private static ParseResult ParseClick(Cursor c, string line, int count, MouseButton button)
    {
        if (c.Target() is not { } t) return new ParseResult.Invalid(line, "click needs a target like #12 or 640,400");
        var mods = Mods.None;
        while (c.Next() is { } token)
        {
            var w = token.Text.ToLowerInvariant().Trim(',', ';');
            switch (w)
            {
                case "double" or "twice" or "x2" or "2x" or "dbl": count = 2; break;
                case "triple" or "thrice" or "x3" or "3x": count = 3; break;
                case "right" or "secondary" or "context": button = MouseButton.Right; break;
                case "middle": button = MouseButton.Middle; break;
                default:
                    var parts = w.Split('+', StringSplitOptions.RemoveEmptyEntries).Select(KeyNames.Modifier).ToList();
                    if (parts.Count > 0 && parts.All(p => p is not null)) foreach (var p in parts) mods |= p!.Value;
                    break;
            }
        }
        return new ParseResult.Command(new Click(t, button, count, mods));
    }

    private static GlideAction ParseScroll(Cursor c)
    {
        var target = c.Target();
        string? direction = null;
        var numbers = new List<int>();
        while (c.Peek() is not null)
        {
            if (target is null && c.Target() is { } late) { target = late; continue; }
            var w = c.Next()!.Text.ToLowerInvariant().Trim(',', ';');
            if (w is "up" or "down" or "left" or "right") direction = w;
            else if (int.TryParse(w, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)) numbers.Add(n);
        }
        static int Limit(int n) => Math.Clamp(n, -100, 100);
        if (direction is not null)
        {
            int amount = numbers.Count > 0 ? Math.Abs(Limit(numbers[0])) : 5;
            return direction switch
            {
                "up" => new Scroll(target, 0, -amount), "down" => new Scroll(target, 0, amount),
                "left" => new Scroll(target, -amount, 0), _ => new Scroll(target, amount, 0),
            };
        }
        return numbers.Count >= 2 ? new Scroll(target, Limit(numbers[0]), Limit(numbers[1])) : new Scroll(target, 0, numbers.Count == 1 ? Limit(numbers[0]) : 5);
    }

    private static ParseResult ParseKeys(Cursor c, string line)
    {
        var combos = new List<KeyCombo>();
        while (c.Next() is { } token)
        {
            var t = token.Text;
            if (!token.Quoted)
            {
                // Separators ("ctrl+s, enter") are dropped, but a comma that is the key itself ("ctrl+,") is kept.
                t = t.TrimStart(',');
                while (t.EndsWith(',') && !t.EndsWith("+,")) t = t[..^1];
                if (t.Length == 0 || t.ToLowerInvariant() is "then" or "and") continue;
            }
            if (KeyNames.ParseCombo(t) is not { } combo)
                return new ParseResult.Invalid(line, $"unknown key \"{token.Text}\" (use names like ctrl+shift+t, enter, tab, esc, up, f5)");
            combos.Add(combo);
        }
        return combos.Count == 0 ? new ParseResult.Invalid(line, "key needs at least one key, e.g. key ctrl+s") : new ParseResult.Command(new Keys(combos));
    }

    private static ParseResult ParseDrawing(DrawKind kind, Cursor c, string line)
    {
        Box? rect = kind is DrawKind.Box or DrawKind.Highlight or DrawKind.Circle ? c.Rect() : null;
        var target = rect is null ? c.Target() : null;
        if (rect is null && target is null)
            return new ParseResult.Invalid(line, $"{kind.ToString().ToLowerInvariant()} needs a target like #12, 640,400 or x,y,w,h");
        var (label, color) = c.LabelAndColor();
        return new ParseResult.Command(new Draw(new Drawing(kind, target, rect, Label: label, Color: color)));
    }

    private static ParseResult ParseNote(Cursor c, string line)
    {
        // note "text" | note #12 "text" | note "text" #12
        var target = c.Target();
        string? label, color;
        if (target is null && c.Peek() is { Quoted: true } quoted)
        {
            c.Next();
            label = quoted.Text;
            target = c.Target();
            (_, color) = c.LabelAndColor();
        }
        else (label, color) = c.LabelAndColor();
        return string.IsNullOrEmpty(label) ? new ParseResult.Invalid(line, "note needs text: note \"Click here\" #12")
            : new ParseResult.Command(new Draw(new Drawing(DrawKind.Note, target, Label: label, Color: color)));
    }

    private static ParseResult ParsePath(Cursor c, string line)
    {
        var points = new List<Pt>();
        while (c.Point() is { } p) { points.Add(p); c.Skip("->", "→", "to", "-"); }
        if (points.Count < 2) return new ParseResult.Invalid(line, "draw needs at least two points: draw 100,100 200,150 300,100");
        var (label, color) = c.LabelAndColor();
        return new ParseResult.Command(new Draw(new Drawing(DrawKind.Path, Points: points, Label: label, Color: color)));
    }

    private sealed record Token(string Text, bool Quoted, int Offset, bool Unterminated = false);

    private static List<Token> Tokenize(string line)
    {
        var tokens = new List<Token>();
        int i = 0;
        while (i < line.Length)
        {
            char ch = line[i];
            if (char.IsWhiteSpace(ch)) { i++; continue; }
            int start = i;
            char close = ch switch { '"' => '"', '“' => '”', '„' => '“', '«' => '»', _ => '\0' };
            if (close != '\0')
            {
                i++;
                var s = new StringBuilder();
                bool closed = false;
                while (i < line.Length)
                {
                    char c = line[i];
                    if (c == '\\' && i + 1 < line.Length) { AppendEscape(s, line[i + 1]); i += 2; continue; }
                    if (c == close || c == '"') { closed = true; i++; break; }
                    s.Append(c);
                    i++;
                }
                tokens.Add(new Token(s.ToString(), true, start, !closed));
                continue;
            }
            while (i < line.Length && !char.IsWhiteSpace(line[i])) i++;
            tokens.Add(new Token(line[start..i], false, start));
        }
        return tokens;
    }

    private static void AppendEscape(StringBuilder s, char n)
    {
        switch (n)
        {
            case 'n': s.Append('\n'); break;
            case 't': s.Append('\t'); break;
            case 'r': s.Append('\r'); break;
            case '\\' or '"' or '“' or '”': s.Append(n); break;
            default: s.Append('\\').Append(n); break; // Windows paths ("C:\Users") keep their backslashes.
        }
    }

    private sealed class Cursor(string line, List<Token> tokens)
    {
        private int index;
        public int Remaining => tokens.Count - index;
        public Token? Peek(int offset = 0) => index + offset < tokens.Count ? tokens[index + offset] : null;
        public Token? Next() => index < tokens.Count ? tokens[index++] : null;
        public void Skip(params string[] words) { while (Peek() is { Quoted: false } t && words.Contains(t.Text.ToLowerInvariant())) index++; }

        public Target? Target()
        {
            if (Peek() is not { Quoted: false } t) return null;
            var text = t.Text;
            if (text.StartsWith('#')) text = text[1..].Trim(',', ';', ':', '.', ')', ']');
            else if (text.StartsWith('[') && text.EndsWith(']')) text = text[1..^1];
            else return Point() is { } p ? new Target.Point(p) : null;
            if (text.Length > 5 || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return null;
            index++;
            return new Target.Element(id);
        }

        /// <summary><c>640,412</c>, <c>@640,412</c>, <c>(640,412)</c> or <c>640, 412</c>.</summary>
        public Pt? Point()
        {
            if (Peek() is not { Quoted: false } t) return null;
            var n = Numbers(t.Text);
            if (n.Count == 2 && t.Text.Contains(',')) { index++; return new Pt(n[0], n[1]); }
            if (n.Count == 1 && t.Text.EndsWith(',') && Peek(1) is { Quoted: false } next && Numbers(next.Text) is { Count: 1 } more)
            {
                index += 2;
                return new Pt(n[0], more[0]);
            }
            return null;
        }

        public Box? Rect()
        {
            if (Peek() is not { Quoted: false } t || !t.Text.Contains(',')) return null;
            var n = Numbers(t.Text);
            int used = 1;
            while (n.Count < 4 && Peek(used) is { Quoted: false } next && Peek(used - 1)!.Text.EndsWith(','))
            {
                var more = Numbers(next.Text);
                if (more.Count == 0) break;
                n.AddRange(more);
                used++;
            }
            if (n.Count != 4) return null;
            index += used;
            return new Box(n[0], n[1], n[2], n[3]);
        }

        /// <summary>Milliseconds from <c>500</c>, <c>500ms</c>, <c>0.5s</c> or <c>2 s</c>.</summary>
        public int? Duration()
        {
            if (Peek() is not { Quoted: false } t) return null;
            var w = t.Text.ToLowerInvariant();
            bool seconds = false;
            if (w.EndsWith("ms")) w = w[..^2];
            else if (w.EndsWith('s')) { w = w[..^1]; seconds = true; }
            else if (Peek(1)?.Text.ToLowerInvariant() is "s" or "sec" or "secs" or "second" or "seconds") seconds = true;
            return double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v)
                ? (int)Math.Round(Math.Clamp(seconds ? v * 1000 : v, 0, 1e6)) : null;
        }

        /// <summary>The next quoted text, otherwise the raw rest of the line, and whether its quote never closed.</summary>
        public (string? Text, bool Unterminated) Rest()
        {
            if (Peek() is not { } t) return (null, false);
            if (t.Quoted) { index++; return (t.Text, t.Unterminated); }
            var rest = line[t.Offset..].Trim();
            index = tokens.Count;
            if (rest.Length >= 2 && (rest[0], rest[^1]) is ('\'', '\'') or ('‘', '’') or ('`', '`')) rest = rest[1..^1];
            var s = new StringBuilder();
            for (int i = 0; i < rest.Length; i++)
            {
                if (rest[i] == '\\' && i + 1 < rest.Length) AppendEscape(s, rest[++i]); else s.Append(rest[i]);
            }
            return (s.ToString(), false);
        }

        public (string? Label, string? Color) LabelAndColor()
        {
            string? label = null, color = null;
            var words = new List<string>();
            while (Next() is { } t)
            {
                if (t.Quoted) { if (label is null) label = t.Text; else words.Add(t.Text); }
                else if (color is null && IsColor(t.Text)) color = t.Text.ToLowerInvariant();
                else if (t.Text.ToLowerInvariant() is not ("in" or "with" or "color" or "colour" or "labeled" or "labelled" or "saying")) words.Add(t.Text);
            }
            return (label ?? (words.Count > 0 ? string.Join(" ", words) : null), color);
        }

        private static readonly HashSet<string> Colors =
            ["red", "orange", "yellow", "green", "blue", "purple", "pink", "white", "black", "gray", "grey", "cyan", "teal", "indigo", "brown"];

        private static bool IsColor(string s) =>
            Colors.Contains(s.ToLowerInvariant()) || (s.Length == 7 && s[0] == '#' && s[1..].All(char.IsAsciiHexDigit) && s[1..].Any(char.IsLetter));

        private static List<double> Numbers(string s)
        {
            var result = new List<double>();
            foreach (var part in s.Trim('@', '(', ')', '[', ']').Split(',', StringSplitOptions.RemoveEmptyEntries))
                if (double.TryParse(part.Trim(' ', ';', '(', ')'), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n)) result.Add(n);
            return result;
        }
    }
}

/// <summary>Splits a streaming reply into lines, so each command can run while the model is still writing.</summary>
public sealed class StreamingParser
{
    private readonly StringBuilder buffer = new();

    public string Pending => buffer.ToString();

    public List<ParseResult> Feed(string chunk)
    {
        buffer.Append(chunk);
        var results = new List<ParseResult>();
        var text = buffer.ToString();
        int start = 0, newline;
        while ((newline = text.IndexOf('\n', start)) >= 0)
        {
            if (ActionParser.Parse(text[start..newline]) is { } r) results.Add(r);
            start = newline + 1;
        }
        if (start > 0) buffer.Remove(0, start);
        return results;
    }

    public List<ParseResult> Finish()
    {
        var r = ActionParser.Parse(buffer.ToString());
        buffer.Clear();
        return r is null ? [] : [r];
    }

    public void Reset() => buffer.Clear();
}
