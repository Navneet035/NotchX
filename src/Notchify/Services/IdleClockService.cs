using System.Collections.Specialized;
using System.Windows.Media;
using System.Windows.Threading;
using Notchify.Core;

namespace Notchify.Services;

/// <summary>
/// The closed notch is never an empty black bar: when nothing else is on it, it shows the time (and date).
/// As soon as music, a timer, a download or anything else appears, the clock steps aside.
/// </summary>
public sealed class IdleClockService
{
    public const string ActivityId = "clock";
    private readonly DispatcherTimer _timer = new();
    private static readonly Brush ClockBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)));

    public void Start()
    {
        _timer.Tick += (_, _) => Update();
        Notch.Hub.Activities.CollectionChanged += OnActivities;
        SettingsStore.Changed += Later;
        Update();
    }

    private void OnActivities(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Only react to other activities coming and going, never to our own.
        if (e.NewItems?.Cast<LiveActivity>().All(a => a.Id == ActivityId) == true && e.OldItems == null) return;
        if (e.OldItems?.Cast<LiveActivity>().All(a => a.Id == ActivityId) == true && e.NewItems == null) return;
        Later();
    }

    // Always queued: changing the activity list from inside its own change event throws.
    private void Later() => Ui.Dispatcher.BeginInvoke(Update, DispatcherPriority.Background);

    private void Update()
    {
        var a = SettingsStore.Current.Appearance;
        // Small status icons (Do Not Disturb, the AI chip) sit beside the clock; real activity (music, a timer,
        // a download, an agent) takes its place.
        var others = Notch.Hub.Activities.Any(x => x.Id != ActivityId && x.Priority > 5);
        if (!a.IdleClock || others)
        {
            if (Notch.Hub.Has(ActivityId)) Notch.Hub.Remove(ActivityId);
            _timer.Stop();
            return;
        }
        var now = DateTime.Now;
        var text = a.IdleClockDate ? $"{now:ddd d MMM}  ·  {now:t}" : now.ToString("t");
        Notch.Hub.Upsert(ActivityId, x =>
        {
            x.Glyph = "";
            x.Text = text;
            x.Accent = ClockBrush;
            x.Priority = -100;
            x.OpenTab = null;
            x.Detail = now.ToString("D");
        });
        // Tick right after the next minute starts.
        _timer.Interval = TimeSpan.FromSeconds(60 - now.Second + 0.2);
        _timer.Start();
    }

    private static Brush Freeze(Brush b) { b.Freeze(); return b; }
}
