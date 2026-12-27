using System.Runtime.InteropServices;
using Glide.Core;
using static Glide.App.Native;

namespace Glide.App;

/// <summary>Moves the mouse and presses keys with SendInput.</summary>
internal static class Input
{
    /// <summary>Marks our own events, so they aren't taken for the user's.</summary>
    public const nint Marker = 0x474C4944;

    private const uint KeyUp = 2, Unicode = 4, Extended = 1;
    private const uint MoveFlag = 1, Absolute = 0x8000, VirtualDesk = 0x4000, Wheel = 0x800, HWheel = 0x1000;

    private static void Send(params INPUT[] inputs)
    {
        if (inputs.Length > 0 && SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) != inputs.Length)
            throw new StepFailedException("Windows blocked the input. The window in front may belong to an app running as administrator, or the PC is locked");
    }

    private static INPUT Mouse(uint flags, int x = 0, int y = 0, int data = 0) =>
        new() { Type = 0, U = new INPUTUNION { Mouse = new MOUSEINPUT { X = x, Y = y, Data = unchecked((uint)data), Flags = flags, Extra = Marker } } };

    private static INPUT Key(ushort vk, bool up)
    {
        // Arrows, Home, Delete and the like are "extended" keys; without the flag they act as the number pad.
        bool extended = vk is >= 0x21 and <= 0x2E or 0x5B or 0x5C or 0x5D or >= 0xA6 and <= 0xB7;
        return new() { Type = 1, U = new INPUTUNION { Key = new KEYBDINPUT { Vk = vk, Scan = (ushort)MapVirtualKeyW(vk, 0), Flags = (up ? KeyUp : 0) | (extended ? Extended : 0), Extra = Marker } } };
    }

    private static INPUT Char(char c, bool up) =>
        new() { Type = 1, U = new INPUTUNION { Key = new KEYBDINPUT { Scan = c, Flags = Unicode | (up ? KeyUp : 0), Extra = Marker } } };

    public static Pt Position => GetCursorPos(out var p) ? new Pt(p.X, p.Y) : default;

    public static void MoveTo(Pt p)
    {
        // Absolute positions run from 0 to 65535 over all monitors together.
        double x = GetSystemMetrics(76), y = GetSystemMetrics(77), w = Math.Max(1, GetSystemMetrics(78)), h = Math.Max(1, GetSystemMetrics(79));
        Send(Mouse(MoveFlag | Absolute | VirtualDesk, (int)Math.Ceiling((p.X - x) * 65536 / w), (int)Math.Ceiling((p.Y - y) * 65536 / h)));
    }

    public static async Task Travel(Pt to, TimeSpan time, CancellationToken ct)
    {
        var from = Position;
        int steps = (int)(time.TotalMilliseconds / 12);
        for (int i = 1; i < steps; i++)
        {
            double t = (double)i / steps, eased = t * t * (3 - 2 * t);
            MoveTo(new Pt(from.X + (to.X - from.X) * eased, from.Y + (to.Y - from.Y) * eased));
            await Task.Delay(12, ct);
        }
        MoveTo(to);
        await Task.Delay(15, ct); // Hover effects.
    }

    private static readonly (Mods Mod, ushort Vk)[] ModKeys = [(Mods.Ctrl, 0x11), (Mods.Alt, 0x12), (Mods.Shift, 0x10), (Mods.Win, 0x5B)];

    private static void Hold(Mods mods, bool up) => Send(ModKeys.Where(m => mods.HasFlag(m.Mod)).Select(m => Key(m.Vk, up)).ToArray());

    public static async Task Click(MouseButton button, int count, Mods mods, CancellationToken ct)
    {
        var (down, up) = button switch { MouseButton.Right => (8u, 16u), MouseButton.Middle => (32u, 64u), _ => (2u, 4u) };
        Hold(mods, false);
        try
        {
            for (int i = 0; i < count; i++)
            {
                Send(Mouse(down));
                await Task.Delay(15, CancellationToken.None); // Never leave a button pressed.
                Send(Mouse(up));
                if (i + 1 < count) await Task.Delay(40, ct);
            }
        }
        finally { Hold(mods, true); }
    }

    public static async Task Drag(Pt to, TimeSpan time, CancellationToken ct)
    {
        Send(Mouse(2));
        try { await Task.Delay(80, ct); await Travel(to, time, ct); await Task.Delay(80, ct); }
        finally { Send(Mouse(4)); }
    }

    public static async Task Scroll(int dx, int dy, CancellationToken ct)
    {
        // One notch (120) scrolls three lines by default.
        for (int left = dy; left != 0;) { int n = Math.Clamp(left, -3, 3); Send(Mouse(Wheel, data: -n * 40)); left -= n; await Task.Delay(8, ct); }
        for (int left = dx; left != 0;) { int n = Math.Clamp(left, -3, 3); Send(Mouse(HWheel, data: n * 40)); left -= n; await Task.Delay(8, ct); }
    }

    public static async Task Type(string text, CancellationToken ct)
    {
        for (int i = 0; i < text.Length; i++)
        {
            Send(Char(text[i], false), Char(text[i], true));
            if (i % 4 == 3) await Task.Delay(1, ct); // Some apps drop characters that arrive all at once.
        }
    }

    public static async Task Press(KeyCombo combo, CancellationToken ct)
    {
        ushort vk = KeyNames.Codes[combo.Key];
        // Punctuation sits on different keys in other keyboard layouts.
        if (combo.Key.Length == 1 && !char.IsAsciiLetterOrDigit(combo.Key[0]) && VkKeyScanW(combo.Key[0]) is var scan and not -1 && scan >> 8 == 0) vk = (ushort)(scan & 0xFF);
        for (int i = 0; i < combo.Repeat; i++)
        {
            Hold(combo.Mods, false);
            try
            {
                Send(Key(vk, false));
                await Task.Delay(8, CancellationToken.None);
                Send(Key(vk, true));
            }
            finally { Hold(combo.Mods, true); }
            await Task.Delay(15, ct);
        }
    }

    /// <summary>Waits until the user let go of the modifiers of the shortcut that started this.</summary>
    public static async Task ModifiersReleased(CancellationToken ct)
    {
        for (int i = 0; i < 60 && new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C }.Any(k => GetAsyncKeyState(k) < 0); i++) await Task.Delay(25, ct);
    }

    /// <summary>
    /// Windows only lets the app that got the last input change the window in front; a key event of our own counts. The
    /// key code is unassigned, so it does nothing anywhere.
    /// </summary>
    public static void AllowForeground() => Send(Key(0xE8, false), Key(0xE8, true));
}
