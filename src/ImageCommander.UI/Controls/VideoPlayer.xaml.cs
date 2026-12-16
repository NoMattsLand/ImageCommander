using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace ImageCommander.UI.Controls;

/// <summary>Plays a video file with the embedded VLC. Set <see cref="Source"/> to a file path to start
/// playing, or to null to stop.</summary>
public partial class VideoPlayer : UserControl
{
    private const string PlayGlyph = "", PauseGlyph = "", VolumeGlyph = "", MuteGlyph = "";

    /// <summary>One VLC engine for the whole app; starting it takes a moment, so it is created on first use.</summary>
    private static LibVLC? _libVlc;

    private readonly DispatcherTimer _timer;
    private MediaPlayer? _player;
    private string? _pendingSource;
    private bool _seeking;
    private bool _updatingSlider;
    private long _length; // VLC reports no length any more once a video has ended

    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(string), typeof(VideoPlayer),
        new PropertyMetadata(null, (d, _) => ((VideoPlayer)d).OnSourceChanged()));

    public string? Source
    {
        get => (string?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public VideoPlayer()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => UpdatePosition();

        // VLC needs the video window to exist before playing, otherwise it opens a window of its own.
        View.Loaded += (_, _) =>
        {
            if (_pendingSource != null && _pendingSource == Source) Play(_pendingSource);
            _pendingSource = null;
        };

        // Leaving the tab or showing a picture instead: do not keep playing in the background.
        IsVisibleChanged += (_, _) => { if (!IsVisible) _player?.SetPause(true); };
        Dispatcher.ShutdownStarted += (_, _) => DisposePlayer();
    }

    private void OnSourceChanged()
    {
        ErrorText.Visibility = Visibility.Collapsed;
        var source = Source;
        if (string.IsNullOrEmpty(source))
        {
            _pendingSource = null;
            _timer.Stop();
            _player?.Stop();
            ResetDisplay();
            return;
        }

        if (!View.IsLoaded) { _pendingSource = source; return; }
        Play(source);
    }

    private void Play(string path)
    {
        try
        {
            EnsurePlayer();
            _length = 0;
            using var media = new Media(_libVlc!, new Uri(path));
            _player!.Play(media);
            _timer.Start();
        }
        catch (Exception ex)
        {
            ShowError($"Video kann nicht abgespielt werden: {ex.Message}");
        }
    }

    private void EnsurePlayer()
    {
        if (_player != null) return;
        Core.Initialize();
        _libVlc ??= new LibVLC("--no-video-title-show", "--quiet");
        _player = new MediaPlayer(_libVlc);
        View.MediaPlayer = _player;

        // VLC raises events on its own threads; never call back into VLC from there.
        _player.Playing += (_, _) => Dispatcher.BeginInvoke(() => PlayButton.Content = PauseGlyph);
        _player.Paused += (_, _) => Dispatcher.BeginInvoke(() => PlayButton.Content = PlayGlyph);
        _player.Stopped += (_, _) => Dispatcher.BeginInvoke(() => PlayButton.Content = PlayGlyph);
        _player.EndReached += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            _timer.Stop();
            if (_length <= 0 && _player?.Media is { Duration: > 0 } media) _length = media.Duration; // very short clips
            PlayButton.Content = PlayGlyph;
            SetSlider(1);
            TimeText.Text = $"{Format(_length)} / {Format(_length)}";
        });
        _player.EncounteredError += (_, _) => Dispatcher.BeginInvoke(() => ShowError("Video kann nicht abgespielt werden."));
    }

    private void OnPlayClick(object sender, RoutedEventArgs e)
    {
        if (_player == null) { if (Source != null) Play(Source); return; }
        switch (_player.State)
        {
            case VLCState.Playing:
                _player.SetPause(true);
                break;
            case VLCState.Ended:
            case VLCState.Stopped:
            case VLCState.Error:
                _player.Stop();
                _player.Play();
                _timer.Start();
                break;
            default:
                _player.Play();
                _timer.Start();
                break;
        }
    }

    private void OnMuteClick(object sender, RoutedEventArgs e)
    {
        if (_player == null) return;
        _player.Mute = !_player.Mute;
        MuteButton.Content = _player.Mute ? MuteGlyph : VolumeGlyph;
    }

    private void OnSeekMouseDown(object sender, MouseButtonEventArgs e) => _seeking = true;

    private void OnSeekMouseUp(object sender, MouseButtonEventArgs e)
    {
        _seeking = false;
        SeekTo(SeekSlider.Value);
    }

    private void OnSeekValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // Keyboard changes seek right away; mouse drags seek when released.
        if (!_updatingSlider && !_seeking) SeekTo(e.NewValue);
    }

    private void SeekTo(double position)
    {
        if (_player == null || !_player.IsSeekable) return;
        if (_player.State == VLCState.Ended) { _player.Stop(); _player.Play(); }
        _player.Position = (float)Math.Clamp(position, 0, 0.999);
    }

    private void UpdatePosition()
    {
        if (_player == null) return;
        if (_player.State == VLCState.Ended) return;
        if (_player.Length > 0) _length = _player.Length;
        if (!_seeking && _player.Position >= 0) SetSlider(_player.Position);
        TimeText.Text = $"{Format(_player.Time)} / {Format(_length)}";
    }

    private void SetSlider(double value)
    {
        _updatingSlider = true;
        SeekSlider.Value = value;
        _updatingSlider = false;
    }

    private void ResetDisplay()
    {
        _length = 0;
        SetSlider(0);
        TimeText.Text = "0:00 / 0:00";
        PlayButton.Content = PlayGlyph;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private static string Format(long ms)
    {
        if (ms <= 0) return "0:00";
        var t = TimeSpan.FromMilliseconds(ms);
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
    }

    private void DisposePlayer()
    {
        _timer.Stop();
        try { _player?.Stop(); } catch { }
        _player?.Dispose();
        _player = null;
    }
}
