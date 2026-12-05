using System.IO;
using System.Windows.Threading;
using Notchify.Core;

namespace Notchify.Services;

/// <summary>
/// Shows browser downloads in progress as a live activity on the notch: file name, size so far and speed.
/// Browsers write to a temporary ".crdownload" / ".part" file while downloading; that file growing is the signal,
/// so this works for Chrome, Edge, Brave and Firefox without any browser extension. Polls only while one exists.
/// </summary>
public sealed class DownloadProgressService
{
    private const string ActivityId = "download-progress";
    private static readonly string[] Patterns = { "*.crdownload", "*.part", "*.partial", "*.download", "*.opdownload" };

    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(1) };
    // Safety net: file events can be missed (busy disk, watcher buffer), so look every few seconds while idle too.
    private readonly DispatcherTimer _scan = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly Dictionary<string, DateTime> _grewAt = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watcher;
    private readonly Dictionary<string, (long Bytes, DateTime At)> _last = new(StringComparer.OrdinalIgnoreCase);
    private int _idleTicks;

    public DownloadProgressService()
    {
        _poll.Tick += (_, _) => Tick();
        _scan.Tick += (_, _) => { if (!_poll.IsEnabled && AnyPartial()) Wake(); };
    }

    private static bool IsPartial(string path) =>
        Patterns.Any(p => path.EndsWith(p[1..], StringComparison.OrdinalIgnoreCase));

    private static bool AnyPartial()
    {
        try { return Directory.EnumerateFiles(Paths.Downloads).Any(IsPartial); }
        catch { return false; }
    }

    public void Start()
    {
        if (_watcher != null) { Wake(); return; }
        try
        {
            var dir = Paths.Downloads;
            if (!Directory.Exists(dir)) return;
            _watcher = new FileSystemWatcher(dir) { IncludeSubdirectories = false, InternalBufferSize = 64 * 1024 };
            _watcher.Created += (_, e) => { if (IsPartial(e.FullPath)) Ui.Post(Wake); };
            _watcher.Changed += (_, e) => { if (IsPartial(e.FullPath)) Ui.Post(Wake); };
            // Chrome / Brave / Edge start as "Unconfirmed 123.crdownload" and rename it once the name is known.
            _watcher.Renamed += (_, e) => { if (IsPartial(e.FullPath)) Ui.Post(Wake); };
            _watcher.EnableRaisingEvents = true;
            _scan.Start();
            Wake();
        }
        catch (Exception ex) { Log.Info("download progress: " + ex.Message); }
    }

    private void Wake()
    {
        _idleTicks = 0;
        if (!_poll.IsEnabled) { _poll.Start(); Tick(); }
    }

    private void Tick()
    {
        if (!SettingsStore.Current.Huds.DownloadProgress) { Stop(); return; }
        var now = DateTime.Now;
        List<FileInfo> partial;
        try
        {
            var dir = new DirectoryInfo(Paths.Downloads);
            partial = new List<FileInfo>();
            foreach (var f in Patterns.SelectMany(p => dir.EnumerateFiles(p)))
            {
                f.Refresh();
                if (!_last.TryGetValue(f.FullName, out var seen) || seen.Bytes != f.Length) _grewAt[f.FullName] = now;
                // Leftovers from cancelled downloads don't count: only files that grew in the last few minutes.
                var grew = _grewAt.TryGetValue(f.FullName, out var g) ? g : f.LastWriteTime;
                if (now - grew < TimeSpan.FromMinutes(5) || now - f.CreationTime < TimeSpan.FromSeconds(60)) partial.Add(f);
            }
        }
        catch { partial = new(); }

        foreach (var gone in _last.Keys.Where(k => partial.All(f => !f.FullName.Equals(k, StringComparison.OrdinalIgnoreCase))).ToList())
        {
            _last.Remove(gone);
            _grewAt.Remove(gone);
            BrowserDownloads.Forget(gone);
        }

        if (partial.Count == 0)
        {
            if (Notch.Hub.Has(ActivityId)) Notch.Hub.Remove(ActivityId);
            _speed = 0;
            if (++_idleTicks > 5) _poll.Stop();
            return;
        }
        _idleTicks = 0;

        long received = 0, total = 0;
        var allKnown = true;
        double speed = 0;
        var stalled = true;
        BrowserDownload? info = null;
        foreach (var f in partial)
        {
            received += f.Length;
            if (_last.TryGetValue(f.FullName, out var prev) && now > prev.At)
                speed += Math.Max(0, f.Length - prev.Bytes) / (now - prev.At).TotalSeconds;
            _last[f.FullName] = (f.Length, now);
            if (_grewAt.TryGetValue(f.FullName, out var g) && now - g < TimeSpan.FromSeconds(6)) stalled = false;
            var d = BrowserDownloads.For(f.FullName);
            info ??= d;
            if (d is { TotalBytes: > 0 }) total += d.TotalBytes; else allKnown = false;
        }
        _speed = _speed <= 0 ? speed : _speed * 0.6 + speed * 0.4; // smooth the number so it doesn't flicker

        var single = partial.Count == 1;
        var unconfirmed = single && partial[0].Name.StartsWith("Unconfirmed ", StringComparison.OrdinalIgnoreCase);
        var name = single ? info?.Name ?? CleanName(partial[0].Name) : $"{partial.Count} downloads";
        double? progress = allKnown && total > 0 ? Math.Clamp((double)received / total, 0, 1) : null;

        string status;
        if (stalled) status = unconfirmed ? "Waiting for you to choose where to save" : "Paused";
        else
        {
            var parts = new List<string>();
            if (progress is { } pr) parts.Add($"{pr * 100:0}%");
            parts.Add(progress != null ? $"{Ui.FormatBytes(received)} of {Ui.FormatBytes(total)}" : Ui.FormatBytes(received));
            if (_speed > 1024) parts.Add($"{Ui.FormatBytes((long)_speed)}/s");
            if (progress != null && _speed > 1024) parts.Add(Eta((total - received) / _speed));
            status = string.Join(" · ", parts);
        }

        var details = new List<string> { name, status };
        if (info?.Source is { } src) details.Add($"From {src}" + (string.IsNullOrEmpty(info.Browser) ? "" : $" · {info.Browser}"));
        Notch.Hub.Upsert(ActivityId, a =>
        {
            a.Glyph = Glyphs.Download;
            a.Text = "";
            a.Progress = null; // the pill draws its own bar
            a.Detail = string.Join(Environment.NewLine, details);
            a.Accent = stalled ? Ui.Orange : Ui.Accent;
            a.Priority = 30;
            a.ExpiresAt = now.AddSeconds(30);
            a.CompactContent = _pill ??= new DownloadPill();
            _pill.Update(name, progress, stalled ? (unconfirmed ? "Save as…" : "Paused") : ShortStatus(progress, _speed, total - received), a.Accent);
        });
    }

    private DownloadPill? _pill;

    private static string ShortStatus(double? progress, double speed, long left)
    {
        if (progress is { } p)
            return speed > 1024 ? $"{p * 100:0}% · {Eta(left / speed)}" : $"{p * 100:0}%";
        return speed > 1024 ? $"{Ui.FormatBytes((long)speed)}/s" : "";
    }

    private static string Eta(double seconds)
    {
        if (double.IsInfinity(seconds) || double.IsNaN(seconds) || seconds < 0) return "";
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m left" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}m {t.Seconds:00}s left" : $"{Math.Max(1, t.Seconds)}s left";
    }

    private double _speed;

    private void Stop()
    {
        _poll.Stop();
        if (Notch.Hub.Has(ActivityId)) Notch.Hub.Remove(ActivityId);
    }

    private static string CleanName(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        // Chrome names in-progress files "Unconfirmed 123456" until the name is known.
        return name.StartsWith("Unconfirmed ", StringComparison.OrdinalIgnoreCase) ? "Downloading…" : name;
    }
}

/// <summary>Closed-notch download view: file name, a slim animated progress bar, and percent with time left.</summary>
internal sealed class DownloadPill : System.Windows.Controls.StackPanel
{
    private readonly System.Windows.Controls.TextBlock _name = new()
    {
        FontSize = 12, FontWeight = System.Windows.FontWeights.SemiBold, Foreground = System.Windows.Media.Brushes.White,
        MaxWidth = 130, TextTrimming = System.Windows.TextTrimming.CharacterEllipsis, VerticalAlignment = System.Windows.VerticalAlignment.Center,
    };
    private readonly System.Windows.Controls.Border _track = new()
    {
        Width = 64, Height = 4, CornerRadius = new System.Windows.CornerRadius(2), Margin = new System.Windows.Thickness(10, 0, 0, 0),
        VerticalAlignment = System.Windows.VerticalAlignment.Center, ClipToBounds = true,
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
    };
    private readonly System.Windows.Controls.Border _fill = new()
    {
        Height = 4, CornerRadius = new System.Windows.CornerRadius(2), HorizontalAlignment = System.Windows.HorizontalAlignment.Left, Width = 0,
    };
    private readonly System.Windows.Controls.TextBlock _status = new()
    {
        FontSize = 11, Margin = new System.Windows.Thickness(8, 0, 0, 0), VerticalAlignment = System.Windows.VerticalAlignment.Center,
        Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF)),
        MinWidth = 104, MaxWidth = 150, TextTrimming = System.Windows.TextTrimming.CharacterEllipsis,
    };
    private bool? _indeterminate;

    public DownloadPill()
    {
        Orientation = System.Windows.Controls.Orientation.Horizontal;
        VerticalAlignment = System.Windows.VerticalAlignment.Center;
        _track.Child = _fill;
        Children.Add(_name);
        Children.Add(_track);
        Children.Add(_status);
    }

    public void Update(string name, double? progress, string status, System.Windows.Media.Brush accent)
    {
        _name.Text = name;
        _status.Text = status;
        _status.Visibility = string.IsNullOrEmpty(status) ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
        _fill.Background = accent;
        var animate = SettingsStore.Current.Appearance.AnimationsEnabled;
        if (progress is { } p)
        {
            if (_indeterminate != false) { _fill.BeginAnimation(MarginProperty, null); _fill.Margin = new System.Windows.Thickness(0); _indeterminate = false; }
            var w = _track.Width * p;
            if (animate) _fill.BeginAnimation(WidthProperty, new System.Windows.Media.Animation.DoubleAnimation(w, TimeSpan.FromMilliseconds(900)));
            else _fill.Width = w;
        }
        else if (_indeterminate != true)
        {
            // Size unknown yet: a short segment sweeps across the track.
            _indeterminate = true;
            _fill.BeginAnimation(WidthProperty, null);
            _fill.Width = 22;
            if (animate)
                _fill.BeginAnimation(MarginProperty, new System.Windows.Media.Animation.ThicknessAnimation(
                    new System.Windows.Thickness(-22, 0, 0, 0), new System.Windows.Thickness(_track.Width, 0, 0, 0), TimeSpan.FromSeconds(1.2))
                { RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });
        }
    }
}
