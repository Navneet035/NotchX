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
    private FileSystemWatcher? _watcher;
    private readonly Dictionary<string, (long Bytes, DateTime At)> _last = new(StringComparer.OrdinalIgnoreCase);
    private int _idleTicks;

    public DownloadProgressService() => _poll.Tick += (_, _) => Tick();

    public void Start()
    {
        if (_watcher != null) { Wake(); return; }
        try
        {
            var dir = Paths.Downloads;
            if (!Directory.Exists(dir)) return;
            _watcher = new FileSystemWatcher(dir) { IncludeSubdirectories = false, EnableRaisingEvents = true };
            foreach (var p in Patterns) _watcher.Filters.Add(p);
            _watcher.Created += (_, _) => Ui.Post(Wake);
            _watcher.Changed += (_, _) => Ui.Post(Wake);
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
        List<FileInfo> partial;
        try
        {
            var dir = new DirectoryInfo(Paths.Downloads);
            partial = Patterns.SelectMany(p => dir.EnumerateFiles(p))
                // Old leftovers from cancelled downloads don't count.
                .Where(f => DateTime.Now - f.LastWriteTime < TimeSpan.FromSeconds(30))
                .ToList();
        }
        catch { partial = new(); }

        if (partial.Count == 0)
        {
            if (Notch.Hub.Has(ActivityId)) Notch.Hub.Remove(ActivityId);
            _last.Clear();
            if (++_idleTicks > 5) _poll.Stop();
            return;
        }
        _idleTicks = 0;

        var now = DateTime.Now;
        long total = 0;
        double speed = 0;
        foreach (var f in partial)
        {
            total += f.Length;
            if (_last.TryGetValue(f.FullName, out var prev) && now > prev.At)
                speed += Math.Max(0, f.Length - prev.Bytes) / (now - prev.At).TotalSeconds;
            _last[f.FullName] = (f.Length, now);
        }
        foreach (var gone in _last.Keys.Where(k => partial.All(f => !f.FullName.Equals(k, StringComparison.OrdinalIgnoreCase))).ToList())
            _last.Remove(gone);

        var name = partial.Count == 1 ? CleanName(partial[0].Name) : $"{partial.Count} downloads";
        var detail = Ui.FormatBytes(total) + (speed > 1024 ? $" · {Ui.FormatBytes((long)speed)}/s" : "");
        Notch.Hub.Upsert(ActivityId, a =>
        {
            a.Glyph = Glyphs.Download;
            a.Text = name;
            a.Detail = detail;
            a.Accent = Ui.Accent;
            a.Priority = 30;
            a.ExpiresAt = now.AddSeconds(30);
        });
    }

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
