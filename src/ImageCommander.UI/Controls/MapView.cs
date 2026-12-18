using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageCommander.Logic.Infrastructure;
using ImageCommander.Logic.Recognition;
using ImageCommander.Logic.Recognition.Events;
using ImageCommander.UI.ViewModels;

namespace ImageCommander.UI.Controls;

/// <summary>A slippy map: OpenStreetMap tiles (Web Mercator, 256 px) with the pictures drawn as clusters. Drag to
/// pan, wheel to zoom, click a cluster to show its pictures, double-click to zoom in.</summary>
public sealed class MapView : FrameworkElement
{
    private const int TileSize = 256;
    private const int MinZoom = 2, MaxZoom = 18;
    private const double CellSize = 70; // clusters: pictures within one cell of this many pixels

    public static readonly DependencyProperty ModelProperty = DependencyProperty.Register(
        nameof(Model), typeof(MapViewModel), typeof(MapView), new PropertyMetadata(null, (d, e) => ((MapView)d).ModelChanged(e)));

    public MapViewModel? Model
    {
        get => (MapViewModel?)GetValue(ModelProperty);
        set => SetValue(ModelProperty, value);
    }

    private int _zoom = 5;
    private Point _center = new(0.5, 0.35); // in world units 0..1
    private Point? _dragStart;
    private Point _dragCenter;
    private bool _dragged;
    private List<Cluster> _clusters = [];
    private static readonly TileCache Tiles = new();

    private sealed record Cluster(Point Screen, double Radius, int Count, GeoArea Area);

    /// <summary>A cluster in world pixels of one zoom level. Clusters are built once per zoom level on a grid fixed to
    /// the map (not the screen), so moving the map does not change them.</summary>
    private sealed record WorldCluster(Point Pixel, int Count, GeoArea Area);
    private readonly Dictionary<int, List<WorldCluster>> _clusterCache = new();

    public MapView()
    {
        ClipToBounds = true;
        Focusable = true;
        Tiles.TileLoaded += () => Dispatcher.BeginInvoke(InvalidateVisual);
        IsVisibleChanged += (_, _) => { if (IsVisible) Model?.EnsureLoaded(); };
    }

    private void ModelChanged(DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is MapViewModel old)
        {
            old.PositionsChanged -= OnPositionsChanged;
            old.FitAllRequested -= FitAll;
            old.RouteChanged -= OnRouteChanged;
            old.ProgressChanged -= OnProgressChanged;
        }
        if (e.NewValue is MapViewModel m)
        {
            m.PositionsChanged += OnPositionsChanged;
            m.FitAllRequested += FitAll;
            m.RouteChanged += OnRouteChanged;
            m.ProgressChanged += OnProgressChanged;
            if (IsVisible) m.EnsureLoaded();
        }
    }

    private void OnPositionsChanged()
    {
        _clusterCache.Clear();
        InvalidateVisual();
    }

    // ---- projection ---------------------------------------------------------------------------

    private double WorldSize => TileSize * Math.Pow(2, _zoom);

    private static Point ToWorld(double lat, double lon)
    {
        lat = Math.Clamp(lat, -85.05, 85.05);
        double x = (lon + 180) / 360;
        double r = double.DegreesToRadians(lat);
        double y = (1 - Math.Log(Math.Tan(r) + 1 / Math.Cos(r)) / Math.PI) / 2;
        return new Point(x, y);
    }

    private static (double Lat, double Lon) FromWorld(Point w)
    {
        double lon = w.X * 360 - 180;
        double n = Math.PI - 2 * Math.PI * w.Y;
        double lat = double.RadiansToDegrees(Math.Atan(Math.Sinh(n)));
        return (lat, lon);
    }

    private Point ToScreen(Point world) =>
        new((world.X - _center.X) * WorldSize + ActualWidth / 2, (world.Y - _center.Y) * WorldSize + ActualHeight / 2);

    private Point ToWorldFromScreen(Point screen) =>
        new(_center.X + (screen.X - ActualWidth / 2) / WorldSize, _center.Y + (screen.Y - ActualHeight / 2) / WorldSize);

    private GeoArea AreaOf(Point topLeftScreen, Point bottomRightScreen)
    {
        var (north, west) = FromWorld(ToWorldFromScreen(topLeftScreen));
        var (south, east) = FromWorld(ToWorldFromScreen(bottomRightScreen));
        return new GeoArea(Math.Max(-90, south), Math.Max(-180, west), Math.Min(90, north), Math.Min(180, east));
    }

    // ---- drawing ------------------------------------------------------------------------------

    private static readonly Brush ClusterFill = Freeze(new SolidColorBrush(Color.FromArgb(220, 142, 36, 170)));
    private static readonly Pen ClusterPen = Freeze(new Pen(Brushes.White, 2));
    private static readonly Brush Placeholder = Freeze(new SolidColorBrush(Color.FromRgb(0xE8, 0xEE, 0xF2)));
    private static readonly Typeface Font = new("Segoe UI Semibold");

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Placeholder, null, new Rect(0, 0, w, h));
        if (w < 1 || h < 1) return;

        // tiles
        int n = 1 << _zoom;
        var topLeft = ToWorldFromScreen(new Point(0, 0));
        var bottomRight = ToWorldFromScreen(new Point(w, h));
        int x0 = (int)Math.Floor(topLeft.X * n), x1 = (int)Math.Floor(bottomRight.X * n);
        int y0 = Math.Max(0, (int)Math.Floor(topLeft.Y * n)), y1 = Math.Min(n - 1, (int)Math.Floor(bottomRight.Y * n));
        for (int ty = y0; ty <= y1; ty++)
        {
            for (int tx = x0; tx <= x1; tx++)
            {
                int wrapped = ((tx % n) + n) % n;
                var screen = ToScreen(new Point((double)tx / n, (double)ty / n));
                var rect = new Rect(Math.Floor(screen.X), Math.Floor(screen.Y), TileSize + 1, TileSize + 1);
                if (Tiles.Get(_zoom, wrapped, ty) is { } bitmap) dc.DrawImage(bitmap, rect);
            }
        }

        // clusters (faint behind the route of the timeline)
        _clusters = BuildClusters(w, h);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        bool timeline = Model is { ShowTimeline: true, Stops.Count: > 0 };
        if (timeline) dc.PushOpacity(0.35);
        foreach (var c in _clusters)
        {
            dc.DrawEllipse(ClusterFill, ClusterPen, c.Screen, c.Radius, c.Radius);
            var text = new FormattedText(c.Count.ToString("N0", CultureInfo.CurrentCulture), CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, Font, c.Radius > 16 ? 12 : 10.5, Brushes.White, dpi);
            dc.DrawText(text, new Point(c.Screen.X - text.Width / 2, c.Screen.Y - text.Height / 2));
        }
        if (timeline)
        {
            dc.Pop();
            DrawRoute(dc, Model!, dpi);
        }

        if (Model != null) Model.VisibleArea = AreaOf(new Point(0, 0), new Point(w, h));
    }

    private List<Cluster> BuildClusters(double w, double h)
    {
        var positions = Model?.Positions;
        if (positions == null || positions.Count == 0) return [];
        if (!_clusterCache.TryGetValue(_zoom, out var world))
            _clusterCache[_zoom] = world = ClustersFor(positions, WorldSize);
        var origin = ToScreen(new Point(0, 0));
        var list = new List<Cluster>();
        foreach (var c in world)
        {
            var screen = new Point(origin.X + c.Pixel.X, origin.Y + c.Pixel.Y);
            if (screen.X < -CellSize || screen.Y < -CellSize || screen.X > w + CellSize || screen.Y > h + CellSize) continue;
            list.Add(new Cluster(screen, 9 + 4 * Math.Log10(c.Count) * 2.2, c.Count, c.Area));
        }
        return list.OrderBy(c => c.Count).ToList();
    }

    /// <summary>Pictures in one grid cell (in world pixels) form a cluster; then neighbouring clusters whose centres
    /// are closer than a cell merge into the bigger one, so the circles do not overlap.</summary>
    private static List<WorldCluster> ClustersFor(IReadOnlyList<(double Lat, double Lon)> positions, double worldSize)
    {
        var cells = new Dictionary<(int, int), Acc>();
        foreach (var (lat, lon) in positions)
        {
            var wp = ToWorld(lat, lon);
            double x = wp.X * worldSize, y = wp.Y * worldSize;
            var key = ((int)Math.Floor(x / CellSize), (int)Math.Floor(y / CellSize));
            if (!cells.TryGetValue(key, out var a)) cells[key] = a = new Acc(lat, lon);
            a.Add(x, y, lat, lon);
        }
        foreach (var (key, a) in cells.OrderByDescending(kv => kv.Value.Count))
        {
            if (a.MergedInto != null) continue;
            for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                {
                    if ((dx, dy) == (0, 0) || !cells.TryGetValue((key.Item1 + dx, key.Item2 + dy), out var b) || b.MergedInto != null || b.Count > a.Count) continue;
                    if (b.Count == a.Count && b.GetHashCode() < a.GetHashCode()) continue;
                    var (ax, ay) = a.Centre;
                    var (bx, by) = b.Centre;
                    if (Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by)) >= CellSize) continue;
                    a.Absorb(b);
                }
        }
        const double pad = 0.0005; // so pictures at the edge of a cluster are inside its area
        return cells.Values.Where(a => a.MergedInto == null)
            .Select(a => new WorldCluster(new Point(a.Centre.X, a.Centre.Y), a.Count, new GeoArea(a.S - pad, a.W - pad, a.N + pad, a.E + pad)))
            .ToList();
    }

    private sealed class Acc(double lat, double lon)
    {
        public double X, Y, S = lat, N = lat, W = lon, E = lon;
        public int Count;
        public Acc? MergedInto;
        public (double X, double Y) Centre => (X / Count, Y / Count);

        public void Add(double x, double y, double lat, double lon)
        {
            X += x; Y += y; Count++;
            S = Math.Min(S, lat); N = Math.Max(N, lat); W = Math.Min(W, lon); E = Math.Max(E, lon);
        }

        public void Absorb(Acc o)
        {
            X += o.X; Y += o.Y; Count += o.Count;
            S = Math.Min(S, o.S); N = Math.Max(N, o.N); W = Math.Min(W, o.W); E = Math.Max(E, o.E);
            o.MergedInto = this;
        }
    }

    // ---- timeline: route, arrows and the car ----------------------------------------------------

    private static readonly Pen RouteDone = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xE6, 0x51, 0x00)), 3.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
    private static readonly Pen RouteAhead = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(200, 0x45, 0x5A, 0x64)), 2) { DashStyle = new DashStyle([3, 2], 0) });
    private static readonly Brush DoneFill = Freeze(new SolidColorBrush(Color.FromRgb(0xE6, 0x51, 0x00)));
    private static readonly Brush AheadFill = Freeze(new SolidColorBrush(Color.FromArgb(220, 0x45, 0x5A, 0x64)));
    private static readonly Pen StopPen = Freeze(new Pen(Brushes.White, 1.5));
    private static readonly Pen CarPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xE6, 0x51, 0x00)), 2));
    private static readonly Typeface Glyphs = new(new FontFamily("Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface LabelFont = new("Segoe UI Semibold");

    private Point StopWorld(RouteStop s) => ToWorld(s.Lat, s.Lon);

    /// <summary>The car's place in world units: at a stop, or part of the way along a leg.</summary>
    private Point CarWorld(MapViewModel m)
    {
        var a = StopWorld(m.Stops[m.From]);
        if (m.To == m.From) return a;
        var b = StopWorld(m.Stops[m.To]);
        return new Point(a.X + (b.X - a.X) * m.Fraction, a.Y + (b.Y - a.Y) * m.Fraction);
    }

    private void DrawRoute(DrawingContext dc, MapViewModel m, double dpi)
    {
        var stops = m.Stops;
        var screen = stops.Select(s => ToScreen(StopWorld(s))).ToList();
        int done = m.From; // legs before this one are driven

        // legs, with an arrow in the middle of each
        for (int i = 0; i + 1 < stops.Count; i++)
        {
            var a = screen[i];
            var b = screen[i + 1];
            if ((b - a).Length < 1) continue;
            bool driven = i < done;
            dc.DrawLine(driven ? RouteDone : RouteAhead, a, b);
            if (i == done && m.To != m.From)
            {
                var car = ToScreen(CarWorld(m));
                dc.DrawLine(RouteDone, a, car);
            }
            if ((b - a).Length > 34) DrawArrow(dc, a, b, driven || i == done && m.Fraction > 0.5 ? DoneFill : AheadFill);
        }

        // places: home as a house, others as dots (bigger with more pictures), the current one with its name
        for (int i = 0; i < stops.Count; i++)
        {
            var s = stops[i];
            var p = screen[i];
            bool visited = i <= m.From;
            if (s.IsHome)
            {
                dc.DrawEllipse(Brushes.White, CarPen, p, 11, 11);
                DrawGlyph(dc, "\uE80F", p, 12, DoneFill, dpi, flip: false);
            }
            else
            {
                double r = 4 + Math.Min(5, Math.Log10(Math.Max(1, s.Pictures)) * 2.5);
                dc.DrawEllipse(visited ? DoneFill : AheadFill, StopPen, p, r, r);
            }
        }
        if (m.CurrentStop is { } current)
        {
            var p = screen[m.From];
            var label = new FormattedText(current.IsHome ? "Zu Hause" : current.Place ?? "", CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, LabelFont, 12.5, Brushes.Black, dpi);
            var box = new Rect(p.X + 14, p.Y - 30, label.Width + 10, label.Height + 4);
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(235, 255, 255, 255)), new Pen(Brushes.Gray, 0.5), box, 3, 3);
            dc.DrawText(label, new Point(box.X + 5, box.Y + 2));
        }

        // the car (a plane on long legs), facing where it goes
        var at = ToScreen(CarWorld(m));
        bool flying = m.To != m.From && m.IsFlight(m.From);
        bool left = m.To != m.From ? screen[m.To].X < screen[m.From].X : _carFacesLeft;
        _carFacesLeft = left;
        dc.DrawEllipse(Brushes.White, CarPen, at, 16, 16);
        DrawGlyph(dc, flying ? "\uE709" : "\uE804", at, 18, Brushes.Black, dpi, flip: left);
    }

    private bool _carFacesLeft;

    private static void DrawArrow(DrawingContext dc, Point a, Point b, Brush fill)
    {
        var dir = b - a;
        dir.Normalize();
        var mid = a + (b - a) / 2;
        var normal = new Vector(-dir.Y, dir.X);
        var tip = mid + dir * 7;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(tip, isFilled: true, isClosed: true);
            g.LineTo(mid - dir * 6 + normal * 6, true, false);
            g.LineTo(mid - dir * 6 - normal * 6, true, false);
        }
        geometry.Freeze();
        dc.DrawGeometry(fill, StopPen, geometry);
    }

    private static void DrawGlyph(DrawingContext dc, string glyph, Point centre, double size, Brush brush, double dpi, bool flip)
    {
        var text = new FormattedText(glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Glyphs, size, brush, dpi);
        if (flip) dc.PushTransform(new ScaleTransform(-1, 1, centre.X, centre.Y));
        dc.DrawText(text, new Point(centre.X - text.Width / 2, centre.Y - text.Height / 2));
        if (flip) dc.Pop();
    }

    private void OnRouteChanged()
    {
        if (Model is { ShowTimeline: true, Stops.Count: > 0 } m) FitWorld(m.Stops.Select(StopWorld).ToList(), maxZoom: 13);
        InvalidateVisual();
    }

    /// <summary>The car keeps in view: when it gets near the edge, the map moves to it.</summary>
    private void OnProgressChanged()
    {
        if (Model is { ShowTimeline: true, Stops.Count: > 0 } m && ActualWidth > 1)
        {
            var car = ToScreen(CarWorld(m));
            double margin = Math.Min(80, Math.Min(ActualWidth, ActualHeight) / 6);
            if (car.X < margin || car.Y < margin || car.X > ActualWidth - margin || car.Y > ActualHeight - margin)
                _center = CarWorld(m);
        }
        InvalidateVisual();
    }

    /// <summary>Centre and zoom so all these world points are visible.</summary>
    private void FitWorld(IReadOnlyList<Point> points, int maxZoom)
    {
        if (points.Count == 0 || ActualWidth < 1) return;
        double minX = points.Min(p => p.X), maxX = points.Max(p => p.X), minY = points.Min(p => p.Y), maxY = points.Max(p => p.Y);
        _center = new Point((minX + maxX) / 2, (minY + maxY) / 2);
        double spanX = Math.Max(1e-6, maxX - minX), spanY = Math.Max(1e-6, maxY - minY);
        double zoom = Math.Log2(Math.Min(ActualWidth / (spanX * TileSize), (ActualHeight - 140) / (spanY * TileSize)) * 0.85);
        _zoom = Math.Clamp((int)Math.Floor(zoom), MinZoom, maxZoom);
    }

    // ---- interaction --------------------------------------------------------------------------

    private void FitAll()
    {
        var positions = Model?.Positions;
        if (positions == null || positions.Count == 0 || ActualWidth < 1) { InvalidateVisual(); return; }
        // the 2 % furthest out on each side are ignored, so one picture from far away does not zoom out to the world
        var lats = positions.Select(p => p.Lat).OrderBy(x => x).ToList();
        var lons = positions.Select(p => p.Lon).OrderBy(x => x).ToList();
        int cut = positions.Count / 50;
        var a = ToWorld(lats[^(cut + 1)], lons[cut]);
        var b = ToWorld(lats[cut], lons[^(cut + 1)]);
        _center = new Point((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        double spanX = Math.Max(1e-6, Math.Abs(b.X - a.X)), spanY = Math.Max(1e-6, Math.Abs(b.Y - a.Y));
        double zoom = Math.Log2(Math.Min(ActualWidth / (spanX * TileSize), ActualHeight / (spanY * TileSize)) * 0.9);
        _zoom = Math.Clamp((int)Math.Floor(zoom), MinZoom, 15);
        InvalidateVisual();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (sizeInfo.PreviousSize.Width < 1 && Model?.Positions.Count > 0) FitAll();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        var at = e.GetPosition(this);
        ZoomAt(at, e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    private void ZoomAt(Point screen, int step)
    {
        int zoom = Math.Clamp(_zoom + step, MinZoom, MaxZoom);
        if (zoom == _zoom) return;
        var world = ToWorldFromScreen(screen);
        _zoom = zoom;
        // keep the point under the mouse in place
        _center = new Point(world.X - (screen.X - ActualWidth / 2) / WorldSize, world.Y - (screen.Y - ActualHeight / 2) / WorldSize);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        if (e.ClickCount == 2)
        {
            ZoomAt(e.GetPosition(this), 1);
            _dragStart = null;
            e.Handled = true;
            return;
        }
        _dragStart = e.GetPosition(this);
        _dragCenter = _center;
        _dragged = false;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_dragStart is { } start && e.LeftButton == MouseButtonState.Pressed)
        {
            var d = p - start;
            if (!_dragged && d.Length < 4) return;
            _dragged = true;
            _center = new Point(_dragCenter.X - d.X / WorldSize, Math.Clamp(_dragCenter.Y - d.Y / WorldSize, 0, 1));
            InvalidateVisual();
            return;
        }
        var hit = HitCluster(p);
        Cursor = hit != null ? Cursors.Hand : Cursors.SizeAll;
        ToolTip = hit != null ? $"{hit.Count:N0} Bild{(hit.Count == 1 ? "" : "er")} – Klick zeigt sie in Bilder ansehen" : null;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_dragStart == null) return;
        ReleaseMouseCapture();
        _dragStart = null;
        if (_dragged) return;
        if (HitCluster(e.GetPosition(this)) is { } c && Model != null)
            Model.ShowArea(c.Area, "Kartenkreis");
    }

    private Cluster? HitCluster(Point p) =>
        _clusters.LastOrDefault(c => (c.Screen - p).Length <= c.Radius + 2);

    // ---- tiles --------------------------------------------------------------------------------

    /// <summary>OpenStreetMap tiles, cached on disk (30 days) and in memory; at most two downloads at a time, as the
    /// OSM tile usage policy asks, with an identifying user agent.</summary>
    private sealed class TileCache
    {
        private readonly string _directory = Path.Combine(AppPaths.DataDirectory, "tiles");
        private readonly ConcurrentDictionary<(int, int, int), ImageSource?> _memory = new();
        private readonly ConcurrentDictionary<(int, int, int), bool> _pending = new();
        private readonly Queue<(int, int, int)> _order = new();
        private readonly SemaphoreSlim _downloads = new(2, 2);
        private static readonly HttpClient Http = CreateClient();

        public event Action? TileLoaded;

        private static HttpClient CreateClient()
        {
            var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("ImageCommander/1.0 (private photo archive viewer for Windows)");
            return http;
        }

        public ImageSource? Get(int z, int x, int y)
        {
            var key = (z, x, y);
            if (_memory.TryGetValue(key, out var image)) return image;
            if (_pending.TryAdd(key, true)) _ = LoadAsync(key);
            return null;
        }

        private async Task LoadAsync((int Z, int X, int Y) key)
        {
            try
            {
                var file = Path.Combine(_directory, key.Z.ToString(CultureInfo.InvariantCulture), key.X.ToString(CultureInfo.InvariantCulture),
                    key.Y.ToString(CultureInfo.InvariantCulture) + ".png");
                var info = new FileInfo(file);
                if (!info.Exists || info.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-30))
                {
                    await _downloads.WaitAsync();
                    try
                    {
                        var bytes = await Http.GetByteArrayAsync($"https://tile.openstreetmap.org/{key.Z}/{key.X}/{key.Y}.png");
                        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                        await File.WriteAllBytesAsync(file, bytes);
                    }
                    finally
                    {
                        _downloads.Release();
                    }
                }
                var bitmap = await Task.Run(() =>
                {
                    var b = new BitmapImage();
                    b.BeginInit();
                    b.CacheOption = BitmapCacheOption.OnLoad;
                    b.UriSource = new Uri(file);
                    b.EndInit();
                    b.Freeze();
                    return b;
                });
                Remember(key, bitmap);
                TileLoaded?.Invoke();
            }
            catch (Exception)
            {
                // offline or refused: the tile stays empty; tried again after a while
                _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => _pending.TryRemove(key, out bool _));
                return;
            }
            _pending.TryRemove(key, out _);
        }

        private void Remember((int, int, int) key, ImageSource image)
        {
            lock (_order)
            {
                _memory[key] = image;
                _order.Enqueue(key);
                while (_order.Count > 400 && _order.TryDequeue(out var old)) _memory.TryRemove(old, out _);
            }
        }
    }
}
