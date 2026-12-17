using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using NotMEM.App.Interop;

namespace NotMEM.App.Services;

public sealed class KeyboardHookService : IDisposable
{
    private readonly NativeMethods.LowLevelKeyboardProc _proc;
    private readonly Func<bool> _isTargetFocused;
    private IntPtr _hookId = IntPtr.Zero;
    private long _lastTriggerTicks;
    private bool _disposed;

    public event Action? CtrlSPressed;

    public KeyboardHookService(Func<bool> isTargetFocused)
    {
        _isTargetFocused = isTargetFocused;
        _proc = HookCallback;
    }

    public void Start()
    {
        if (_hookId != IntPtr.Zero || _disposed)
            return;

        var hMod = NativeMethods.GetModuleHandle(null);
        _hookId = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _proc, hMod, 0);
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == (IntPtr)NativeMethods.WM_KEYDOWN || wParam == (IntPtr)NativeMethods.WM_SYSKEYDOWN))
        {
            var kb = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
            if (kb.vkCode == NativeMethods.VK_S)
            {
                bool ctrlDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0;
                bool altDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0;
                if (ctrlDown && !altDown && _isTargetFocused())
                {
                    long now = Environment.TickCount64;
                    if (now - _lastTriggerTicks > 250)
                    {
                        _lastTriggerTicks = now;
                        Application.Current?.Dispatcher.BeginInvoke(() => CtrlSPressed?.Invoke());
                    }
                }
            }
        }

        return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_hookId != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
    }
}
