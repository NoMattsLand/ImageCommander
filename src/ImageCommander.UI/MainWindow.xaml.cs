using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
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

        _vm.Recognition.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RecognitionViewModel.Selected) && _vm.Recognition.IsTileMode
                && _vm.Recognition.RowOf(_vm.Recognition.Selected) is { } row)
                TileList.ScrollIntoView(row);
            else if (e.PropertyName == nameof(RecognitionViewModel.ShowPreview))
                ShowPreviewColumn(_vm.Recognition.ShowPreview);
        };
        ShowPreviewColumn(_vm.Recognition.ShowPreview);

        Loaded += (_, _) =>
        {
            _vm.Recognition.DpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            _vm.Start();
        };
        DpiChanged += (_, e) => _vm.Recognition.DpiScale = e.NewDpi.DpiScaleX;
    }

    // ---- Bilder ansehen ---------------------------------------------------------------------

    private GridLength _previewWidth = new(300);

    /// <summary>Hides the preview column (and its splitter) so the pictures get the room; remembers its width.</summary>
    private void ShowPreviewColumn(bool show)
    {
        if (show)
        {
            PreviewColumn.MinWidth = 160;
            PreviewColumn.Width = _previewWidth;
            PreviewSplitterColumn.Width = new GridLength(10);
        }
        else
        {
            if (PreviewColumn.Width.Value > 0) _previewWidth = PreviewColumn.Width;
            PreviewColumn.MinWidth = 0;
            PreviewColumn.Width = new GridLength(0);
            PreviewSplitterColumn.Width = new GridLength(0);
        }
    }

    private void TileList_SizeChanged(object sender, SizeChangedEventArgs e) =>
        _vm.Recognition.TileAreaWidth = e.NewSize.Width;

    /// <summary>A click on a tile is handled by the tile; give the list the keyboard for the arrow keys.</summary>
    private void TileList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => TileList.Focus();

    /// <summary>Arrow keys move between tiles, Enter opens the picture.</summary>
    private void TileList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var r = _vm.Recognition;
        switch (e.Key)
        {
            case Key.Left: r.MoveSelection(-1); break;
            case Key.Right: r.MoveSelection(1); break;
            case Key.Up: r.MoveSelection(-r.Columns); break;
            case Key.Down: r.MoveSelection(r.Columns); break;
            case Key.PageUp: r.MoveSelection(-r.Columns * Math.Max(1, (int)(TileList.ActualHeight / r.TileHeight))); break;
            case Key.PageDown: r.MoveSelection(r.Columns * Math.Max(1, (int)(TileList.ActualHeight / r.TileHeight))); break;
            case Key.Home: r.SelectEdge(last: false); break;
            case Key.End: r.SelectEdge(last: true); break;
            case Key.Enter: r.OpenFileCommand.Execute(null); break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>Ctrl + mouse wheel makes the tiles bigger or smaller.</summary>
    private void TileList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        _vm.Recognition.TileSize += e.Delta > 0 ? 20 : -20;
        e.Handled = true;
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
