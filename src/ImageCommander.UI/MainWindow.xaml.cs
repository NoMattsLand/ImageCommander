using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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

        _vm.RecognitionRequested += () => { RecognitionTab.IsSelected = true; ViewerSubTab.IsSelected = true; };

        _vm.Recognition.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RecognitionViewModel.Selected))
            {
                if (_vm.Recognition.IsTileMode && _vm.Recognition.RowOf(_vm.Recognition.Selected) is { } row)
                    TileList.ScrollIntoView(row);
                SyncGrid(ListGrid);
                SyncGrid(PictureListGrid);
            }
            else if (e.PropertyName == nameof(RecognitionViewModel.ViewModeIndex))
            {
                SyncGrid(ListGrid);
                SyncGrid(PictureListGrid);
            }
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

    // ---- Bilder ansehen: marking several pictures, dragging them onto an album ---------------------

    private const string PhotosFormat = "ImageCommander.PhotoPaths";
    private PhotoHitViewModel? _pressedHit;
    private Point _hitPressPoint;
    private bool _hitClickDeferred; // a click on one of several marked pictures waits for mouse up, so a drag keeps them all
    private bool _syncingGrid;

    /// <summary>The picture under the mouse in the list, the list with pictures or the tiles.</summary>
    private static PhotoHitViewModel? HitAt(object? source)
    {
        for (var d = source as DependencyObject; d != null;
             d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
        {
            if (d is FrameworkElement { DataContext: PhotoHitViewModel hit }) return hit;
            if (d is DataGridColumnHeader or ScrollBar) return null;
        }
        return null;
    }

    /// <summary>Shows the marked pictures as the selection of a list view (the view model holds the marks).</summary>
    private void SyncGrid(DataGrid grid)
    {
        var marked = _vm.Recognition.Results.Where(h => h.IsSelected).ToList();
        if (grid.SelectedItems.Count == marked.Count && marked.All(grid.SelectedItems.Contains)) return;
        _syncingGrid = true;
        try
        {
            grid.SelectedItems.Clear();
            foreach (var h in marked) grid.SelectedItems.Add(h);
            if (grid.IsVisible && _vm.Recognition.Selected is { } selected) grid.ScrollIntoView(selected);
        }
        finally { _syncingGrid = false; }
    }

    /// <summary>Clicks in a list view (Ctrl and Shift as usual) become the marked pictures.</summary>
    private void ResultGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingGrid || !ReferenceEquals(e.OriginalSource, sender) || sender is not DataGrid { IsVisible: true } grid) return;
        var marked = grid.SelectedItems.OfType<PhotoHitViewModel>().ToList();
        var primary = e.AddedItems.OfType<PhotoHitViewModel>().LastOrDefault()
                      ?? (marked.Contains(_vm.Recognition.Selected!) ? _vm.Recognition.Selected : marked.LastOrDefault());
        _vm.Recognition.SetMarked(marked, primary);
    }

    private void Results_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pressedHit = null;
        _hitClickDeferred = false;
        bool tiles = ReferenceEquals(sender, TileList);
        if (tiles) TileList.Focus(); // the arrow keys go to the tiles
        if (HitAt(e.OriginalSource) is not { } hit) return;
        var r = _vm.Recognition;

        if (e.ClickCount == 2)
        {
            if (tiles) { r.Selected = hit; r.OpenFileCommand.Execute(null); e.Handled = true; }
            return; // the lists open it with their own double click
        }
        _pressedHit = hit;
        _hitPressPoint = e.GetPosition((IInputElement)sender);
        _hitClickDeferred = Keyboard.Modifiers == ModifierKeys.None && hit.IsSelected && r.MarkedCount > 1;
        if (_hitClickDeferred) { ((UIElement)sender).Focus(); e.Handled = true; }
        else if (tiles) { r.ClickHit(hit, Keyboard.Modifiers); e.Handled = true; }
        // in the lists the DataGrid selects the row itself (SelectionChanged)
    }

    private void Results_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_pressedHit is not { } hit || e.LeftButton != MouseButtonState.Pressed) return;
        var d = e.GetPosition((IInputElement)sender) - _hitPressPoint;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        var paths = hit.IsSelected ? _vm.Recognition.MarkedHits().Select(h => h.RelativePath).ToList() : [hit.RelativePath];
        _pressedHit = null;
        _hitClickDeferred = false;
        DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(PhotosFormat, paths), DragDropEffects.Copy);
        e.Handled = true;
    }

    private void Results_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_hitClickDeferred && _pressedHit is { } hit) _vm.Recognition.Selected = hit; // a click without drag: only this one
        _pressedHit = null;
        _hitClickDeferred = false;
    }

    /// <summary>A right click on a picture that is not marked selects it, so the menu acts on it.</summary>
    private void Results_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (HitAt(e.OriginalSource) is { IsSelected: false } hit) _vm.Recognition.Selected = hit;
    }

    private ListBoxItem? AlbumItemAt(DragEventArgs e) =>
        e.Data.GetDataPresent(PhotosFormat) && Ancestor<ListBoxItem>(e.OriginalSource as DependencyObject) is { DataContext: AlbumItem { IsAlbum: true } } item
            ? item : null;

    private void AlbumsList_DragOver(object sender, DragEventArgs e)
    {
        var item = AlbumItemAt(e);
        SetDropTarget(item);
        e.Effects = item != null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void AlbumsList_DragLeave(object sender, DragEventArgs e) => SetDropTarget(null);

    private async void AlbumsList_Drop(object sender, DragEventArgs e)
    {
        var item = AlbumItemAt(e);
        SetDropTarget(null);
        if (item?.DataContext is AlbumItem album && e.Data.GetData(PhotosFormat) is List<string> paths)
            await _vm.Recognition.AddToAlbumAsync(album, paths);
    }

    /// <summary>Ähnliche Bilder: arrow keys move the big preview, space or Delete marks, Enter opens.</summary>
    private void SimilarList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var s = _vm.Similar;
        if (Keyboard.FocusedElement is CheckBox && e.Key == Key.Space) return; // the checkbox toggles itself
        switch (e.Key)
        {
            case Key.Left or Key.Up: s.MoveCurrent(-1); break;
            case Key.Right or Key.Down: s.MoveCurrent(1); break;
            case Key.Space or Key.Delete: s.ToggleCurrentMark(); break;
            case Key.Enter: s.Current?.OpenCommand.Execute(null); break;
            default: return;
        }
        if (s.Current != null) SimilarList.ScrollIntoView(s.Current.Group);
        e.Handled = true;
    }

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

    // ---- Personen: click, double click and drag faces onto a name --------------------------------

    private const string FacesFormat = "ImageCommander.FaceIds";
    private Point _pressPoint;
    private FaceViewModel? _pressedFace;
    private bool _clickDeferred; // selection change left for mouse up, so a drag keeps the marked faces

    private static T? Ancestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null && d is not T) d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }

    private void FacesList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pressedFace = null;
        if (Ancestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is not FaceViewModel face) return;
        var people = _vm.People;
        if (e.ClickCount == 2)
        {
            people.OpenFaceCommand.Execute(face);
            e.Handled = true;
            return;
        }
        _pressedFace = face;
        _pressPoint = e.GetPosition(FacesList);
        // In a group a click toggles a face, and a click on one of several marked faces would mark only it:
        // both wait for mouse up, so pressing on marked faces can start dragging all of them.
        _clickDeferred = Keyboard.Modifiers == ModifierKeys.None
            && (people.IsPickMode || (face.IsSelected && people.Faces.Count(f => f.IsSelected) > 1));
        if (_clickDeferred) { FacesList.Focus(); e.Handled = true; }
    }

    private void FacesList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (PaintRejected(e)) return;
        if (_pressedFace is not { } face || e.LeftButton != MouseButtonState.Pressed) return;
        var d = e.GetPosition(FacesList) - _pressPoint;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        // the marked faces if the pressed one is marked, else just the pressed one
        var ids = face.IsSelected ? _vm.People.Faces.Where(f => f.IsSelected).Select(f => f.Id).ToList() : [face.Id];
        _pressedFace = null;
        _clickDeferred = false;
        DragDrop.DoDragDrop(FacesList, new DataObject(FacesFormat, ids), DragDropEffects.Move);
    }

    private void FacesList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_pressedFace is not { } face) return;
        var people = _vm.People;
        if (_clickDeferred)
        {
            if (people.IsPickMode) face.IsSelected = !face.IsSelected;
            else foreach (var f in people.Faces) f.IsSelected = ReferenceEquals(f, face);
            CommandManager.InvalidateRequerySuggested();
        }
        people.PreviewFace = face;
        _pressedFace = null;
        _clickDeferred = false;
    }

    // Right button on a face toggles its red X (not this person, or someone else in a group); held down and moved,
    // every face it passes gets the same state as the first one, like painting.
    private bool? _paintRejected;

    private FaceViewModel? FaceAt(Point point) =>
        Ancestor<ListBoxItem>(FacesList.InputHitTest(point) as DependencyObject)?.DataContext as FaceViewModel;

    private void FacesList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FaceAt(e.GetPosition(FacesList)) is not { } face || !PeopleViewModel.CanReject(face)) return;
        _paintRejected = !face.IsRejected;
        _vm.People.SetRejected(face, _paintRejected.Value);
        e.Handled = true;
    }

    /// <returns>True while painting with the right button (the move is then not a drag of faces).</returns>
    private bool PaintRejected(MouseEventArgs e)
    {
        if (_paintRejected is not { } rejected) return false;
        if (e.RightButton != MouseButtonState.Pressed) { _paintRejected = null; return false; } // released outside the list
        if (FaceAt(e.GetPosition(FacesList)) is { } face) _vm.People.SetRejected(face, rejected);
        return true;
    }

    private void FacesList_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_paintRejected == null) return;
        _paintRejected = null;
        e.Handled = true; // no context menu after painting
    }

    private ListBoxItem? _dropTarget;

    private void SetDropTarget(ListBoxItem? item)
    {
        if (ReferenceEquals(item, _dropTarget)) return;
        _dropTarget?.ClearValue(BackgroundProperty);
        _dropTarget = item;
        if (item != null) item.Background = new SolidColorBrush(Color.FromRgb(0xCC, 0xE4, 0xFF));
    }

    private ListBoxItem? PersonItemAt(DragEventArgs e) =>
        e.Data.GetDataPresent(FacesFormat) && Ancestor<ListBoxItem>(e.OriginalSource as DependencyObject) is { DataContext: PeopleEntry { IsPerson: true } } item
            ? item : null;

    private void PersonsList_DragOver(object sender, DragEventArgs e)
    {
        var item = PersonItemAt(e);
        SetDropTarget(item);
        e.Effects = item != null ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void PersonsList_DragLeave(object sender, DragEventArgs e) => SetDropTarget(null);

    private async void PersonsList_Drop(object sender, DragEventArgs e)
    {
        var item = PersonItemAt(e);
        SetDropTarget(null);
        if (item?.DataContext is PeopleEntry person && e.Data.GetData(FacesFormat) is List<long> ids)
            await _vm.People.AssignFacesAsync(ids, person);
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
