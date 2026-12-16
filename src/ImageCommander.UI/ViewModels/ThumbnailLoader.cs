using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ImageCommander.UI.ViewModels;

/// <summary>
/// Decodes small, upright copies of pictures in the background and keeps the recent ones in memory.
/// Built for scrolling through thousands of pictures: requests are served newest first (what is on screen now),
/// requests that pile up while scrolling fast are dropped, and the cache is limited in bytes.
/// </summary>
public sealed class ThumbnailLoader
{
    private const int Workers = 3;
    private const int MaxPending = 200;          // older requests than this are off screen by now
    private const long MaxCacheBytes = 200L << 20; // decoded pixels kept in memory

    private readonly Dispatcher _dispatcher;
    private readonly object _gate = new();
    private readonly LinkedList<Request> _pending = new();          // last = newest
    private readonly Dictionary<(string, int), Request> _pendingByKey = new();
    private readonly Dictionary<(string, int), LinkedListNode<CacheEntry>> _cache = new();
    private readonly LinkedList<CacheEntry> _lru = new();          // first = most recently used
    private readonly HashSet<(string, int)> _failed = new();
    private readonly SemaphoreSlim _signal = new(0);
    private long _cacheBytes;

    private sealed record Request((string Path, int Size) Key, List<Action> Done);
    private sealed record CacheEntry((string Path, int Size) Key, ImageSource Image, long Bytes);

    public ThumbnailLoader(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        for (int i = 0; i < Workers; i++)
            new Thread(Work) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Thumbnails" }.Start();
    }

    /// <summary>Decode sizes come in a few steps, so resizing the tiles reuses what is cached.</summary>
    public static int Bucket(double pixels) => pixels <= 96 ? 96 : pixels <= 192 ? 192 : pixels <= 320 ? 320 : 480;

    /// <summary>Returns the cached picture, or null and loads it; <paramref name="loaded"/> runs on the UI thread
    /// once it is there (ask again then).</summary>
    public ImageSource? Get(string path, int size, Action loaded)
    {
        var key = (path, size);
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Image;
            }
            if (_failed.Contains(key)) return null;

            if (_pendingByKey.TryGetValue(key, out var waiting))
            {
                waiting.Done.Add(loaded);
                // asked again: it is on screen again, so it moves to the front
                var n = _pending.Find(waiting);
                if (n != null) { _pending.Remove(n); _pending.AddLast(n); }
                return null;
            }

            var request = new Request(key, [loaded]);
            _pendingByKey[key] = request;
            _pending.AddLast(request);
            while (_pending.Count > MaxPending)
            {
                _pendingByKey.Remove(_pending.First!.Value.Key);
                _pending.RemoveFirst();
            }
        }
        _signal.Release();
        return null;
    }

    private void Work()
    {
        while (true)
        {
            _signal.Wait();
            Request? request;
            lock (_gate)
            {
                if (_pending.Count == 0) continue;
                request = _pending.Last!.Value;
                _pending.RemoveLast();
            }

            ImageSource? image = null;
            try { image = LoadUpright(request.Key.Path, request.Key.Size); }
            catch { /* unreadable: remembered below, not tried again */ }

            lock (_gate)
            {
                _pendingByKey.Remove(request.Key);
                if (image is BitmapSource bmp)
                {
                    long bytes = (long)bmp.PixelWidth * bmp.PixelHeight * 4;
                    _cache[request.Key] = _lru.AddFirst(new CacheEntry(request.Key, image, bytes));
                    _cacheBytes += bytes;
                    while (_cacheBytes > MaxCacheBytes && _lru.Last is { } old)
                    {
                        _lru.RemoveLast();
                        _cache.Remove(old.Value.Key);
                        _cacheBytes -= old.Value.Bytes;
                    }
                }
                else _failed.Add(request.Key);
            }
            _dispatcher.BeginInvoke(DispatcherPriority.Background, () => { foreach (var done in request.Done) done(); });
        }
    }

    /// <summary>Decodes a copy about <paramref name="size"/> pixels wide and turns it upright according to the
    /// EXIF orientation. Small sizes use the thumbnail the camera stored in the file, if it is big enough.</summary>
    public static BitmapSource LoadUpright(string path, int size)
    {
        int orientation = 1;
        BitmapSource? embedded = null;
        try
        {
            using var s = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(s, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            var frame = decoder.Frames[0];
            if (frame.Metadata is BitmapMetadata meta && meta.ContainsQuery("System.Photo.Orientation"))
                orientation = Convert.ToInt32(meta.GetQuery("System.Photo.Orientation"));
            if (size <= 192 && frame.Thumbnail is { } t && Math.Max(t.PixelWidth, t.PixelHeight) >= size)
            {
                embedded = new WriteableBitmap(t); // copy: the stream closes here
                embedded.Freeze();
            }
        }
        catch (Exception ex) when (ex is not IOException) { /* no readable metadata: decode as stored */ }

        BitmapSource bmp = embedded ?? Decode(path, size);
        double angle = orientation switch { 3 => 180, 6 => 90, 8 => 270, _ => 0 };
        if (angle == 0) return bmp;
        var rotated = new TransformedBitmap(bmp, new RotateTransform(angle));
        rotated.Freeze();
        return rotated;
    }

    private static BitmapImage Decode(string path, int size)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.UriSource = new Uri(path);
        bmp.DecodePixelWidth = size; // the JPEG decoder scales while decoding: fast and small
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }
}
