using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Input;
using System.Windows.Interop;

namespace OnScreenGifs;

// A key combination such as Ctrl+Alt+1. Stored in overlays.json as text.
readonly record struct HotKeyCombo(ModifierKeys Modifiers, Key Key)
{
    public static readonly HotKeyCombo EditMode = new(ModifierKeys.Control | ModifierKeys.Alt, Key.O);

    // A global hotkey steals that combination from every other program, so a plain key
    // (or Shift + key) would break typing. F-keys alone are allowed.
    public bool IsAllowed =>
        (Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0
        || Key is >= Key.F1 and <= Key.F24;

    public static bool IsModifierKey(Key key) => key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt
        or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin;

    public override string ToString() => FormatModifiers(Modifiers) + KeyName(Key);

    public static string FormatModifiers(ModifierKeys modifiers)
    {
        var text = new StringBuilder();
        if ((modifiers & ModifierKeys.Control) != 0) text.Append("Ctrl+");
        if ((modifiers & ModifierKeys.Alt) != 0) text.Append("Alt+");
        if ((modifiers & ModifierKeys.Shift) != 0) text.Append("Shift+");
        if ((modifiers & ModifierKeys.Windows) != 0) text.Append("Win+");
        return text.ToString();
    }

    static string KeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => "Num" + (key - Key.NumPad0),
        _ => key.ToString(),
    };

    public static HotKeyCombo? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var modifiers = ModifierKeys.None;
        Key? key = null;
        foreach (string raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl" or "control": modifiers |= ModifierKeys.Control; break;
                case "alt": modifiers |= ModifierKeys.Alt; break;
                case "shift": modifiers |= ModifierKeys.Shift; break;
                case "win" or "windows": modifiers |= ModifierKeys.Windows; break;
                default:
                    if (raw.Length == 1 && char.IsDigit(raw[0])) key = Key.D0 + (raw[0] - '0');
                    else if (raw.StartsWith("Num", StringComparison.OrdinalIgnoreCase) && raw.Length == 4 && char.IsDigit(raw[3]))
                        key = Key.NumPad0 + (raw[3] - '0');
                    else if (Enum.TryParse<Key>(raw, ignoreCase: true, out var parsed)) key = parsed;
                    else return null;
                    break;
            }
        }
        return key is { } k ? new HotKeyCombo(modifiers, k) : null;
    }
}

// System-wide hotkeys that work even while another app has focus. One hidden message-only
// window receives the WM_HOTKEY messages for all of them.
sealed class HotKeyHost : IDisposable
{
    const int WM_HOTKEY = 0x0312;
    const uint MOD_NOREPEAT = 0x4000;

    readonly HwndSource source;
    readonly Dictionary<int, Action> actions = new();
    int nextId = 1;

    public HotKeyHost()
    {
        source = new HwndSource(new HwndSourceParameters("OnScreenGifsHotKeys")
        {
            WindowStyle = 0,
            ParentWindow = new IntPtr(-3), // HWND_MESSAGE
        });
        source.AddHook(WndProc);
    }

    // Returns an id for Unregister, or 0 if the combination is taken (usually by another program).
    public int Register(HotKeyCombo combo, Action action)
    {
        int id = nextId++;
        // WPF's ModifierKeys use the same bit values as Win32's MOD_ALT/CONTROL/SHIFT/WIN.
        uint modifiers = (uint)combo.Modifiers | MOD_NOREPEAT;
        uint vk = (uint)KeyInterop.VirtualKeyFromKey(combo.Key);
        if (!RegisterHotKey(source.Handle, id, modifiers, vk)) return 0;
        actions[id] = action;
        return id;
    }

    public void Unregister(int id)
    {
        if (actions.Remove(id)) UnregisterHotKey(source.Handle, id);
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && actions.TryGetValue(wParam.ToInt32(), out var action))
        {
            action();
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        foreach (int id in actions.Keys) UnregisterHotKey(source.Handle, id);
        actions.Clear();
        source.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
