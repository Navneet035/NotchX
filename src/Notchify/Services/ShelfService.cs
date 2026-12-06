using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Text.Json.Serialization;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Notchify.Core;

namespace Notchify.Services;

public sealed class ShelfItem : ObservableObject
{
    private bool _selected;
    public string Path { get; set; } = "";
    public DateTime Added { get; set; } = DateTime.Now;
    /// <summary>Optional user-chosen icon (image, .ico, or an exe/shortcut to borrow from).</summary>
    public string? CustomIcon { get; set; }

    [JsonIgnore] public bool HasCustomIcon => !string.IsNullOrEmpty(CustomIcon);
    [JsonIgnore]
    public string Name
    {
        get
        {
            var name = System.IO.Path.GetFileName(Path.TrimEnd('\\'));
            // Shortcuts read better as the app's name: "Claude", not "Claude.lnk".
            var ext = System.IO.Path.GetExtension(name);
            return ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) || ext.Equals(".url", StringComparison.OrdinalIgnoreCase)
                ? System.IO.Path.GetFileNameWithoutExtension(name) : name;
        }
    }
    [JsonIgnore] public bool Exists => File.Exists(Path) || Directory.Exists(Path);
    [JsonIgnore] public bool IsImage => ShelfService.ImageExtensions.Contains(System.IO.Path.GetExtension(Path).ToLowerInvariant());
    [JsonIgnore] public bool IsZip => System.IO.Path.GetExtension(Path).Equals(".zip", StringComparison.OrdinalIgnoreCase);
    [JsonIgnore] public bool IsPdf => System.IO.Path.GetExtension(Path).Equals(".pdf", StringComparison.OrdinalIgnoreCase);
    [JsonIgnore]
    public ImageSource? Thumbnail =>
        HasCustomIcon ? Ui.ItemIcon(CustomIcon, Path) :
        IsImage ? Ui.LoadImage(Path, 120) ?? Ui.FileIcon(Path) : Ui.FileIcon(Path);

    internal void IconChanged() { Raise(nameof(Thumbnail)); Raise(nameof(HasCustomIcon)); }
    [JsonIgnore] public bool Selected { get => _selected; set => Set(ref _selected, value); }
    [JsonIgnore]
    public string SizeText
    {
        get
        {
            try { return File.Exists(Path) ? Ui.FormatBytes(new FileInfo(Path).Length) : "Folder"; }
            catch { return ""; }
        }
    }
}

/// <summary>
/// The file shelf: drag files onto the notch to stash them, drag them out wherever you need.
/// Survives restarts. Also hosts zip/unzip and offline image conversion.
/// </summary>
public sealed class ShelfService
{
    public static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".heic", ".heif", ".webp", ".ico", ".jxr" };

    public ObservableCollection<ShelfItem> Items { get; } = new();

    public void Load()
    {
        foreach (var i in JsonStore.Load<List<ShelfItem>>("shelf").Where(i => i.Exists)) Items.Add(i);
    }

    private void Save() => JsonStore.Save("shelf", Items.ToList());

    public void Add(IEnumerable<string> paths)
    {
        foreach (var p in paths)
        {
            if (Items.Any(i => string.Equals(i.Path, p, StringComparison.OrdinalIgnoreCase))) continue;
            Items.Insert(0, new ShelfItem { Path = p });
        }
        Save();
    }

    // ---------- Drops from browsers and other apps ----------
    // Browsers don't hand over a real file when you drag an image: they offer a "virtual file"
    // (FileGroupDescriptorW + FileContents), a bitmap, and/or the image's URL. Anything that isn't already a file
    // is written to NotchX's own shelf folder, and deleted again when it is removed from the shelf, so it never
    // piles up in Downloads.

    /// <summary>True when the drag carries something the shelf can take (files, a picture, an image link).</summary>
    public static bool CanAccept(System.Windows.IDataObject data) =>
        data.GetDataPresent(System.Windows.DataFormats.FileDrop) || data.GetDataPresent("FileGroupDescriptorW") ||
        data.GetDataPresent(System.Windows.DataFormats.Bitmap) || data.GetDataPresent("UniformResourceLocatorW") ||
        data.GetDataPresent("text/x-moz-url") || data.GetDataPresent(System.Windows.DataFormats.Html);

    /// <summary>
    /// Put whatever was dropped on the shelf. Each source is tried on its own, so one that fails (browsers reject
    /// some requests) never stops the next. Shows a short confirmation, or says why nothing was added.
    /// </summary>
    public async Task<bool> AddFromDropAsync(System.Windows.IDataObject data)
    {
        // The drag data is only valid during the drop itself: read everything before the first await.
        string[]? files = Try(() => data.GetData(System.Windows.DataFormats.FileDrop) as string[], "files");
        List<string>? saved = files is { Length: > 0 } ? null : Try(() => SaveVirtualFiles(data), "virtual files");
        var url = Try(() => ImageUrl(data), "url");
        var bmp = Try(() => data.GetData(System.Windows.DataFormats.Bitmap) as BitmapSource, "bitmap");
        bmp?.Freeze();

        List<string>? added = null;
        if (files is { Length: > 0 }) added = files.ToList();
        else if (saved is { Count: > 0 }) added = saved;
        // Prefer the original file from the web (full quality, real format) over a rendered bitmap.
        else if (url != null && await DownloadAsync(url) is { } downloaded) added = new() { downloaded };
        else if (bmp != null)
        {
            try
            {
                Directory.CreateDirectory(Paths.Shelf);
                var path = Unique(System.IO.Path.Combine(Paths.Shelf, $"Image {DateTime.Now:yyyy-MM-dd HH.mm.ss}.png"));
                ClipboardService.SavePng(bmp, path);
                added = new() { path };
            }
            catch (Exception ex) { Log.Error("shelf drop bitmap", ex); }
        }

        if (added is { Count: > 0 })
        {
            Add(added);
            return true;
        }
        Log.Info("shelf drop: nothing usable; formats = " + string.Join(", ", Try(() => data.GetFormats(false), "formats") ?? Array.Empty<string>()));
        Notch.Hub.Notify(Glyphs.Warning, "Couldn't add that to the Shelf", "The app didn't share a file or image. Try saving it first.",
            Ui.Orange, IslandPriority.Normal, 4, "shelf-drop", "shelf");
        return false;

        static T? Try<T>(Func<T?> read, string what) where T : class
        {
            try { return read(); }
            catch (Exception ex) { Log.Info($"shelf drop {what}: {ex.Message}"); return null; }
        }
    }

    private static List<string> SaveVirtualFiles(System.Windows.IDataObject data)
    {
        var result = new List<string>();
        if (!data.GetDataPresent("FileGroupDescriptorW")) return result;
        var bytes = ReadOle(data, "FileGroupDescriptorW", -1);
        if (bytes == null || bytes.Length < 4) return result;
        // FILEGROUPDESCRIPTORW: a count, then FILEDESCRIPTORW records of 592 bytes with the name at offset 72.
        var count = Math.Min(BitConverter.ToInt32(bytes, 0), 50);
        Directory.CreateDirectory(Paths.Shelf);
        for (var i = 0; i < count && bytes.Length >= 4 + (i + 1) * 592; i++)
        {
            var offset = 4 + i * 592;
            var attributes = BitConverter.ToUInt32(bytes, offset + 52);
            if ((attributes & 0x10) != 0) continue; // a folder entry
            var name = System.Text.Encoding.Unicode.GetString(bytes, offset + 72, 520).Split('\0')[0];
            // Browsers ask for the item by its index; WPF's own GetData uses -1, which they reject (DV_E_FORMATETC).
            var content = ReadOle(data, "FileContents", i);
            if (content == null || content.Length == 0) continue;
            name = SafeName(string.IsNullOrWhiteSpace(name) ? $"Dropped {DateTime.Now:yyyy-MM-dd HH.mm.ss}" + SniffExtension(content) : name);
            if (System.IO.Path.GetExtension(name).Length == 0) name += SniffExtension(content);
            var path = Unique(System.IO.Path.Combine(Paths.Shelf, name));
            File.WriteAllBytes(path, content);
            result.Add(path);
        }
        return result;
    }

    /// <summary>Read one clipboard/drag format straight from the OLE data object, as a stream or global memory.</summary>
    private static byte[]? ReadOle(System.Windows.IDataObject data, string format, int index)
    {
        if (data is not System.Runtime.InteropServices.ComTypes.IDataObject com) return null;
        var fmt = new System.Runtime.InteropServices.ComTypes.FORMATETC
        {
            cfFormat = unchecked((short)System.Windows.DataFormats.GetDataFormat(format).Id),
            dwAspect = System.Runtime.InteropServices.ComTypes.DVASPECT.DVASPECT_CONTENT,
            lindex = index,
            ptd = IntPtr.Zero,
            tymed = System.Runtime.InteropServices.ComTypes.TYMED.TYMED_HGLOBAL | System.Runtime.InteropServices.ComTypes.TYMED.TYMED_ISTREAM,
        };
        com.GetData(ref fmt, out var medium);
        try
        {
            if (medium.tymed == System.Runtime.InteropServices.ComTypes.TYMED.TYMED_HGLOBAL)
            {
                var size = (int)GlobalSize(medium.unionmember);
                var ptr = GlobalLock(medium.unionmember);
                try
                {
                    var buffer = new byte[size];
                    System.Runtime.InteropServices.Marshal.Copy(ptr, buffer, 0, size);
                    return buffer;
                }
                finally { GlobalUnlock(medium.unionmember); }
            }
            if (medium.tymed == System.Runtime.InteropServices.ComTypes.TYMED.TYMED_ISTREAM)
            {
                var stream = (System.Runtime.InteropServices.ComTypes.IStream)System.Runtime.InteropServices.Marshal.GetObjectForIUnknown(medium.unionmember);
                try
                {
                    using var ms = new MemoryStream();
                    var chunk = new byte[64 * 1024];
                    var readPtr = System.Runtime.InteropServices.Marshal.AllocCoTaskMem(sizeof(int));
                    try
                    {
                        while (true)
                        {
                            stream.Read(chunk, chunk.Length, readPtr);
                            var read = System.Runtime.InteropServices.Marshal.ReadInt32(readPtr);
                            if (read <= 0) break;
                            ms.Write(chunk, 0, read);
                            if (ms.Length > 512L * 1024 * 1024) break; // sanity cap
                        }
                    }
                    finally { System.Runtime.InteropServices.Marshal.FreeCoTaskMem(readPtr); }
                    return ms.ToArray();
                }
                finally { System.Runtime.InteropServices.Marshal.ReleaseComObject(stream); }
            }
            return null;
        }
        finally { ReleaseStgMedium(ref medium); }
    }

    [System.Runtime.InteropServices.DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref System.Runtime.InteropServices.ComTypes.STGMEDIUM medium);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr h);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr h);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr h);

    /// <summary>Pick a file extension from the first bytes, for downloads and drops that don't name one.</summary>
    private static string SniffExtension(byte[] b)
    {
        bool Starts(params byte[] sig) => b.Length >= sig.Length && sig.Select((x, i) => b[i] == x).All(x => x);
        if (Starts(0x89, 0x50, 0x4E, 0x47)) return ".png";
        if (Starts(0xFF, 0xD8, 0xFF)) return ".jpg";
        if (Starts(0x47, 0x49, 0x46, 0x38)) return ".gif";
        if (Starts(0x42, 0x4D)) return ".bmp";
        if (b.Length >= 12 && Starts(0x52, 0x49, 0x46, 0x46) && b[8] == 0x57 && b[9] == 0x45 && b[10] == 0x42 && b[11] == 0x50) return ".webp";
        if (b.Length >= 12 && b[4] == 0x66 && b[5] == 0x74 && b[6] == 0x79 && b[7] == 0x70) return b[8] == 0x61 && b[9] == 0x76 ? ".avif" : ".heic";
        if (Starts(0x25, 0x50, 0x44, 0x46)) return ".pdf";
        if (Starts(0x50, 0x4B, 0x03, 0x04)) return ".zip";
        return "";
    }

    private static string? ImageUrl(System.Windows.IDataObject data)
    {
        string? Text(string format)
        {
            try
            {
                return data.GetData(format) switch
                {
                    string s => s,
                    MemoryStream ms => System.Text.Encoding.Unicode.GetString(ms.ToArray()),
                    _ => null,
                };
            }
            catch { return null; }
        }
        // An <img src> in the dragged HTML is the image itself; the URL format may be the page link around it.
        if (Text(System.Windows.DataFormats.Html) is { } html &&
            System.Text.RegularExpressions.Regex.Match(html, "<img[^>]+src=\"(https?://[^\"]+)\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } m)
            return System.Net.WebUtility.HtmlDecode(m.Groups[1].Value);
        var url = (Text("UniformResourceLocatorW") ?? Text("text/x-moz-url"))?.Split('\0', '\n')[0].Trim();
        return url != null && Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https") ? url : null;
    }

    private static async Task<string?> DownloadAsync(string url)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, url);
            // Many image hosts refuse non-browser clients; ask like a browser fetching an image would.
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
            req.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/png,image/*;q=0.8,*/*;q=0.5");
            using var res = await Http.Client.SendAsync(req, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!res.IsSuccessStatusCode) { Log.Info($"shelf download: HTTP {(int)res.StatusCode}"); return null; }
            var bytes = await res.Content.ReadAsByteArrayAsync(cts.Token);
            var type = res.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
            // Trust the bytes over the header (CDNs often say application/octet-stream).
            var ext = SniffExtension(bytes);
            if (ext.Length == 0)
                ext = type switch { "image/svg+xml" => ".svg", _ when type.StartsWith("image/") => ".img", _ => "" };
            if (ext.Length == 0) return null; // a web page, not a picture or file
            var name = System.IO.Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(new Uri(url).AbsolutePath));
            name = SafeName(string.IsNullOrWhiteSpace(name) ? $"Image {DateTime.Now:yyyy-MM-dd HH.mm.ss}" : name);
            Directory.CreateDirectory(Paths.Shelf);
            var path = Unique(System.IO.Path.Combine(Paths.Shelf, name + ext));
            await File.WriteAllBytesAsync(path, bytes, cts.Token);
            return path;
        }
        catch (Exception ex) { Log.Info("shelf download: " + ex.Message); return null; }
    }

    private static string SafeName(string name)
    {
        foreach (var c in System.IO.Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name.Length > 120 ? name[..120] : name;
    }

    public void SetIcon(ShelfItem item, string? icon)
    {
        Ui.ForgetIcon(item.CustomIcon);
        item.CustomIcon = icon;
        item.IconChanged();
        Save();
    }

    public void Remove(ShelfItem item)
    {
        Ui.ForgetIcon(item.CustomIcon);
        Items.Remove(item);
        // Files Notchify created itself (captures, conversions) are cleaned up with the shelf entry.
        if (item.Path.StartsWith(Paths.Shelf, StringComparison.OrdinalIgnoreCase))
            try { File.Delete(item.Path); } catch { }
        Save();
    }

    // ---- one shelf entry per screenshot ----
    // Snipping Tool / Win+Shift+S puts the shot in the clipboard *and* auto-saves it to Pictures\Screenshots, so both
    // the clipboard path and the folder watcher see it. Whichever comes second updates the first instead of adding.
    private static string? _lastShotPath;
    private static DateTime _lastShotAt;
    private static bool _lastShotIsCopy;

    /// <summary>Add a screenshot unless it's the same shot that just arrived the other way. Returns false when skipped.</summary>
    public bool AddScreenshot(string path, bool isClipboardCopy)
    {
        var recent = _lastShotPath != null && (DateTime.Now - _lastShotAt).TotalSeconds < 10;
        if (recent && _lastShotIsCopy && !isClipboardCopy)
        {
            // The real file arrived after our clipboard copy: keep the real one, drop the copy.
            if (Items.FirstOrDefault(i => string.Equals(i.Path, _lastShotPath, StringComparison.OrdinalIgnoreCase)) is { } copy)
            {
                var index = Items.IndexOf(copy);
                Remove(copy);
                Items.Insert(Math.Min(index, Items.Count), new ShelfItem { Path = path });
                Save();
            }
            else Add(new[] { path });
            _lastShotPath = null;
            return false;
        }
        if (recent && isClipboardCopy != _lastShotIsCopy)
        {
            // The clipboard copy arrived after the saved file: nothing to add.
            try { if (isClipboardCopy) File.Delete(path); } catch { }
            _lastShotPath = null;
            return false;
        }
        Add(new[] { path });
        _lastShotPath = path;
        _lastShotAt = DateTime.Now;
        _lastShotIsCopy = isClipboardCopy;
        return true;
    }

    public void Clear()
    {
        foreach (var i in Items.ToList()) Remove(i);
    }

    /// <summary>Remove items older than Settings › Shelf › auto-clear (0 = keep forever). Runs at start and daily.</summary>
    public void AutoClear()
    {
        _autoClearTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromHours(6) };
        _autoClearTimer.Tick -= AutoClearTick;
        _autoClearTimer.Tick += AutoClearTick;
        _autoClearTimer.Start();
        AutoClearTick(null, EventArgs.Empty);
    }

    private System.Windows.Threading.DispatcherTimer? _autoClearTimer;

    private void AutoClearTick(object? s, EventArgs e)
    {
        var days = SettingsStore.Current.Shelf.AutoClearDays;
        if (days <= 0) return;
        var cutoff = DateTime.Now.AddDays(-days);
        var old = Items.Where(i => i.Added < cutoff).ToList();
        foreach (var i in old) Remove(i);
        if (old.Count > 0) Log.Info($"shelf: auto-cleared {old.Count} item(s) older than {days} days");
    }

    /// <summary>Save a smaller JPEG copy of an image onto the shelf (quality and longest side from settings).</summary>
    /// <summary>Last result of a Shelf action ("Text copied", "1.2 MB → 300 KB"), shown in the Shelf while it's open.</summary>
    public event Action<string>? ActionResult;
    private void Report(string glyph, string title, string? message, System.Windows.Media.Brush accent, string key)
    {
        ActionResult?.Invoke(message is { Length: > 0 } ? $"{title} · {message}" : title);
        Notch.Hub.Notify(glyph, title, message, accent, IslandPriority.Low, 3, key);
    }

    public async Task<string?> CompressAsync(ShelfItem item)
    {
        var s = SettingsStore.Current.Shelf;
        var src = item.Path;
        try
        {
            var dest = await Task.Run(() =>
            {
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(src);
                bmp.EndInit();
                bmp.Freeze();
                System.Windows.Media.Imaging.BitmapSource frame = bmp;
                var max = Math.Max(bmp.PixelWidth, bmp.PixelHeight);
                if (s.CompressMaxSide > 0 && max > s.CompressMaxSide)
                {
                    var k = (double)s.CompressMaxSide / max;
                    frame = new System.Windows.Media.Imaging.TransformedBitmap(bmp, new System.Windows.Media.ScaleTransform(k, k));
                }
                var enc = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = Math.Clamp(s.CompressQuality, 30, 100) };
                // JPEG has no alpha: flatten onto white so transparent PNGs don't turn black.
                var flat = new System.Windows.Media.Imaging.FormatConvertedBitmap(frame, System.Windows.Media.PixelFormats.Bgr24, null, 0);
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(flat));
                var path = System.IO.Path.Combine(Paths.Shelf, System.IO.Path.GetFileNameWithoutExtension(src) + " (small).jpg");
                for (var n = 2; File.Exists(path); n++)
                    path = System.IO.Path.Combine(Paths.Shelf, System.IO.Path.GetFileNameWithoutExtension(src) + $" (small {n}).jpg");
                using (var fs = File.Create(path)) enc.Save(fs);
                return path;
            });
            var before = new FileInfo(src).Length;
            var after = new FileInfo(dest).Length;
            if (after >= before)
            {
                // Screenshots and small PNGs are often already smaller than any JPEG: don't add a bigger "smaller" copy.
                File.Delete(dest);
                Report(Glyphs.Info, "Already as small as it gets", $"{item.Name} · {Ui.FormatBytes(before)}", Ui.Gray, "shelf-compress");
                return null;
            }
            Add(new[] { dest });
            Report(Glyphs.Package, "Smaller copy added", $"{Ui.FormatBytes(before)} → {Ui.FormatBytes(after)}", Ui.Green, "shelf-compress");
            return dest;
        }
        catch (Exception ex)
        {
            Log.Info("compress: " + ex.Message);
            Report(Glyphs.Info, "Couldn't shrink that image", ex.Message, Ui.Orange, "shelf-compress");
            return null;
        }
    }

    /// <summary>Read the text in an image (Windows OCR) and copy it.</summary>
    public async Task CopyTextAsync(ShelfItem item)
    {
        try
        {
            var text = await OcrService.RecognizeAsync(item.Path);
            if (string.IsNullOrWhiteSpace(text))
            {
                Report(Glyphs.Text, "No text found", item.Name, Ui.Gray, "shelf-ocr");
                return;
            }
            Notch.Clipboard.SetTextSilently(text.Trim());
            var preview = text.Trim().Replace('\n', ' ');
            Report(Glyphs.Copy, "Text copied", preview.Length > 60 ? preview[..60] + "…" : preview, Ui.Green, "shelf-ocr");
        }
        catch (Exception ex)
        {
            Log.Info("shelf ocr: " + ex.Message);
            Report(Glyphs.Info, "Couldn't read text", ex.Message, Ui.Orange, "shelf-ocr");
        }
    }

    public IEnumerable<ShelfItem> Selection => Items.Any(i => i.Selected) ? Items.Where(i => i.Selected) : Items;

    internal static string OutputDir(string source)
    {
        var dir = System.IO.Path.GetDirectoryName(source);
        if (dir != null)
        {
            try
            {
                var probe = System.IO.Path.Combine(dir, ".notchify-probe");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return dir;
            }
            catch { }
        }
        return Paths.Shelf;
    }

    internal static string Unique(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        var dir = System.IO.Path.GetDirectoryName(path)!;
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        var ext = System.IO.Path.GetExtension(path);
        for (var n = 2; ; n++)
        {
            var candidate = System.IO.Path.Combine(dir, $"{name} ({n}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }

    public async Task<string?> ZipAsync(IReadOnlyList<ShelfItem> items)
    {
        if (items.Count == 0) return null;
        var first = items[0].Path;
        var baseName = items.Count == 1 ? System.IO.Path.GetFileNameWithoutExtension(first) : "Archive";
        var target = Unique(System.IO.Path.Combine(OutputDir(first), baseName + ".zip"));
        await Task.Run(() =>
        {
            using var zip = ZipFile.Open(target, ZipArchiveMode.Create);
            foreach (var item in items)
            {
                if (File.Exists(item.Path))
                    zip.CreateEntryFromFile(item.Path, System.IO.Path.GetFileName(item.Path), CompressionLevel.Optimal);
                else if (Directory.Exists(item.Path))
                {
                    var root = System.IO.Path.GetDirectoryName(item.Path.TrimEnd('\\'))!;
                    foreach (var f in Directory.EnumerateFiles(item.Path, "*", SearchOption.AllDirectories))
                        zip.CreateEntryFromFile(f, System.IO.Path.GetRelativePath(root, f).Replace('\\', '/'), CompressionLevel.Optimal);
                }
            }
        });
        Add(new[] { target });
        return target;
    }

    public async Task<string?> UnzipAsync(ShelfItem item)
    {
        if (!item.IsZip) return null;
        var target = Unique(System.IO.Path.Combine(OutputDir(item.Path), System.IO.Path.GetFileNameWithoutExtension(item.Path)));
        await Task.Run(() => ZipFile.ExtractToDirectory(item.Path, target));
        Add(new[] { target });
        return target;
    }

    /// <summary>
    /// Offline image conversion via WIC. HEIC input works when the free "HEIF Image Extensions"
    /// from the Microsoft Store is installed (it ships with most Windows 11 PCs).
    /// PDFs are rendered page by page with Windows.Data.Pdf.
    /// </summary>
    public async Task<List<string>> ConvertAsync(ShelfItem item, string format)
    {
        var outputs = new List<string>();
        var dir = OutputDir(item.Path);
        var name = System.IO.Path.GetFileNameWithoutExtension(item.Path);
        var ext = format.ToLowerInvariant() switch { "jpeg" or "jpg" => ".jpg", "tiff" => ".tiff", "bmp" => ".bmp", "gif" => ".gif", _ => ".png" };

        if (item.IsPdf)
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(item.Path);
            var pdf = await Windows.Data.Pdf.PdfDocument.LoadFromFileAsync(file);
            for (uint i = 0; i < pdf.PageCount; i++)
            {
                using var page = pdf.GetPage(i);
                using var ras = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await page.RenderToStreamAsync(ras, new Windows.Data.Pdf.PdfPageRenderOptions { DestinationWidth = (uint)(page.Size.Width * 2) });
                using var s = ras.AsStreamForRead();
                var frame = BitmapFrame.Create(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                var target = Unique(System.IO.Path.Combine(dir, $"{name} p{i + 1}{ext}"));
                Encode(frame, target, ext);
                outputs.Add(target);
            }
        }
        else
        {
            await Task.Run(() =>
            {
                var decoder = BitmapDecoder.Create(new Uri(item.Path), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var target = Unique(System.IO.Path.Combine(dir, name + ext));
                Encode(decoder.Frames[0], target, ext);
                outputs.Add(target);
            });
        }
        Add(outputs);
        return outputs;
    }

    private static void Encode(BitmapSource frame, string path, string ext)
    {
        BitmapEncoder enc = ext switch
        {
            ".jpg" => new JpegBitmapEncoder { QualityLevel = 92 },
            ".tiff" => new TiffBitmapEncoder(),
            ".bmp" => new BmpBitmapEncoder(),
            ".gif" => new GifBitmapEncoder(),
            _ => new PngBitmapEncoder(),
        };
        // JPEG/BMP don't support alpha; flatten onto white.
        if (ext is ".jpg" or ".bmp" && frame.Format != PixelFormats.Bgr24)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new System.Windows.Rect(0, 0, frame.PixelWidth, frame.PixelHeight));
                dc.DrawImage(frame, new System.Windows.Rect(0, 0, frame.PixelWidth, frame.PixelHeight));
            }
            var rtb = new RenderTargetBitmap(frame.PixelWidth, frame.PixelHeight, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            frame = rtb;
        }
        enc.Frames.Add(BitmapFrame.Create(frame));
        using var fs = File.Create(path);
        enc.Save(fs);
    }
}
