using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Win32;
using OpenVJ.Platform.Contract;

namespace OpenVJ.Host.Win;

/// <summary>
/// Win32 display-state monitor (spec §11.5): WTS session lock/unlock and console-display on/off arrive as window
/// messages, so the host hooks the main window's WndProc and forwards one state-changed event. The window's
/// minimized state is the shell's concern, not this monitor's.
/// </summary>
public sealed class WindowsDisplayStateMonitor : IDisplayStateMonitor
{
    private const uint WmPowerBroadcast = 0x0218;
    private const uint WmWtsSessionChange = 0x02B1;
    private const int PbtPowerSettingChange = 0x8013;
    private const int WtsSessionLock = 7;
    private const int WtsSessionUnlock = 8;
    private const uint NotifyForThisSession = 0;
    private const uint DeviceNotifyWindowHandle = 0;
    private static readonly Guid GuidConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    private readonly Window _window;
    private Win32Properties.CustomWndProcHookCallback? _hook;
    private nint _hwnd;
    private nint _powerNotifyHandle;
    private bool _wtsRegistered;
    private bool _sessionLocked;
    private bool _displayOff;
    private bool _disposed;

    public WindowsDisplayStateMonitor(Window window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
    }

    public bool IsSuspended => _sessionLocked || _displayOff;

    public event Action? Changed;

    public void Attach(nint hwnd)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (hwnd == 0 || _hook is not null)
            return;

        _hwnd = hwnd;
        _hook = WndProcHook;
        Win32Properties.AddWndProcHookCallback(_window, _hook);
        _wtsRegistered = WTSRegisterSessionNotification(hwnd, NotifyForThisSession);
        Guid displayGuid = GuidConsoleDisplayState;
        _powerNotifyHandle = RegisterPowerSettingNotification(hwnd, in displayGuid, DeviceNotifyWindowHandle);
    }

    public void Detach()
    {
        if (_hook is not null)
        {
            Win32Properties.RemoveWndProcHookCallback(_window, _hook);
            _hook = null;
        }

        if (_powerNotifyHandle != 0)
        {
            UnregisterPowerSettingNotification(_powerNotifyHandle);
            _powerNotifyHandle = 0;
        }

        if (_wtsRegistered && _hwnd != 0)
        {
            WTSUnRegisterSessionNotification(_hwnd);
            _wtsRegistered = false;
        }

        _hwnd = 0;
        _sessionLocked = false;
        _displayOff = false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Detach();
    }

    private nint WndProcHook(nint hWnd, uint msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmWtsSessionChange)
        {
            int state = unchecked((int)wParam);
            switch (state)
            {
                case WtsSessionLock:
                    _sessionLocked = true;
                    Changed?.Invoke();
                    break;
                case WtsSessionUnlock:
                    _sessionLocked = false;
                    Changed?.Invoke();
                    break;
            }
        }
        else if (msg == WmPowerBroadcast && unchecked((int)wParam) == PbtPowerSettingChange && lParam != 0)
        {
            // POWERBROADCAST_SETTING: GUID (16B) + DWORD DataLength (4B) + DWORD Data at offset 20.
            Guid setting = Marshal.PtrToStructure<Guid>(lParam);
            int length = Marshal.ReadInt32(lParam, 16);
            if (setting == GuidConsoleDisplayState && length >= 4)
            {
                _displayOff = Marshal.ReadInt32(lParam, 20) == 0;
                Changed?.Invoke();
            }
        }

        return 0;
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSRegisterSessionNotification(nint hWnd, uint dwFlags);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSUnRegisterSessionNotification(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint RegisterPowerSettingNotification(nint hRecipient, in Guid powerSettingGuid, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterPowerSettingNotification(nint handle);
}
