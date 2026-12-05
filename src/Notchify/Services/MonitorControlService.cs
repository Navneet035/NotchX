using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using Notchify.Core;

namespace Notchify.Services;

/// <summary>One external monitor reachable over DDC/CI, with the features it answered for.</summary>
public sealed class ExternalMonitor : ObservableObject
{
    internal IntPtr Handle;
    public string Name { get; init; } = "Monitor";
    public int Index { get; init; }

    public int? Brightness { get; internal set; }
    public int? Contrast { get; internal set; }
    public int? Volume { get; internal set; }
    public int? Input { get; internal set; }
    public int BrightnessMax { get; internal set; } = 100;
    public int ContrastMax { get; internal set; } = 100;
    public int VolumeMax { get; internal set; } = 100;

    public bool HasBrightness => Brightness.HasValue;
    public bool HasContrast => Contrast.HasValue;
    public bool HasVolume => Volume.HasValue;
    public bool HasInput => Input.HasValue;

    internal void Changed() => Raise(string.Empty);
}

/// <summary>
/// Per-monitor control for external displays over DDC/CI (the protocol monitors' own buttons use): brightness,
/// contrast, speaker volume and input source. Reads and writes are slow (tens of ms each), so they run off the UI
/// thread, and rapid slider moves are coalesced to the latest value.
/// </summary>
public sealed class MonitorControlService
{
    public const byte VcpBrightness = 0x10, VcpContrast = 0x12, VcpVolume = 0x62, VcpInput = 0x60;

    /// <summary>Common MCCS input source codes. Monitors vary; unknown codes are shown as "Input 0xNN".</summary>
    public static readonly (int Code, string Name)[] Inputs =
    {
        (0x0F, "DisplayPort 1"), (0x10, "DisplayPort 2"), (0x11, "HDMI 1"), (0x12, "HDMI 2"),
        (0x1B, "USB-C"), (0x01, "VGA"), (0x03, "DVI 1"), (0x04, "DVI 2"),
    };

    public static string InputName(int code) =>
        Inputs.FirstOrDefault(i => i.Code == code) is { Name: { } n } ? n : $"Input 0x{code:X2}";

    public ObservableCollection<ExternalMonitor> Monitors { get; } = new();
    public bool Scanning { get; private set; }
    public event Action? Updated;

    private readonly object _io = new();
    private readonly Dictionary<(ExternalMonitor, byte), int> _pending = new();
    private bool _writerRunning;

    /// <summary>Find external monitors and read their current values (background).</summary>
    public async Task RefreshAsync()
    {
        if (Scanning) return;
        Scanning = true;
        try
        {
            var found = await Task.Run(() =>
            {
                lock (_io)
                {
                    foreach (var m in Monitors) Close(m);
                    var list = new List<ExternalMonitor>();
                    var hmons = new List<IntPtr>();
                    EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref Native.RECT _, IntPtr _) => { hmons.Add(h); return true; }, IntPtr.Zero);
                    foreach (var hmon in hmons)
                    {
                        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hmon, out var count) || count == 0) continue;
                        var arr = new PHYSICAL_MONITOR[count];
                        if (!GetPhysicalMonitorsFromHMONITOR(hmon, count, arr)) continue;
                        foreach (var pm in arr)
                        {
                            var m = new ExternalMonitor { Handle = pm.hPhysicalMonitor, Name = Clean(pm.szPhysicalMonitorDescription), Index = list.Count + 1 };
                            if (Read(m.Handle, VcpBrightness, out var b, out var bm)) { m.Brightness = b; m.BrightnessMax = Math.Max(1, bm); }
                            // Laptop panels and virtual displays don't speak DDC/CI: skip anything that answers nothing.
                            if (m.Brightness == null && !Read(m.Handle, VcpInput, out _, out _)) { DestroyPhysicalMonitor(m.Handle); continue; }
                            if (Read(m.Handle, VcpContrast, out var c, out var cm)) { m.Contrast = c; m.ContrastMax = Math.Max(1, cm); }
                            if (Read(m.Handle, VcpVolume, out var v, out var vm)) { m.Volume = v; m.VolumeMax = Math.Max(1, vm); }
                            if (Read(m.Handle, VcpInput, out var i, out _)) m.Input = i & 0xFF;
                            list.Add(m);
                        }
                    }
                    return list;
                }
            });
            Monitors.Clear();
            foreach (var m in found) Monitors.Add(m);
        }
        catch (Exception ex) { Log.Info("monitor scan: " + ex.Message); }
        finally
        {
            Scanning = false;
            Updated?.Invoke();
        }
    }

    /// <summary>Set a value; rapid calls collapse to the last one per monitor and feature.</summary>
    public void Set(ExternalMonitor m, byte vcp, int value)
    {
        switch (vcp)
        {
            case VcpBrightness: m.Brightness = value; break;
            case VcpContrast: m.Contrast = value; break;
            case VcpVolume: m.Volume = value; break;
            case VcpInput: m.Input = value; break;
        }
        lock (_pending)
        {
            _pending[(m, vcp)] = value;
            if (_writerRunning) return;
            _writerRunning = true;
        }
        Task.Run(() =>
        {
            while (true)
            {
                KeyValuePair<(ExternalMonitor, byte), int> next;
                lock (_pending)
                {
                    if (_pending.Count == 0) { _writerRunning = false; return; }
                    next = _pending.First();
                    _pending.Remove(next.Key);
                }
                lock (_io)
                {
                    try { SetVCPFeature(next.Key.Item1.Handle, next.Key.Item2, (uint)next.Value); }
                    catch (Exception ex) { Log.Info("monitor set: " + ex.Message); }
                }
            }
        });
    }

    private static bool Read(IntPtr h, byte vcp, out int value, out int max)
    {
        value = max = 0;
        try
        {
            if (!GetVCPFeatureAndVCPFeatureReply(h, vcp, IntPtr.Zero, out var cur, out var mx)) return false;
            value = (int)cur; max = (int)mx;
            return true;
        }
        catch { return false; }
    }

    private static void Close(ExternalMonitor m)
    {
        try { if (m.Handle != IntPtr.Zero) DestroyPhysicalMonitor(m.Handle); } catch { }
        m.Handle = IntPtr.Zero;
    }

    private static string Clean(string name) =>
        string.IsNullOrWhiteSpace(name) || name.StartsWith("Generic", StringComparison.OrdinalIgnoreCase) ? "External monitor" : name.Trim();

    // ---- dxva2 / user32 ----
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PHYSICAL_MONITOR
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szPhysicalMonitorDescription;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref Native.RECT rect, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("dxva2.dll")] private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hmon, out uint count);
    [DllImport("dxva2.dll", CharSet = CharSet.Unicode)] private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hmon, uint count, [Out] PHYSICAL_MONITOR[] monitors);
    [DllImport("dxva2.dll")] private static extern bool DestroyPhysicalMonitor(IntPtr h);
    [DllImport("dxva2.dll")] private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr h, byte code, IntPtr type, out uint current, out uint max);
    [DllImport("dxva2.dll")] private static extern bool SetVCPFeature(IntPtr h, byte code, uint value);
}
