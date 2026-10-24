using System;
using System.Threading;
using System.Windows;
using WinForms = System.Windows.Forms;

namespace ShutdownGuard;

public partial class App : System.Windows.Application
{
    private const string MutexName = @"Global\ShutdownGuard_SingleInstance_Mutex_2024";
    private static Mutex? _singleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        bool createdNew;
        _singleInstanceMutex = new Mutex(true, MutexName, out createdNew);

        if (!createdNew)
        {
            WinForms.MessageBox.Show(
                "ShutdownGuard уже запущен.\n\n" +
                "Проверьте иконку в системном трее (возле часов).\n" +
                "Двойной клик по ней — открыть окно.",
                "ShutdownGuard",
                WinForms.MessageBoxButtons.OK,
                WinForms.MessageBoxIcon.Information);

            Shutdown();
            return;
        }

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
        base.OnExit(e);
    }
}