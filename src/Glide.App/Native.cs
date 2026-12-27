using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Glide.Core;

namespace Glide.App;

/// <summary>The Win32 calls Glide uses.</summary>
internal static class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; public readonly Box ToBox() => new(Left, Top, Right - Left, Bottom - Top); }
    [StructLayout(LayoutKind.Sequential)] public struct MONITORINFO { public int Size; public RECT Monitor, Work; public uint Flags; }

    [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int X, Y; public uint Data, Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Sequential)] public struct KEYBDINPUT { public ushort Vk, Scan; public uint Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Explicit)] public struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT Mouse; [FieldOffset(0)] public KEYBDINPUT Key; }
    [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint Type; public INPUTUNION U; }

    [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] public static extern uint MapVirtualKeyW(uint code, uint type);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern short VkKeyScanW(char c);
    [DllImport("user32.dll")] public static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(nint w);
    [DllImport("user32.dll")] public static extern bool ShowWindow(nint w, int cmd);
    [DllImport("user32.dll")] public static extern bool IsIconic(nint w);
    [DllImport("user32.dll")] public static extern bool IsWindow(nint w);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(nint w);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(nint w, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint w, StringBuilder s, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint w, StringBuilder s, int max);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(nint w, out RECT r);
    [DllImport("user32.dll")] public static extern nint MonitorFromWindow(nint w, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(POINT p, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfoW(nint monitor, ref MONITORINFO info);
    public delegate bool EnumWindowsProc(nint w, nint data);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc proc, nint data);
    [DllImport("user32.dll")] public static extern nint GetDlgItem(nint dialog, int id);
    [DllImport("user32.dll")] public static extern nint SendMessageTimeoutW(nint w, uint msg, nint wp, nint lp, uint flags, uint ms, out nint result);
    [DllImport("user32.dll")] public static extern bool RegisterHotKey(nint w, int id, uint mods, uint vk);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(nint w, int id);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(nint w, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static extern nint GetWindowLongPtr(nint w, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] public static extern nint SetWindowLongPtr(nint w, int index, nint value);
    [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(nint w, uint affinity);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint w, int attribute, out int value, int size);
    public delegate nint HookProc(int code, nint wp, nint lp);
    [DllImport("user32.dll", SetLastError = true)] public static extern nint SetWindowsHookExW(int id, HookProc proc, nint module, uint thread);
    [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] public static extern nint CallNextHookEx(nint hook, int code, nint wp, nint lp);
    public delegate void WinEventProc(nint hook, uint e, nint w, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll")] public static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventProc proc, uint pid, uint thread, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern nint GetModuleHandleW(string? name);

    public static string Title(nint w) { var s = new StringBuilder(512); GetWindowTextW(w, s, s.Capacity); return s.ToString(); }
    public static string ClassName(nint w) { var s = new StringBuilder(256); GetClassNameW(w, s, s.Capacity); return s.ToString(); }
    public static int Pid(nint w) { GetWindowThreadProcessId(w, out var pid); return (int)pid; }
    public static bool IsOurs(nint w) => Pid(w) == Environment.ProcessId;
    /// <summary>Hidden by the system although "visible": suspended Store apps, windows on other desktops.</summary>
    public static bool IsCloaked(nint w) => DwmGetWindowAttribute(w, 14, out var cloaked, 4) == 0 && cloaked != 0;
    public static Box Frame(nint w) => GetWindowRect(w, out var r) ? r.ToBox() : default;

    /// <summary>Visible top-level windows, front to back.</summary>
    public static List<nint> OpenWindows()
    {
        var list = new List<nint>();
        EnumWindows((w, _) => { if (IsWindowVisible(w) && !IsCloaked(w)) list.Add(w); return true; }, 0);
        return list;
    }

    public static Box MonitorArea(nint window)
    {
        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        return GetMonitorInfoW(MonitorFromWindow(window, 1), ref info) ? info.Monitor.ToBox() : new Box(0, 0, GetSystemMetrics(0), GetSystemMetrics(1));
    }

    public static Box MonitorAt(Pt p)
    {
        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        return GetMonitorInfoW(MonitorFromPoint(new POINT { X = (int)p.X, Y = (int)p.Y }, 2), ref info) ? info.Monitor.ToBox() : default;
    }

    private static readonly Dictionary<int, (string App, string Process)> Names = [];

    /// <summary>The display name and process name of the app a window belongs to.</summary>
    public static (string App, string Process) AppOf(nint w)
    {
        if (w == 0) return ("", "");
        int pid = Pid(w);
        lock (Names)
        {
            if (Names.Count > 500) Names.Clear(); // Process ids are reused.
            if (!Names.TryGetValue(pid, out var name))
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    var process = p.ProcessName.ToLowerInvariant();
                    string? shown = null;
                    try { shown = p.MainModule?.FileVersionInfo.FileDescription; } catch (System.ComponentModel.Win32Exception) { } // An administrator's app.
                    name = (string.IsNullOrWhiteSpace(shown) ? p.ProcessName : shown.Trim(), process);
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException) { name = ("", ""); }
                Names[pid] = name;
            }
            // Store apps share one host process; their window title is the app's name.
            return name.Process == "applicationframehost" ? (Title(w), Title(w).ToLowerInvariant()) : name;
        }
    }
}
