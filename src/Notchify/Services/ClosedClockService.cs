using System.Collections.Specialized;
using System.Windows.Media;
using System.Windows.Threading;
using Notchify.Core;

namespace Notchify.Services;

/// <summary>
/// The time on the closed notch (Settings › Appearance › Clock): off, only while nothing else is on it, or always.
/// Uses the same 12/24-hour, seconds and AM/PM settings as every other clock in NotchX.
/// </summary>
public sealed class ClosedClockService
{
    private const string ActivityId = "clock";
    // Small status chips (the AI usage chip, Do Not Disturb) sit at this priority; they don't count as "something on".
    private const int StatusPriority = 5;

    private readonly DispatcherTimer _timer = new();
    private static readonly Brush ClockBrush = Ui.Brush("#E6FFFFFF");

    public void Start()
    {
        _timer.Tick += (_, _) => Update();
        Notch.Hub.Activities.CollectionChanged += OnActivities;
        SettingsStore.Changed += Queue;
        Update();
    }

    private void OnActivities(object? sender, NotifyCollectionChangedEventArgs e)
    {
        bool OnlyClock(System.Collections.IList? items) => items == null || items.Cast<LiveActivity>().All(a => a.Id == ActivityId);
        if (OnlyClock(e.NewItems) && OnlyClock(e.OldItems)) return; // our own coming and going
        Queue();
    }

    // Queued, because the activity list can't be changed from inside its own change event.
    private void Queue() => Ui.Dispatcher.BeginInvoke(Update, DispatcherPriority.Background);

    private void Update()
    {
        _timer.Stop();
        var c = SettingsStore.Current.Clock;
        var busy = Notch.Hub.Activities.Any(a => a.Id != ActivityId && a.Priority > StatusPriority);
        if (!ShouldShow(c.ClosedNotch, busy))
        {
            Notch.Hub.Remove(ActivityId);
            return;
        }

        var now = DateTime.Now;
        Notch.Hub.Upsert(ActivityId, a =>
        {
            a.Glyph = "";
            a.Text = c.ClosedNotchDate ? $"{now:ddd d MMM}  {ClockFormat.Time(now)}" : ClockFormat.Time(now);
            a.Detail = now.ToString("D");
            a.Accent = ClockBrush;
            a.Priority = -100; // after everything else
        });

        // Tick just after the second or minute turns over.
        var untilNext = c.ShowSeconds ? 1000 - now.Millisecond : 60_000 - (now.Second * 1000 + now.Millisecond);
        _timer.Interval = TimeSpan.FromMilliseconds(untilNext + 20);
        _timer.Start();
    }

    internal static bool ShouldShow(string mode, bool busy) => mode switch
    {
        "Always" => true,
        "Idle" => !busy,
        _ => false,
    };
}
