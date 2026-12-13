using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using ImageCommander.UI.ViewModels;

namespace ImageCommander.UI;

public partial class MainWindow : Window
{
    private const int WM_DEVICECHANGE = 0x0219;

    private readonly MainViewModel _vm;
    private bool _closingAfterStop;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel(Dispatcher);
        DataContext = _vm;

        // Keep the newest log line in view.
        ((INotifyCollectionChanged)LogList.Items).CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Add && LogList.Items.Count > 0)
                LogList.ScrollIntoView(LogList.Items[^1]);
        };

        _vm.RecognitionRequested += () => RecognitionTab.IsSelected = true;

        Loaded += (_, _) => _vm.Start();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Windows tells every top level window about USB devices coming and going.
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg == WM_DEVICECHANGE) _vm.DevicesChanged();
            return IntPtr.Zero;
        });
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closingAfterStop || (!_vm.IsImporting && !_vm.Duplicates.IsScanning && !_vm.Recognition.IsBusy && !_vm.People.IsBusy)) return;

        e.Cancel = true;
        if (_vm.IsImporting)
        {
            var answer = MessageBox.Show(this,
                "Pictures are still being copied. Stop now? Nothing is lost: the rest is copied the next time the phone is connected.",
                "ImageCommander", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
        }
        // A running duplicate scan or analysis is just stopped; what was computed so far is saved.

        IsEnabled = false;
        Title = "ImageCommander – stopping…";
        await _vm.StopAllAsync();
        _closingAfterStop = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _vm.Dispose();
        base.OnClosed(e);
    }
}
