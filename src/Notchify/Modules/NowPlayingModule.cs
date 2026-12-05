using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using Notchify.Controls;
using Notchify.Core;
using Notchify.Services;
using Notchify.Shell;
using Notchify.Views;

namespace Notchify.Modules;

/// <summary>
/// Now Playing: Spotify / Apple Music / any media app and browser video, with album art, scrubbing,
/// shuffle & repeat, per-app volume, playback speed for browser video, live spectrum and synced lyrics.
/// </summary>
public sealed class NowPlayingModule : NotchModule
{
    private readonly DispatcherTimer _lyricsTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    public override string Id => "music";
    public override string Title => "Now Playing";
    public override string ShortTitle => "Music";
    public override string Glyph => Glyphs.Music;
    public override string Description => "Media controls, album art, scrubbing, speed, app volume, live spectrum and synced lyrics.";

    public MediaService Media => Notch.Media;
    public LyricsService Lyrics => Notch.Lyrics;

    protected override void Start()
    {
        Notch.Media.PropertyChanged += OnMediaChanged;
        Notch.Media.TrackChanged += OnTrackChanged;
        Notch.Lyrics.PropertyChanged += OnLyricsChanged;
        _lyricsTimer.Tick += LyricsTick;
        NotchWindow.PeekFactory = () => new MiniPlayerView();
        OnTrackChanged();
    }

    protected override void Stop()
    {
        Notch.Media.PropertyChanged -= OnMediaChanged;
        Notch.Media.TrackChanged -= OnTrackChanged;
        Notch.Lyrics.PropertyChanged -= OnLyricsChanged;
        _lyricsTimer.Tick -= LyricsTick;
        _lyricsTimer.Stop();
        NotchWindow.PeekFactory = null;
        Notch.Hub.Remove("media");
    }

    private void LyricsTick(object? sender, EventArgs e) => Notch.Lyrics.Tick(Notch.Media.Position);

    private void OnTrackChanged()
    {
        var m = Notch.Media;
        if (SettingsStore.Current.Media.Lyrics && m.HasSession)
            Notch.Lyrics.Load(m.Artist, m.Title, m.Album, m.Duration);
        UpdateActivity();

        if (m.HasSession && m.IsPlaying && !Notch.Shell.IsExpanded && !string.IsNullOrEmpty(m.Title))
            Notch.Hub.Show(new Island
            {
                Key = "track",
                Image = m.Art,
                Glyph = Glyphs.Music,
                Title = m.Title,
                Message = m.Artist,
                Accent = m.ArtBrush,
                Priority = IslandPriority.Low,
                Duration = TimeSpan.FromSeconds(2.5),
                OpenTab = Id,
            });
    }

    private MediaPill? _pill;

    private void OnMediaChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MediaService.IsPlaying) or nameof(MediaService.HasSession) or nameof(MediaService.Art)
            or nameof(MediaService.Title) or nameof(MediaService.Artist))
            UpdateActivity();
    }

    private void OnLyricsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LyricsService.HasLyrics)) UpdateActivity();
        if (e.PropertyName == nameof(LyricsService.CurrentLine) && SettingsStore.Current.Media.LyricsInPill && Notch.Hub.Has("media"))
            Notch.Hub.Upsert("media", a => a.Text = Notch.Lyrics.CurrentLine);
    }

    private void UpdateActivity()
    {
        var m = Notch.Media;
        var s = SettingsStore.Current.Media;
        if (m.IsPlaying && m.HasLyricsTimerNeeded()) _lyricsTimer.Start(); else _lyricsTimer.Stop();

        if (!s.ShowInPill || !m.HasSession || !m.IsPlaying)
        {
            Notch.Hub.Remove("media");
            return;
        }
        Notch.Hub.Upsert("media", a =>
        {
            a.Image = m.Art;
            a.Glyph = Glyphs.Music;
            a.Accent = m.ArtBrush;
            a.Priority = 60;
            a.OpenTab = Id;
            a.Detail = $"{m.Title} — {m.Artist}";
            a.Text = s.LyricsInPill ? Notch.Lyrics.CurrentLine : "";
            a.CompactContent = _pill ??= new MediaPill();
            _pill.Update(m.Title, m.Artist, m.ArtBrush, showTitle: s.TitleInPill && !(s.LyricsInPill && !string.IsNullOrEmpty(a.Text)), live: s.SpectrumInPill);
        });
    }

    public override FrameworkElement CreateView() => new NowPlayingView();

    public override IEnumerable<PaletteCommand> Commands => new[]
    {
        new PaletteCommand("Play / Pause", Glyphs.Play, Notch.Media.PlayPause, Notch.Media.Title, "music media"),
        new PaletteCommand("Next track", Glyphs.Next, Notch.Media.Next, null, "music skip"),
        new PaletteCommand("Previous track", Glyphs.Previous, Notch.Media.Previous, null, "music back"),
        new PaletteCommand("Toggle shuffle", Glyphs.Shuffle, Notch.Media.ToggleShuffle, null, "music"),
        new PaletteCommand("Playback speed 1.5×", Glyphs.Speed, () => Notch.Media.SetRate(1.5), null, "video speed rate"),
        new PaletteCommand("Playback speed 1×", Glyphs.Speed, () => Notch.Media.SetRate(1.0), null, "video speed rate normal"),
        new PaletteCommand("Playback speed 2×", Glyphs.Speed, () => Notch.Media.SetRate(2.0), null, "video speed rate"),
    };
}

internal static class MediaExtensions
{
    /// <summary>Lyrics only need ticking while something will show them.</summary>
    public static bool HasLyricsTimerNeeded(this MediaService m) =>
        SettingsStore.Current.Media.Lyrics && Notch.Lyrics.HasLyrics;
}

/// <summary>
/// The closed-notch music view: song and artist beside the artwork, and live bars in the album's colour.
/// Text crossfades when the track changes.
/// </summary>
internal sealed class MediaPill : System.Windows.Controls.StackPanel
{
    private readonly System.Windows.Controls.TextBlock _title = new()
    {
        FontSize = 12, FontWeight = System.Windows.FontWeights.SemiBold, VerticalAlignment = System.Windows.VerticalAlignment.Center,
        Foreground = System.Windows.Media.Brushes.White, TextTrimming = System.Windows.TextTrimming.CharacterEllipsis,
    };
    private readonly System.Windows.Controls.TextBlock _artist = new()
    {
        FontSize = 11, VerticalAlignment = System.Windows.VerticalAlignment.Center, Margin = new System.Windows.Thickness(6, 0, 0, 0),
        Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)),
        TextTrimming = System.Windows.TextTrimming.CharacterEllipsis,
    };
    private readonly System.Windows.Controls.StackPanel _text = new() { Orientation = System.Windows.Controls.Orientation.Horizontal, MaxWidth = 210, Margin = new System.Windows.Thickness(0, 0, 10, 0) };
    private readonly SpectrumBars _bars = new() { Width = 22, Height = 14, BarCount = 4, VerticalAlignment = System.Windows.VerticalAlignment.Center };
    private string _shown = "";

    public MediaPill()
    {
        Orientation = System.Windows.Controls.Orientation.Horizontal;
        VerticalAlignment = System.Windows.VerticalAlignment.Center;
        _title.MaxWidth = 140;
        _artist.MaxWidth = 90;
        _text.Children.Add(_title);
        _text.Children.Add(_artist);
        Children.Add(_text);
        Children.Add(_bars);
    }

    public void Update(string title, string artist, System.Windows.Media.Brush accent, bool showTitle, bool live)
    {
        _bars.Fill = accent;
        _bars.UseLiveAudio = live;
        _text.Visibility = showTitle && !string.IsNullOrWhiteSpace(title) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        var key = title + "\u0001" + artist;
        if (key == _shown) return;
        _shown = key;
        _title.Text = title;
        _artist.Text = artist;
        _artist.Visibility = string.IsNullOrWhiteSpace(artist) ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
        if (SettingsStore.Current.Appearance.AnimationsEnabled)
            _text.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(350)));
    }
}
