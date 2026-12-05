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

    /// <summary>Put whatever was dropped on the shelf. Returns false when nothing usable was found.</summary>
    public async Task<bool> AddFromDropAsync(System.Windows.IDataObject data)
    {
        try
        {
            if (data.GetData(System.Windows.DataFormats.FileDrop) is string[] { Length: > 0 } files) { Add(files); return true; }
            if (SaveVirtualFiles(data) is { Count: > 0 } saved) { Add(saved); return true; }
            // The drag data is only valid during the drop itself: read everything before the first await.
            var url = ImageUrl(data);
            var bmp = data.GetData(System.Windows.DataFormats.Bitmap) as BitmapSource;
            bmp?.Freeze();
            // Prefer the original file from the web (full quality, real format) over the rendered bitmap.
            if (url != null && await DownloadAsync(url) is { } downloaded) { Add(new[] { downloaded }); return true; }
            if (bmp != null)
            {
                var path = Unique(System.IO.Path.Combine(Paths.Shelf, $"Image {DateTime.Now:yyyy-MM-dd HH.mm.ss}.png"));
                Directory.CreateDirectory(Paths.Shelf);
                ClipboardService.SavePng(bmp, path);
                Add(new[] { path });
                return true;
            }
        }
        catch (Exception ex) { Log.Error("shelf drop", ex); }
        return false;
    }

    private static List<string> SaveVirtualFiles(System.Windows.IDataObject data)
    {
        var result = new List<string>();
        if (data.GetData("FileGroupDescriptorW") is not MemoryStream desc) return result;
        var bytes = desc.ToArray();
        if (bytes.Length < 4) return result;
        // FILEGROUPDESCRIPTORW: a count, then FILEDESCRIPTORW records of 592 bytes with the name at offset 72.
        var count = BitConverter.ToInt32(bytes, 0);
        // WPF's IDataObject only exposes the first FileContents stream.
        if (count < 1 || bytes.Length < 4 + 592) return result;
        var name = System.Text.Encoding.Unicode.GetString(bytes, 4 + 72, 520).Split('\0')[0];
        name = SafeName(string.IsNullOrWhiteSpace(name) ? $"Dropped {DateTime.Now:yyyy-MM-dd HH.mm.ss}" : name);
        if (data.GetData("FileContents") is not MemoryStream content || content.Length == 0) return result;
        Directory.CreateDirectory(Paths.Shelf);
        var path = Unique(System.IO.Path.Combine(Paths.Shelf, name));
        using (var fs = File.Create(path)) content.WriteTo(fs);
        result.Add(path);
        return result;
    }

    private static string? ImageUrl(System.Windows.IDataObject data)
    {
        string? Text(string format) => data.GetData(format) switch
        {
            string s => s,
            MemoryStream ms => System.Text.Encoding.Unicode.GetString(ms.ToArray()),
            _ => null,
        };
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
            using var res = await Http.Client.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!res.IsSuccessStatusCode) return null;
            var type = res.Content.Headers.ContentType?.MediaType ?? "";
            if (!type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null; // a web page, not a picture
            var ext = type.ToLowerInvariant() switch
            {
                "image/jpeg" => ".jpg", "image/png" => ".png", "image/gif" => ".gif", "image/webp" => ".webp",
                "image/bmp" => ".bmp", "image/svg+xml" => ".svg", "image/avif" => ".avif", _ => ".img",
            };
            var name = System.IO.Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(new Uri(url).AbsolutePath));
            name = SafeName(string.IsNullOrWhiteSpace(name) ? $"Image {DateTime.Now:yyyy-MM-dd HH.mm.ss}" : name);
            Directory.CreateDirectory(Paths.Shelf);
            var path = Unique(System.IO.Path.Combine(Paths.Shelf, name + ext));
            await using (var fs = File.Create(path)) await res.Content.CopyToAsync(fs, cts.Token);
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

    public void Clear()
    {
        foreach (var i in Items.ToList()) Remove(i);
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
