using System.Diagnostics;
using System.Windows;
using FakeFullscreen.Native;
using FakeFullscreen.Services;

// The app runs elevated. Every native library it uses (user32, dwmapi, AMD's atiadlxx…)
// lives in System32, so never look in the exe's own folder first — a DLL planted next to a
// portable copy would otherwise load into an admin process.
[assembly: System.Runtime.InteropServices.DefaultDllImportSearchPaths(
    System.Runtime.InteropServices.DllImportSearchPath.System32)]

namespace FakeFullscreen;

public partial class App : Application
{
    private Mutex? _instanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        _instanceMutex = new Mutex(true, @"Local\FakeFullscreen_SingleInstance", out var isFirst);
        if (!isFirst)
        {
            ActivateExistingInstance();
            Shutdown();
            return;
        }

        base.OnStartup(e);
        // If a previous run crashed while a window was in fake fullscreen, un-mangle it.
        FullscreenController.TryRecoverFromPreviousCrash();
    }

    private static void ActivateExistingInstance()
    {
        try
        {
            var current = Process.GetCurrentProcess();
            foreach (var proc in Process.GetProcessesByName(current.ProcessName))
            {
                if (proc.Id == current.Id) continue;
                var hwnd = proc.MainWindowHandle;
                if (hwnd != IntPtr.Zero)
                {
                    Win32.ShowWindow(hwnd, Win32.SW_RESTORE);
                    Win32.SetForegroundWindow(hwnd);
                }
                proc.Dispose();
                break;
            }
        }
        catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
