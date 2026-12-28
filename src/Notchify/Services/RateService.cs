using System.Windows.Threading;
using Notchify.Core;

namespace Notchify.Services;

/// <summary>
/// "Rate NotchX": opens the Microsoft Store's own rating box, and asks once — ever — after the notch has been used
/// on seven different days. Everyone gets the same neutral question. The day count stays on this PC.
/// </summary>
public sealed class RateService
{
    public const int DaysBeforeAsking = 7;

    /// <summary>The Store only takes ratings from people who installed from it.</summary>
    public static bool CanRate => PackageInfo.IsPackaged || Paths.IsTestProfile;

    private static RateSettings S => SettingsStore.Current.Rate;
    private readonly DispatcherTimer _afterClose = new() { Interval = TimeSpan.FromSeconds(1.5) };

    public RateService() => _afterClose.Tick += (_, _) => { _afterClose.Stop(); MaybeAsk(); };

    public static void Open()
    {
        S.Asked = true; // they've been to the rating box: never ask again
        SettingsStore.Save();
        Notch.Shell.Collapse();
        Ui.OpenUrl(AppInfo.StoreReviewLink);
    }

    /// <summary>The user opened the notch: today counts as a day of use.</summary>
    public void OnOpened()
    {
        _afterClose.Stop();
        if (S.Asked || !CanRate) return;
        if (CountDay(S, DateTime.Now)) SettingsStore.Save();
    }

    /// <summary>The notch just closed: the one moment it's fine to ask.</summary>
    public void OnClosed()
    {
        if (!CanRate || S.Asked || S.DaysUsed < DaysBeforeAsking) return;
        _afterClose.Stop();
        _afterClose.Start();
    }

    private static void MaybeAsk()
    {
        // Busy, quiet or full screen: leave it for the next time the notch closes.
        if (S.Asked || Notch.Shell.IsExpanded || Notch.Hub.Current != null || Notch.Hub.QuietMode || Notch.Foreground.FullscreenActive) return;
        S.Asked = true; // shown = asked, whatever they do with it
        SettingsStore.Save();
        Notch.Hub.Show(new Island
        {
            Key = "rate",
            Glyph = Glyphs.Star,
            Title = $"Enjoying {AppInfo.Name}?",
            Message = "A quick rating helps other people find it.",
            Accent = Ui.Yellow,
            Duration = TimeSpan.FromSeconds(15),
            Actions =
            {
                new IslandAction("Not now", () => { }),
                new IslandAction("Rate", Open, true),
            },
        });
    }

    /// <summary>Count a day once. Returns true when it was a new one.</summary>
    internal static bool CountDay(RateSettings s, DateTime now)
    {
        var today = now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        if (s.LastDay == today) return false;
        s.LastDay = today;
        s.DaysUsed++;
        return true;
    }
}
