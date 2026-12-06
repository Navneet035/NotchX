using System.Windows;
using System.Windows.Interop;
using Notchify.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace Notchify.Services;

/// <summary>
/// Opens Windows' own share sheet for files: Nearby Share to another PC, Phone Link to your phone, mail, and any
/// app that accepts shares (WhatsApp, Telegram, OneNote…). Desktop apps reach it through the window-handle interop.
/// </summary>
public static class ShareService
{
    public static void ShareFiles(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        try
        {
            var owner = Application.Current.MainWindow;
            var hwnd = owner != null ? new WindowInteropHelper(owner).Handle : IntPtr.Zero;
            if (hwnd == IntPtr.Zero) return;
            var dtm = DataTransferManagerInterop.GetForWindow(hwnd);
            void Handler(DataTransferManager sender, DataRequestedEventArgs args)
            {
                dtm.DataRequested -= Handler;
                var request = args.Request;
                request.Data.Properties.Title = paths.Count == 1 ? System.IO.Path.GetFileName(paths[0]) : $"{paths.Count} files";
                request.Data.Properties.Description = "Shared from NotchX";
                var deferral = request.GetDeferral();
                _ = FillAsync(request, deferral);
            }
            async Task FillAsync(DataRequest request, DataRequestDeferral deferral)
            {
                try
                {
                    var items = new List<IStorageItem>();
                    foreach (var p in paths)
                    {
                        if (System.IO.File.Exists(p)) items.Add(await StorageFile.GetFileFromPathAsync(p));
                        else if (System.IO.Directory.Exists(p)) items.Add(await StorageFolder.GetFolderFromPathAsync(p));
                    }
                    request.Data.SetStorageItems(items);
                }
                catch (Exception ex) { request.FailWithDisplayText(ex.Message); }
                finally { deferral.Complete(); }
            }
            dtm.DataRequested += Handler;
            DataTransferManagerInterop.ShowShareUIForWindow(hwnd);
            // The notch sits on top of everything: once the sheet is up, get the open panel out of its way.
            var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            t.Tick += (_, _) => { t.Stop(); Notch.Shell.Collapse(); };
            t.Start();
        }
        catch (Exception ex)
        {
            Log.Info("share: " + ex.Message);
            Notch.Hub.Notify(Glyphs.Info, "Couldn't open sharing", ex.Message, Ui.Orange, IslandPriority.Low, 4, "share");
        }
    }
}
