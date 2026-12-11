using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace OnScreenGifs;

// A system-wide hotkey that works even while another app has focus.
sealed class GlobalHotKey : IDisposable
{
    public const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_NOREPEAT = 0x4000;
    const int WM_HOTKEY = 0x0312;
    const int Id = 0x4F53; // arbitrary

    readonly HwndSource source;
    readonly Action callback;

    public bool IsRegistered { get; }

    public GlobalHotKey(uint modifiers, uint virtualKey, Action callback)
    {
        this.callback = callback;
        // A hidden message-only window (parent HWND_MESSAGE) receives the WM_HOTKEY messages.
        source = new HwndSource(new HwndSourceParameters("OnScreenGifsHotKey")
        {
            WindowStyle = 0,
            ParentWindow = new IntPtr(-3),
        });
        source.AddHook(WndProc);
        IsRegistered = RegisterHotKey(source.Handle, Id, modifiers | MOD_NOREPEAT, virtualKey);
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == Id)
        {
            callback();
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (IsRegistered) UnregisterHotKey(source.Handle, Id);
        source.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
