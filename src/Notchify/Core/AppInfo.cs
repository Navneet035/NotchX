namespace Notchify.Core;

public static class AppInfo
{
    public const string Name = "NotchX";
    public const string Version = "0.4.1";
    public const string Developer = "Navneet";

    /// <summary>Set this to your fork's URL; it's used for the docs links and the HTTP User-Agent.</summary>
    public const string RepoUrl = "https://github.com/Navneet035/NotchX";

    /// <summary>The app's page in the Microsoft Store, and its rating box.</summary>
    public const string StoreId = "9N2LWTDSX986";
    public const string StoreLink = "ms-windows-store://pdp/?productid=" + StoreId;
    public const string StoreReviewLink = "ms-windows-store://review/?ProductId=" + StoreId;

    /// <summary>The app icon, for window title bars.</summary>
    public static System.Windows.Media.ImageSource? Icon
    {
        get
        {
            try { return System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/Assets/NotchX.ico")); }
            catch { return null; }
        }
    }
}
