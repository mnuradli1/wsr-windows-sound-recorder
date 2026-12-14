using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace WSR.Windows.Services;

internal sealed class GlobalHotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModNoRepeat = 0x4000;
    // RegisterHotKey requires application-defined IDs in the 0x0000-0xBFFF
    // range when a window handle is supplied. A process-id-derived value can
    // exceed that range and make registration fail on every normal process.
    private const int HotkeyId = 0x5753;
    private readonly int registrationId;
    private HwndSource? source;
    private nint windowHandle;
    private bool registered;

    public GlobalHotkeyService(int hotkeyId = HotkeyId)
    {
        registrationId = Math.Clamp(hotkeyId, 0x0001, 0xBFFF);
    }

    public event Action? Pressed;

    public bool Register(Window window, ModifierKeys modifiers, Key key)
    {
        DisposeRegistration();
        windowHandle = new WindowInteropHelper(window).Handle;
        source = HwndSource.FromHwnd(windowHandle);
        if (windowHandle == 0 || source is null)
        {
            return false;
        }

        source.AddHook(WindowProc);
        var virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);
        registered = RegisterHotKey(windowHandle, registrationId, (uint)modifiers | ModNoRepeat, virtualKey);
        if (!registered)
        {
            source.RemoveHook(WindowProc);
            source = null;
            windowHandle = 0;
        }

        return registered;
    }

    public void Dispose()
    {
        DisposeRegistration();
    }

    private nint WindowProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == WmHotkey && wParam.ToInt32() == registrationId)
        {
            handled = true;
            Pressed?.Invoke();
        }

        return 0;
    }

    private void DisposeRegistration()
    {
        if (registered && windowHandle != 0)
        {
            _ = UnregisterHotKey(windowHandle, registrationId);
        }

        if (source is not null)
        {
            source.RemoveHook(WindowProc);
        }

        registered = false;
        source = null;
        windowHandle = 0;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint windowHandle, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint windowHandle, int id);
}
