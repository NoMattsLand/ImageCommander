using System.Windows;
using System.Windows.Threading;
using ImageCommander.Logic.Infrastructure;

namespace ImageCommander.UI;

public partial class App : Application
{
    private Mutex? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Two running copies would import the same phone twice at once.
        _singleInstance = new Mutex(true, @"Local\ImageCommander.SingleInstance", out bool isFirst);
        if (!isFirst)
        {
            MessageBox.Show("ImageCommander is already running.", "ImageCommander", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUnhandledException;
        base.OnStartup(e);
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        FileLog.Write($"Unexpected error: {e.Exception}");
        MessageBox.Show($"Unexpected error: {e.Exception.Message}\n\nDetails are in the log file.", "ImageCommander",
            MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
