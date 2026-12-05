using System.Collections.Concurrent;
using System.IO;
using Microsoft.Data.Sqlite;
using Notchify.Core;

namespace Notchify.Services;

/// <summary>What the browser knows about a download in progress: its real name, full size and where it came from.</summary>
public sealed record BrowserDownload(string Name, long TotalBytes, string? Source, string Browser);

/// <summary>
/// Chromium browsers (Brave, Chrome, Edge, Vivaldi, Opera) record each download — final name and total size — in
/// the profile's History database as soon as the name is known. Reading it lets the notch show a real percentage
/// and time left instead of just "bytes so far". The database is opened read-only and "immutable", so the browser's
/// own locks are never touched; nothing is written.
/// </summary>
public static class BrowserDownloads
{
    private static readonly (string Name, string Root)[] Browsers =
    {
        ("Brave", @"BraveSoftware\Brave-Browser\User Data"),
        ("Chrome", @"Google\Chrome\User Data"),
        ("Edge", @"Microsoft\Edge\User Data"),
        ("Vivaldi", @"Vivaldi\User Data"),
        ("Chromium", @"Chromium\User Data"),
    };

    private static readonly ConcurrentDictionary<string, BrowserDownload> Found = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, DateTime> Tried = new(StringComparer.OrdinalIgnoreCase);
    private static int _busy;

    /// <summary>Cached answer for a partial file; starts a background look-up (at most every 3 s per file) when unknown.</summary>
    public static BrowserDownload? For(string partialPath)
    {
        if (Found.TryGetValue(partialPath, out var hit)) return hit;
        if (Tried.TryGetValue(partialPath, out var at) && DateTime.Now - at < TimeSpan.FromSeconds(3)) return null;
        Tried[partialPath] = DateTime.Now;
        if (Interlocked.Exchange(ref _busy, 1) == 0)
            Task.Run(() =>
            {
                try { Lookup(partialPath); }
                catch (Exception ex) { Log.Info("browser downloads: " + ex.Message); }
                finally { Interlocked.Exchange(ref _busy, 0); }
            });
        return null;
    }

    public static void Forget(string partialPath)
    {
        Found.TryRemove(partialPath, out _);
        Tried.TryRemove(partialPath, out _);
    }

    private static void Lookup(string partialPath)
    {
        var started = DateTime.Now.AddHours(-12);
        try { started = File.GetCreationTime(partialPath).AddMinutes(-2); } catch { }
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var (browser, root) in Browsers)
        {
            var dir = Path.Combine(local, root);
            if (!Directory.Exists(dir)) continue;
            foreach (var profile in Directory.EnumerateDirectories(dir))
            {
                var history = Path.Combine(profile, "History");
                // Only profiles whose history changed since this download began can hold it.
                if (!File.Exists(history) || File.GetLastWriteTime(history) < started) continue;
                if (Query(history, partialPath) is { } d)
                {
                    Found[partialPath] = d with { Browser = browser };
                    return;
                }
            }
        }
    }

    private static BrowserDownload? Query(string history, string partialPath)
    {
        var uri = new Uri(history).AbsoluteUri + "?immutable=1";
        using var db = new SqliteConnection($"Data Source={uri};Mode=ReadOnly;Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT target_path, total_bytes, tab_url FROM downloads WHERE current_path = $p COLLATE NOCASE ORDER BY start_time DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$p", partialPath);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var target = r.IsDBNull(0) ? "" : r.GetString(0);
        var total = r.IsDBNull(1) ? 0 : r.GetInt64(1);
        var url = r.IsDBNull(2) ? null : r.GetString(2);
        string? host = null;
        if (Uri.TryCreate(url, UriKind.Absolute, out var u)) host = u.Host.StartsWith("www.") ? u.Host[4..] : u.Host;
        var name = string.IsNullOrEmpty(target) ? Path.GetFileNameWithoutExtension(partialPath) : Path.GetFileName(target);
        return new BrowserDownload(name, total, host, "");
    }
}
