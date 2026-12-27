namespace Glide.Core;

/// <summary>Key names → Windows virtual key codes, and parsing of combos such as <c>ctrl+shift+t</c>.</summary>
public static class KeyNames
{
    public static readonly IReadOnlyDictionary<string, ushort> Codes = Build();

    private static Dictionary<string, ushort> Build()
    {
        var m = new Dictionary<string, ushort>
        {
            ["enter"] = 0x0D, ["tab"] = 0x09, ["space"] = 0x20, ["backspace"] = 0x08, ["delete"] = 0x2E, ["insert"] = 0x2D,
            ["escape"] = 0x1B, ["capslock"] = 0x14, ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22,
            ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28, ["win"] = 0x5B, ["menu"] = 0x5D,
            ["printscreen"] = 0x2C, ["pause"] = 0x13,
            ["volumeup"] = 0xAF, ["volumedown"] = 0xAE, ["mute"] = 0xAD, ["playpause"] = 0xB3, ["nexttrack"] = 0xB0, ["prevtrack"] = 0xB1,
            [";"] = 0xBA, ["="] = 0xBB, [","] = 0xBC, ["-"] = 0xBD, ["."] = 0xBE, ["/"] = 0xBF, ["`"] = 0xC0,
            ["["] = 0xDB, ["\\"] = 0xDC, ["]"] = 0xDD, ["'"] = 0xDE,
        };
        for (char c = 'a'; c <= 'z'; c++) m[c.ToString()] = (ushort)(c - 'a' + 0x41);
        for (char c = '0'; c <= '9'; c++) m[c.ToString()] = c;
        for (int i = 1; i <= 24; i++) m[$"f{i}"] = (ushort)(0x6F + i);
        return m;
    }

    private static readonly Dictionary<string, string> Aliases = new()
    {
        ["return"] = "enter", ["ret"] = "enter", ["newline"] = "enter", ["⏎"] = "enter", ["↩"] = "enter",
        ["esc"] = "escape", ["bksp"] = "backspace", ["⌫"] = "backspace", ["del"] = "delete", ["forwarddelete"] = "delete", ["ins"] = "insert",
        ["spacebar"] = "space", ["arrowup"] = "up", ["uparrow"] = "up", ["↑"] = "up", ["arrowdown"] = "down", ["downarrow"] = "down", ["↓"] = "down",
        ["arrowleft"] = "left", ["leftarrow"] = "left", ["←"] = "left", ["arrowright"] = "right", ["rightarrow"] = "right", ["→"] = "right",
        ["pgup"] = "pageup", ["page_up"] = "pageup", ["pgdn"] = "pagedown", ["pgdown"] = "pagedown", ["page_down"] = "pagedown",
        ["equal"] = "=", ["equals"] = "=", ["plus"] = "=", ["minus"] = "-", ["dash"] = "-", ["hyphen"] = "-", ["comma"] = ",", ["period"] = ".",
        ["dot"] = ".", ["slash"] = "/", ["backslash"] = "\\", ["semicolon"] = ";", ["quote"] = "'", ["apostrophe"] = "'", ["backtick"] = "`",
        ["leftbracket"] = "[", ["rightbracket"] = "]", ["caps"] = "capslock", ["windows"] = "win", ["start"] = "win", ["apps"] = "menu",
        ["contextmenu"] = "menu", ["prtsc"] = "printscreen",
    };

    private static readonly Dictionary<string, string> Shifted = new()
    {
        ["!"] = "1", ["@"] = "2", ["#"] = "3", ["$"] = "4", ["%"] = "5", ["^"] = "6", ["&"] = "7", ["*"] = "8", ["("] = "9", [")"] = "0",
        ["_"] = "-", ["+"] = "=", ["{"] = "[", ["}"] = "]", ["|"] = "\\", [":"] = ";", ["\""] = "'", ["<"] = ",", [">"] = ".", ["?"] = "/", ["~"] = "`",
    };

    /// <summary>Models trained on Mac shortcuts sometimes write <c>cmd</c>: on Windows that means Ctrl.</summary>
    public static Mods? Modifier(string raw) => raw.ToLowerInvariant() switch
    {
        "ctrl" or "control" or "ctl" or "cmd" or "command" => Mods.Ctrl,
        "shift" => Mods.Shift,
        "alt" or "option" or "opt" => Mods.Alt,
        "win" or "windows" or "super" or "meta" or "start" => Mods.Win,
        _ => null,
    };

    public static string? Canonical(string raw)
    {
        var lower = raw.ToLowerInvariant();
        if (Codes.ContainsKey(lower)) return lower;
        return Aliases.TryGetValue(lower, out var alias) ? alias : null;
    }

    public static KeyCombo? ParseCombo(string token)
    {
        var text = token.Trim();
        if (text.Length == 0) return null;
        int repeat = 1;
        int star = text.LastIndexOf('*');
        if (star > 0 && int.TryParse(text[(star + 1)..], out var n) && n > 0) { repeat = Math.Min(n, 100); text = text[..star]; }

        List<string> parts;
        if (text == "+") parts = ["+"];
        else if (text.EndsWith("++")) parts = [.. text[..^2].Split('+', StringSplitOptions.RemoveEmptyEntries), "+"];
        else parts = [.. text.Split('+', StringSplitOptions.RemoveEmptyEntries)];
        if (parts.Count == 0) return null;

        var key = parts[^1];
        var mods = Mods.None;
        foreach (var p in parts.Take(parts.Count - 1))
        {
            if (Modifier(p) is not { } m) return null;
            mods |= m;
        }
        // A lone uppercase letter means shift + letter; with other modifiers the case is ignored.
        if (mods == Mods.None && key.Length == 1 && char.IsAsciiLetterUpper(key[0])) mods = Mods.Shift;
        if (Canonical(key) is { } canonical) return new KeyCombo(mods, canonical, repeat);
        if (Shifted.TryGetValue(key, out var basic)) return new KeyCombo(mods | Mods.Shift, basic, repeat);
        return null;
    }
}
