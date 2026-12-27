using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace GameSentinel.App.Services;

/// <summary>
/// Registers global hotkey Ctrl+Shift+M so the user can bookmark freezes/blackouts while playing fullscreen.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int HotkeyId = 0x5A01;
    private const int WmHotkey = 0x0312;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint VkM = 0x4D;

    private HwndSource? _hwndSource;
    private IntPtr _handle;
    private bool _registered;

    public event EventHandler? HotkeyPressed;
    public bool IsRegistered => _registered;

    public bool Register(Window window)
    {
        try
        {
            var helper = new WindowInteropHelper(window);
            _handle = helper.EnsureHandle();
            _hwndSource = HwndSource.FromHwnd(_handle);
            _hwndSource?.AddHook(WndProc);

            _registered = RegisterHotKey(_handle, HotkeyId, ModControl | ModShift, VkM);
            return _registered;
        }
        catch
        {
            return false;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            HotkeyPressed?.Invoke(this, EventArgs.Empty);
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_registered && _handle != IntPtr.Zero)
        {
            try { UnregisterHotKey(_handle, HotkeyId); } catch { }
            _registered = false;
        }
        if (_hwndSource != null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
