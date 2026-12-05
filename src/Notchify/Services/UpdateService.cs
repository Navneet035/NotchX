using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Threading;
using Notchify.Core;

namespace Notchify.Services;

/// <summary>
/// Keeps NotchX up to date from GitHub Releases (Settings › General › Updates; the repository is configurable,
/// so a fork can ship its own builds). A newer release's NotchX.exe is downloaded next to the running one and
/// swapped in on restart: Windows lets a running exe be renamed, so the old one moves aside, the new one takes
/// its name, and the leftover is deleted on the next start. Nothing is installed without the user's click
/// unless "install automatically" is on.
/// </summary>
public sealed class UpdateService
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromHours(6) };
    private string? _staged;
    private string? _stagedVersion;

    public UpdateService() => _timer.Tick += (_, _) => _ = CheckAsync(false);

    public string Status { get; private set; } = "";

    public void Start()
    {
        CleanupOldExe();
        _timer.Start();
        // Give startup a moment before touching the network.
        var first = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        first.Tick += (_, _) => { first.Stop(); _ = CheckAsync(false); };
        first.Start();
    }

    private static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "NotchX.exe");

    private static void CleanupOldExe()
    {
        try
        {
            var old = Path.ChangeExtension(ExePath, ".old.exe");
            if (File.Exists(old)) File.Delete(old);
        }
        catch (Exception ex) { Log.Info("update cleanup: " + ex.Message); }
    }

    /// <summary>Look for a newer release; download it when found. <paramref name="manual"/> reports "up to date" too.</summary>
    public async Task CheckAsync(bool manual)
    {
        var s = SettingsStore.Current.Updates;
        if (!s.Enabled && !manual) return;
        if (PackageInfo.IsPackaged) { Status = "The Store version updates through the Microsoft Store."; if (manual) Notify(Status); return; }
        try
        {
            var repo = string.IsNullOrWhiteSpace(s.Repository) ? DefaultRepo : s.Repository.Trim();
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/releases/latest");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var res = await Http.Client.SendAsync(req);
            if (!res.IsSuccessStatusCode) { Status = $"Couldn't check for updates (GitHub {(int)res.StatusCode})"; if (manual) Notify(Status); return; }
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            if (!TryVersion(tag, out var latest) || !TryVersion(AppInfo.Version, out var current) || latest <= current)
            {
                Status = $"Up to date ({AppInfo.Version})";
                if (manual) Notify(Status);
                return;
            }
            var arch = Environment.Is64BitProcess && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64";
            string? url = null;
            foreach (var asset in root.GetProperty("assets").EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                var u = asset.GetProperty("browser_download_url").GetString();
                if (name.Contains(arch, StringComparison.OrdinalIgnoreCase) || url == null) url = u;
            }
            if (url == null) { Status = $"Release {tag} has no NotchX.exe to download"; if (manual) Notify(Status); return; }
            if (_stagedVersion == tag && _staged != null && File.Exists(_staged)) { Offer(tag); return; }

            Status = $"Downloading {tag}…";
            var staged = Path.ChangeExtension(ExePath, ".new.exe");
            using (var dl = await Http.Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                dl.EnsureSuccessStatusCode();
                await using var fs = File.Create(staged);
                await dl.Content.CopyToAsync(fs);
            }
            // A truncated download must never replace a working app.
            if (new FileInfo(staged).Length < 10_000_000) { File.Delete(staged); Status = "Update download was incomplete"; return; }
            _staged = staged;
            _stagedVersion = tag;
            Status = $"{tag} is ready to install";
            if (s.InstallAutomatically) Ui.Post(() => InstallAndRestart());
            else Offer(tag);
        }
        catch (Exception ex)
        {
            Status = "Update check failed: " + ex.Message;
            Log.Info(Status);
            if (manual) Notify("Couldn't check for updates");
        }
    }

    private static readonly string DefaultRepo = new Uri(AppInfo.RepoUrl).AbsolutePath.Trim('/');

    private static bool TryVersion(string text, out Version version)
    {
        var t = text.Trim().TrimStart('v', 'V');
        var plus = t.IndexOfAny(new[] { '+', '-' });
        if (plus > 0) t = t[..plus];
        return Version.TryParse(t, out version!);
    }

    private void Offer(string tag) => Ui.Post(() =>
    {
        var island = new Island
        {
            Key = "update",
            Glyph = Glyphs.Download,
            Title = $"NotchX {tag} is ready",
            Message = "Restart to update — takes a second",
            Accent = Ui.Green,
            Duration = TimeSpan.FromSeconds(12),
            Priority = IslandPriority.Normal,
        };
        island.Actions.Add(new IslandAction("Restart now", () => InstallAndRestart(), true));
        island.Actions.Add(new IslandAction("Later", () => { }));
        Notch.Hub.Show(island);
    });

    private static void Notify(string text) => Ui.Post(() => Notch.Hub.Notify(Glyphs.Info, "Updates", text, Ui.Gray, IslandPriority.Low, 4, "update"));

    /// <summary>Swap the downloaded exe in and restart. Falls back to the current version on any failure.</summary>
    public void InstallAndRestart()
    {
        if (_staged == null || !File.Exists(_staged)) return;
        var exe = ExePath;
        var old = Path.ChangeExtension(exe, ".old.exe");
        try
        {
            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);            // allowed while running
            try { File.Move(_staged, exe); }
            catch { File.Move(old, exe); throw; } // put the working version back
            Log.Info($"updated to {_stagedVersion}");
            Process.Start(new ProcessStartInfo(exe, "--restart") { UseShellExecute = false });
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            Log.Error("install update", ex);
            Notify("Couldn't install the update; still on " + AppInfo.Version);
        }
    }
}
