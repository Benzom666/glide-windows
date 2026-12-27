using System.Runtime.InteropServices;
using System.Windows.Interop;
using static Glide.App.Native;

namespace Glide.App;

/// <summary>The global shortcuts, the user's own mouse and keyboard use, and changes of the window in front.</summary>
internal sealed class Hooks : IDisposable
{
    private readonly HwndSource source = new(new HwndSourceParameters("Glide shortcuts") { Width = 0, Height = 0, WindowStyle = 0 });
    private readonly HookProc keyboard, mouse; // Held here: Windows keeps only the pointer.
    private readonly WinEventProc foreground;
    private readonly nint keyboardHook, mouseHook;

    /// <summary>The user pressed a key or button, or scrolled; not our own input.</summary>
    public event Action? UserActed;
    public event Action<nint>? ForegroundChanged;

    public bool CallRegistered { get; }

    public Hooks(Action call, Action stop)
    {
        const uint Ctrl = 2, Alt = 1, NoRepeat = 0x4000;
        source.AddHook((nint _, int msg, nint wp, nint _, ref bool handled) =>
        {
            if (msg != 0x0312) return 0;
            handled = true;
            if (wp == 1) call(); else stop();
            return 0;
        });
        CallRegistered = RegisterHotKey(source.Handle, 1, Ctrl | Alt | NoRepeat, 0x20);
        RegisterHotKey(source.Handle, 2, Ctrl | Alt | NoRepeat, 0x08);

        keyboard = (code, wp, lp) =>
        {
            // Bit 4: injected by a program.
            if (code >= 0 && (wp is 0x100 or 0x104) && (Marshal.ReadInt32(lp, 8) & 0x10) == 0 && Marshal.ReadInt32(lp) is not (0x10 or 0x11 or 0x12 or >= 0xA0 and <= 0xA5)) UserActed?.Invoke();
            return CallNextHookEx(0, code, wp, lp);
        };
        mouse = (code, wp, lp) =>
        {
            // Buttons and wheel only: a bumped mouse is not a takeover.
            if (code >= 0 && wp is 0x201 or 0x204 or 0x207 or 0x20A && (Marshal.ReadInt32(lp, 12) & 1) == 0) UserActed?.Invoke();
            return CallNextHookEx(0, code, wp, lp);
        };
        foreground = (_, _, w, _, _, _, _) => ForegroundChanged?.Invoke(w);
        var module = GetModuleHandleW(null);
        keyboardHook = SetWindowsHookExW(13, keyboard, module, 0);
        mouseHook = SetWindowsHookExW(14, mouse, module, 0);
        SetWinEventHook(3, 3, 0, foreground, 0, 0, 0);
    }

    public void Dispose()
    {
        UnregisterHotKey(source.Handle, 1);
        UnregisterHotKey(source.Handle, 2);
        UnhookWindowsHookEx(keyboardHook);
        UnhookWindowsHookEx(mouseHook);
        source.Dispose();
    }
}
