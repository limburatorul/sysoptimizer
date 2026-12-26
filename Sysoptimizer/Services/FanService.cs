using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using LibreHardwareMonitor.Hardware;

namespace Sysoptimizer.Services;

// --- What the user sets up, saved as fans.json next to the history ---

/// <summary>A point of a graph curve: at this temperature, the fans run this fast.</summary>
public sealed record FanPoint(double TempC, double Percent);

/// <summary>
/// A curve turns temperatures into a fan speed. "graph": one sensor through points joined by straight lines.
/// "linear": a straight line from (LowTemp, LowPercent) to (HighTemp, HighPercent). "trigger": LowPercent until the
/// sensor reaches HighTemp, HighPercent until it falls back to LowTemp. "target": speeds up while the sensor is over
/// TargetTemp and slows down once it's under it, between LowPercent and HighPercent. "auto": speeds up while the
/// sensor is over HighTemp (load), slows down while it's under LowTemp (idle) and holds in between, so it finds the
/// slowest speed that keeps it there. "sync": another fan's speed, plus an offset. "mix": other curves combined
/// (the highest, lowest or average). "flat": one speed.
/// </summary>
public sealed class FanCurve
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Curve";
    public string Kind { get; set; } = "graph";
    /// <summary>The temperature sensor's LibreHardwareMonitor identifier, "/amdcpu/0/temperature/2".</summary>
    public string? Sensor { get; set; }
    public List<FanPoint> Points { get; set; } = new() { new(30, 20), new(50, 35), new(70, 65), new(85, 100) };
    /// <summary>The temperature has to move this far before the speed follows: no hunting around a point.</summary>
    public double HysteresisC { get; set; } = 2;
    /// <summary>Seconds to go from 0 to 100%: a short spike doesn't spin the fans up and down.</summary>
    public double ResponseSeconds { get; set; } = 3;
    public double FlatPercent { get; set; } = 50;
    public double LowTemp { get; set; } = 45;
    public double HighTemp { get; set; } = 75;
    public double LowPercent { get; set; } = 30;
    public double HighPercent { get; set; } = 100;
    public double TargetTemp { get; set; } = 65;
    /// <summary>"target": how fast it changes the speed, in % a second.</summary>
    public double TargetStep { get; set; } = 2;
    /// <summary>"sync": the fan control it copies, and what it adds (or takes away, below 0).</summary>
    public string? SyncControl { get; set; }
    public double SyncOffset { get; set; }
    public string MixFunction { get; set; } = "max";
    public List<Guid> MixOf { get; set; } = new();
}

/// <summary>What one fan header (or the graphics card's fan) does.</summary>
public sealed class FanAssignment
{
    /// <summary>"bios": the board's own control, untouched. "fixed": Percent. "curve": the curve's speed.</summary>
    public string Mode { get; set; } = "bios";
    public double Percent { get; set; } = 50;
    public Guid? Curve { get; set; }
    /// <summary>The slowest it may go while it runs: below this a fan may stall.</summary>
    public double MinPercent { get; set; }
    /// <summary>Below this the fan stops altogether (0 = never stops), as zero-RPM modes do.</summary>
    public double StopBelowPercent { get; set; }
    /// <summary>Starting from a stop it gets at least this for 2 s, so it spins up (0 = no kick).</summary>
    public double StartPercent { get; set; }
    /// <summary>The most its speed may change in a second (0 = at once), so it ramps instead of jumping.</summary>
    public double StepPercent { get; set; }
    /// <summary>Speeds between these two are skipped, to the nearer edge: where it rattles or hums (both 0 = none).</summary>
    public double AvoidFrom { get; set; }
    public double AvoidTo { get; set; }
    public string? Name { get; set; }
    /// <summary>Left off the page (an empty header, a pump that reads no speed); what it does doesn't change.</summary>
    public bool Hidden { get; set; }
}

public sealed class FanProfile
{
    public string Name { get; set; } = "Default";
    public List<FanCurve> Curves { get; set; } = new();
    /// <summary>By the control's identifier, "/lpc/nct6798d/0/control/1".</summary>
    public Dictionary<string, FanAssignment> Controls { get; set; } = new();
}

public sealed class FanSettings
{
    /// <summary>Off: every fan is the board's and the card's, as if Sysoptimizer weren't there.</summary>
    public bool Enabled { get; set; }
    public string Active { get; set; } = "Default";
    /// <summary>A temperature shown as a number in the tray, in TrayColor ("#RRGGBB"; null: black or white, as the taskbar).</summary>
    public string? TraySensor { get; set; }
    public string? TrayColor { get; set; }
    public List<FanProfile> Profiles { get; set; } = new() { new() };
    /// <summary>While one of these apps runs, its fan profile and power plan are on; the ones from before come back when it closes.</summary>
    public List<AppRule> AppRules { get; set; } = new();
    /// <summary>Each fan's measured speed at 0, 10 … 100%: [percent, RPM] pairs, by the control's identifier. The hardware's, not a profile's.</summary>
    public Dictionary<string, List<double[]>> Calibrations { get; set; } = new();
    /// <summary>Temperatures made from others, which curves follow like any sensor. Every profile's; one may use another.</summary>
    public List<CustomSensor> CustomSensors { get; set; } = new();

    [JsonIgnore] public FanProfile Profile => Profiles.FirstOrDefault(p => p.Name == Active) ?? Profiles[0];

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string File => Path.Combine(Path.GetDirectoryName(HistoryStore.Folder)!, "fans.json");

    public static FanSettings Load()
    {
        try
        {
            if (System.IO.File.Exists(File) && JsonSerializer.Deserialize<FanSettings>(System.IO.File.ReadAllText(File), Json) is { Profiles.Count: > 0 } saved) return saved;
        }
        catch (Exception ex) when (ex is JsonException or IOException) { AppLog.Write($"Fans: settings unreadable, starting fresh — {ex.Message}"); }
        return new FanSettings();
    }

    public void Save() => System.IO.File.WriteAllText(File, JsonSerializer.Serialize(this, Json));

    public FanSettings Clone() => JsonSerializer.Deserialize<FanSettings>(JsonSerializer.Serialize(this, Json), Json)!;
}

/// <summary>
/// A temperature made from others, as FanControl's custom sensors. "offset": Source plus Offset. "average": Source
/// averaged over the last Seconds. "mix": Sources combined by MixFunction (max, min, average or sum). "file": a number
/// read from FilePath each second, written there by another program. Curves pick it by Key.
/// </summary>
public sealed class CustomSensor
{
    public const string Prefix = "custom/";
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Custom sensor";
    public string Kind { get; set; } = "offset";
    public string? Source { get; set; }
    public double Offset { get; set; }
    public double Seconds { get; set; } = 10;
    public List<string> Sources { get; set; } = new();
    public string MixFunction { get; set; } = "max";
    public string? FilePath { get; set; }
    [JsonIgnore] public string Key => Prefix + Id;
}

/// <summary>An app (its exe's name, without ".exe") and what it switches to; null leaves that as it is.</summary>
public sealed class AppRule
{
    public string App { get; set; } = "";
    public string? FanProfile { get; set; }
    public Guid? PowerPlan { get; set; }
    public string? PowerPlanName { get; set; } // to show it, and to say which one is missing on another PC
}

// --- The arithmetic, kept apart so the self-tests can check it ---

public static class FanMath
{
    /// <summary>The speed at a temperature: straight lines between the points, flat beyond the first and the last.</summary>
    public static double Graph(IReadOnlyList<FanPoint> points, double tempC)
    {
        if (points.Count == 0) return 100;
        var sorted = points.OrderBy(p => p.TempC).ToList();
        if (tempC <= sorted[0].TempC) return sorted[0].Percent;
        if (tempC >= sorted[^1].TempC) return sorted[^1].Percent;
        for (int i = 1; i < sorted.Count; i++)
            if (tempC <= sorted[i].TempC)
            {
                var (a, b) = (sorted[i - 1], sorted[i]);
                return b.TempC == a.TempC ? b.Percent : a.Percent + (b.Percent - a.Percent) * (tempC - a.TempC) / (b.TempC - a.TempC);
            }
        return sorted[^1].Percent;
    }

    /// <summary>The temperature the curve goes by: it follows the sensor only once it has moved by the hysteresis.</summary>
    public static double Hysteresis(double? heldC, double nowC, double hysteresisC) =>
        heldC is { } held && Math.Abs(nowC - held) < hysteresisC ? held : nowC;

    /// <summary>One step toward the target, no faster than 0 to 100% in the response time.</summary>
    public static double Approach(double? current, double target, double responseSeconds, double elapsedSeconds)
    {
        if (current is not { } now || responseSeconds <= 0) return target;
        double step = 100 / responseSeconds * elapsedSeconds;
        return target > now ? Math.Min(target, now + step) : Math.Max(target, now - step);
    }

    /// <summary>A trigger's state: on from the load temperature up, off from the idle one down, as it was in between.</summary>
    public static bool Trigger(bool wasOn, double tempC, double idleC, double loadC) => tempC >= loadC || (wasOn && tempC > idleC);

    /// <summary>One step of a target: faster while over the target, slower once under it by the hysteresis, held in between.</summary>
    public static double Target(double current, double tempC, double targetC, double hysteresisC, double step, double min, double max) =>
        Math.Clamp(tempC > targetC ? current + step : tempC < targetC - hysteresisC ? current - step : current, Math.Min(min, max), Math.Max(min, max));

    public static double Mix(string function, IReadOnlyCollection<double> values) => values.Count == 0 ? 100 : function switch
    {
        "min" => values.Min(),
        "average" => values.Average(),
        "sum" => values.Sum(),
        _ => values.Max(),
    };

    /// <summary>One step of an auto curve: faster over the load temperature, slower under the idle one, held in between.</summary>
    public static double Auto(double current, double tempC, double idleC, double loadC, double step, double min, double max) =>
        Target(current, tempC, loadC, Math.Max(0, loadC - idleC), step, min, max);

    /// <summary>Adds a reading and gives the average of those in the last seconds (the newest always counts).</summary>
    public static double TimeAverage(Queue<(DateTime At, double Value)> samples, DateTime now, double value, double seconds)
    {
        samples.Enqueue((now, value));
        while (samples.Count > 1 && (now - samples.Peek().At).TotalSeconds > seconds) samples.Dequeue();
        return samples.Average(s => s.Value);
    }

    /// <summary>A temperature written as text by another program: a number, "." for decimals; anything else isn't one.</summary>
    public static double? ParseReading(string text) =>
        double.TryParse(text.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) && v is > -50 and < 250 ? v : null;

    /// <summary>
    /// A file another program keeps a temperature in. Unreadable now (being written, gone) counts as no reading, and so does
    /// one not written for a minute: its program has stopped, and the fans would follow its last number forever.
    /// </summary>
    public static double? ReadFile(string? path, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return nowUtc - File.GetLastWriteTimeUtc(path) > TimeSpan.FromMinutes(1) ? null : ParseReading(File.ReadAllText(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>
    /// Works the custom sensors out and adds their readings to the temperatures, whatever their order: one that uses another
    /// has that one worked out first. A missing source, or a loop of them, leaves a sensor out.
    /// </summary>
    public static void AddCustom(IReadOnlyList<CustomSensor> sensors, Dictionary<string, double> temps, Func<CustomSensor, double, double> average, Func<string?, double?> file)
    {
        var waiting = sensors.DistinctBy(s => s.Key).ToDictionary(s => s.Key);
        double? Read(string? id)
        {
            if (id == null) return null;
            if (temps.TryGetValue(id, out var known)) return known;
            if (!waiting.Remove(id, out var custom)) return null; // gone, or being worked out already: a loop
            double? value = custom.Kind switch
            {
                "offset" => Read(custom.Source) + custom.Offset,
                "average" => Read(custom.Source) is { } v ? average(custom, v) : null,
                "mix" => custom.Sources.Select(Read).OfType<double>().ToList() is { Count: > 0 } values ? Mix(custom.MixFunction, values) : null,
                "file" => file(custom.FilePath),
                _ => null,
            };
            if (value is { } c) temps[id] = c;
            return value;
        }
        foreach (var sensor in sensors) Read(sensor.Key);
    }

    /// <summary>A fan's speed from its curve's: stopped below the stop line, never slower than its minimum while it runs.</summary>
    public static double Shape(double percent, double minPercent, double stopBelowPercent) =>
        Math.Clamp(stopBelowPercent > 0 && percent < stopBelowPercent ? 0 : Math.Max(percent, minPercent), 0, 100);

    /// <summary>A speed inside the band to skip goes to its nearer edge (the lower one on a tie).</summary>
    public static double Avoid(double percent, double from, double to) =>
        to > from && percent > from && percent < to ? (percent - from <= to - percent ? from : to) : percent;

    /// <summary>At most step percent a second toward the target, from where it was (unknown, or 0 step: straight there).</summary>
    public static double Step(double? from, double target, double stepPerSecond, double seconds) =>
        from is not { } f || stepPerSecond <= 0 ? target : f + Math.Clamp(target - f, -stepPerSecond * seconds, stepPerSecond * seconds);

    /// <summary>The control reads something else than what it was set to: the board is running the fan again.</summary>
    public static bool TakenBack(double set, float? reads) => reads is { } now && Math.Abs(now - set) > 2;

    /// <summary>The speed to set, a hair off when it's the one set last: LibreHardwareMonitor doesn't write the same value twice.</summary>
    public static float Fresh(float set, float lastSet) => set != lastSet ? set : set < 50 ? set + 0.01f : set - 0.01f;

    /// <summary>The lowest speed at which a calibrated fan turned (over 100 RPM), or null when it never did.</summary>
    public static double? SpinsFrom(IEnumerable<double[]> calibration) =>
        calibration.Where(p => p[1] > 100).Select(p => (double?)p[0]).Min();
}

public static class HardwareReading
{
    /// <summary>
    /// Reads the hardware without keeping its past: LibreHardwareMonitor holds a day of every sensor's values, which nothing
    /// here uses and which grew the app by tens of MB a day. Set on each read, as some sensors only appear later.
    /// </summary>
    public static void ReadNow(this IHardware hardware)
    {
        hardware.Update();
        foreach (var sensor in hardware.Sensors) sensor.ValuesTimeWindow = TimeSpan.Zero;
    }
}

// --- What is read, for the page ---

public sealed record FanSensor(string Id, string Name, string Group, double Value);

/// <param name="Rpm">The fan header's speed reading, when the board pairs one with it (NaN otherwise).</param>
/// <param name="Percent">What the control is set to now (the board's own setting in "bios").</param>
public sealed record FanControlState(string Id, string Name, string Group, double Rpm, double Percent);

/// <param name="Curves">Each curve's speed now, by its id.</param>
public sealed record FanSnapshot(List<FanControlState> Controls, List<FanSensor> Temperatures, Dictionary<Guid, double> Curves, string? Error);

/// <summary>
/// Sysoptimizer's fan control, in the spirit of FanControl (none of its code): LibreHardwareMonitor reads the
/// temperatures and drives the board's Super I/O fan headers and the graphics card's fan, once a second, on a
/// thread of its own. While it's off, or once it stops, every fan goes back to the board's and the card's own
/// control (SetDefault) — the one thing that must never be skipped.
/// </summary>
public sealed class FanService : IDisposable
{
    private readonly Computer _computer = new() { IsCpuEnabled = true, IsGpuEnabled = true, IsMotherboardEnabled = true, IsControllerEnabled = true, IsStorageEnabled = true };
    private readonly Thread _thread;
    private readonly HashSet<ISensor> _driven = new(); // the controls set by software, to hand back
    private readonly Dictionary<Guid, double> _held = new(), _output = new();
    private readonly Dictionary<string, double> _lastSet = new(), _stepped = new();
    private readonly Dictionary<string, DateTime> _kickUntil = new();
    private readonly Dictionary<Guid, Queue<(DateTime, double)>> _averages = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, double> _override = new();

    /// <summary>Holds one fan at a speed, past its profile and every limit, while it's calibrated; null lets it go.</summary>
    public void Override(string id, double? percent)
    {
        if (percent is { } p) _override[id] = p; else _override.TryRemove(id, out _);
    }
    private volatile FanSettings _settings;
    private volatile bool _stop;
    private volatile FanSnapshot? _latest;
    private DateTime _lastTick = DateTime.UtcNow;
    private readonly object _gate = new();
    private AmdFan? _amd;
    /// <summary>Its fan goes through ADLX: LibreHardwareMonitor's setting is ignored on Radeon RX 7000 and 9000.</summary>
    private bool ByAdlx(ISensor control) => _amd != null && control.Identifier.ToString().StartsWith("/gpu-amd/0/");

    public FanService(FanSettings settings)
    {
        _settings = settings.Clone();
        _thread = new Thread(Run) { IsBackground = true, Name = "Fans", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>The newest reading, or null until the hardware is open (a second or two).</summary>
    public FanSnapshot? Latest => _latest;

    /// <summary>Takes a copy of the settings: the next tick goes by them.</summary>
    public void Use(FanSettings settings) => _settings = settings.Clone();

    private void Run()
    {
        try { _computer.Open(); }
        catch (Exception ex)
        {
            _latest = new FanSnapshot(new(), new(), new(), $"couldn't open the sensors — {ex.Message}");
            AppLog.Write($"Fans: {ex}");
            return;
        }
        if (_computer.Hardware.Any(h => h.HardwareType == HardwareType.GpuAmd)) _amd = AmdFan.Open();
        while (!_stop)
        {
            try { lock (_gate) if (!_stop) Tick(); }
            catch (Exception ex) // a sensor that throws must not leave the fans where they were: hand them back
            {
                AppLog.Write($"Fans: {ex}");
                lock (_gate) HandBack();
                _latest = (_latest ?? new FanSnapshot(new(), new(), new(), null)) with { Error = ex.Message };
            }
            Thread.Sleep(1000);
        }
    }

    private void Tick()
    {
        var now = DateTime.UtcNow;
        double elapsed = Math.Clamp((now - _lastTick).TotalSeconds, 0.1, 5);
        _lastTick = now;

        var temperatures = new List<FanSensor>();
        var controls = new List<(ISensor Control, ISensor? Fan, string Group)>();
        void Walk(IHardware hardware, string group)
        {
            hardware.ReadNow();
            foreach (var s in hardware.Sensors)
            {
                if (s.SensorType == SensorType.Temperature && s.Value is { } t && t > 0 && t < 150 && !s.Name.Contains("Warning") && !s.Name.Contains("Critical"))
                    temperatures.Add(new FanSensor(s.Identifier.ToString(), s.Name, group, t));
                if (s.SensorType == SensorType.Control && s.Control != null)
                    controls.Add((s, hardware.Sensors.FirstOrDefault(f => f.SensorType == SensorType.Fan && f.Index == s.Index), group));
            }
            foreach (var sub in hardware.SubHardware) Walk(sub, hardware.HardwareType == HardwareType.Motherboard ? hardware.Name : group);
        }
        // A card whose driver has changed isn't touched again: its temperature is missing, so the curves on it give 100%.
        foreach (var hardware in _computer.Hardware) if (!GpuWatch.Lost(hardware.Identifier)) Walk(hardware, hardware.Name);

        var settings = _settings;
        var profile = settings.Profile;
        var temps = temperatures.ToDictionary(t => t.Id, t => t.Value);
        FanMath.AddCustom(settings.CustomSensors, temps,
            (custom, value) => FanMath.TimeAverage(_averages.TryGetValue(custom.Id, out var q) ? q : _averages[custom.Id] = new(), now, value, custom.Seconds),
            path => FanMath.ReadFile(path, now));
        foreach (var custom in settings.CustomSensors)
            if (temps.TryGetValue(custom.Key, out var c)) temperatures.Add(new FanSensor(custom.Key, custom.Name, "Custom", c));

        var speeds = controls.Where(c => c.Control.Value != null).ToDictionary(c => c.Control.Identifier.ToString(), c => (double)c.Control.Value!.Value);
        // Each curve once per tick, mixes after what they mix; a loop of mixes reads as 100%.
        var done = new Dictionary<Guid, double>();
        double Curve(FanCurve curve, int depth)
        {
            if (done.TryGetValue(curve.Id, out var known)) return known;
            // A sensor that's gone (unplugged, renamed) runs the fans flat out rather than leaving them idle.
            double? temp = curve.Sensor != null && temps.TryGetValue(curve.Sensor, out var sensed) ? sensed : null;
            double t = temp ?? 0;
            double previous = _output.TryGetValue(curve.Id, out var o) ? o : double.NaN;
            double target = depth > 8 ? 100 : curve.Kind switch
            {
                "flat" => curve.FlatPercent,
                "sync" => curve.SyncControl != null && speeds.TryGetValue(curve.SyncControl, out var other) ? Math.Clamp(other + curve.SyncOffset, 0, 100) : 100,
                _ when temp == null => 100,
                "linear" => FanMath.Graph(new[] { new FanPoint(curve.LowTemp, curve.LowPercent), new FanPoint(curve.HighTemp, curve.HighPercent) },
                                          _held[curve.Id] = FanMath.Hysteresis(_held.TryGetValue(curve.Id, out var lh) ? lh : null, t, curve.HysteresisC)),
                "trigger" => FanMath.Trigger(previous == curve.HighPercent, t, curve.LowTemp, curve.HighTemp) ? curve.HighPercent : curve.LowPercent,
                "target" => FanMath.Target(double.IsNaN(previous) ? curve.LowPercent : previous, t, curve.TargetTemp, curve.HysteresisC, curve.TargetStep * elapsed, curve.LowPercent, curve.HighPercent),
                "auto" => FanMath.Auto(double.IsNaN(previous) ? curve.LowPercent : previous, t, curve.LowTemp, curve.HighTemp, curve.TargetStep * elapsed, curve.LowPercent, curve.HighPercent),
                "mix" => FanMath.Mix(curve.MixFunction, curve.MixOf.Select(id => profile.Curves.FirstOrDefault(c => c.Id == id))
                                                      .Where(c => c != null).Select(c => Curve(c!, depth + 1)).ToList()),
                _ => FanMath.Graph(curve.Points, _held[curve.Id] = FanMath.Hysteresis(_held.TryGetValue(curve.Id, out var h) ? h : null, t, curve.HysteresisC)),
            };
            double value = curve.Kind is "graph" or "linear" ? FanMath.Approach(double.IsNaN(previous) ? null : previous, target, curve.ResponseSeconds, elapsed) : target;
            _output[curve.Id] = value;
            return done[curve.Id] = value;
        }
        foreach (var curve in profile.Curves) Curve(curve, 0);

        var states = new List<FanControlState>();
        foreach (var (control, fan, group) in controls)
        {
            string id = control.Identifier.ToString();
            var assignment = settings.Enabled && profile.Controls.TryGetValue(id, out var a) ? a : null;
            bool held = _override.TryGetValue(id, out double heldAt);
            double? wanted = held ? heldAt : assignment?.Mode switch
            {
                "fixed" => assignment.Percent,
                "curve" when assignment.Curve is { } cid && done.TryGetValue(cid, out var v) => v,
                "curve" => 100, // its curve was deleted: safe, not silent
                _ => null,
            };
            if (wanted is { } w)
            {
                double set = held ? w : Shaped(id, w, assignment!, now, elapsed);
                // Every change, every 10 s, and as soon as the board has taken the fan back (some do, seconds after each write).
                if (ByAdlx(control))
                {
                    _amd!.Set(set); // the driver keeps it: no need to write it again
                    _lastSet[id] = set;
                    _driven.Add(control);
                }
                else if (!_lastSet.TryGetValue(id, out var last) || Math.Abs(last - set) >= 0.5 || FanMath.TakenBack(last, control.Value) || now.Second % 10 == 0)
                {
                    control.Control!.SetSoftware(FanMath.Fresh((float)set, control.Control.SoftwareValue));
                    _lastSet[id] = set;
                    _driven.Add(control);
                }
            }
            else if (_driven.Remove(control))
            {
                if (ByAdlx(control)) _amd!.HandBack(); else control.Control!.SetDefault();
                _lastSet.Remove(id);
            }
            states.Add(new FanControlState(id, control.Name.Replace("#", "").Replace("  ", " "), group,
                fan?.Value is { } rpm ? rpm : double.NaN, control.Value is { } pct ? pct : double.NaN));
        }
        _latest = new FanSnapshot(states, temperatures, done, null);
    }

    /// <summary>The curve's speed made the fan's: ramped, kept between its limits, off the band it hums in, kicked when it starts.</summary>
    private double Shaped(string id, double wanted, FanAssignment a, DateTime now, double elapsed)
    {
        double ramped = _stepped[id] = FanMath.Step(_stepped.TryGetValue(id, out var was) ? was : null, wanted, a.StepPercent, elapsed);
        double set = FanMath.Avoid(FanMath.Shape(ramped, a.MinPercent, a.StopBelowPercent), a.AvoidFrom, a.AvoidTo);
        bool wasStopped = !_lastSet.TryGetValue(id, out var last) || last <= 0;
        if (a.StartPercent > 0 && set > 0 && set < a.StartPercent && wasStopped && !_kickUntil.ContainsKey(id)) _kickUntil[id] = now.AddSeconds(2);
        if (_kickUntil.TryGetValue(id, out var until))
        {
            if (now < until && set > 0) return Math.Max(set, a.StartPercent);
            if (set <= 0 || now >= until) _kickUntil.Remove(id);
        }
        return set;
    }

    /// <summary>Every control Sysoptimizer set goes back to the board's and the card's own control.</summary>
    private void HandBack()
    {
        foreach (var control in _driven.Where(c => !GpuWatch.Lost(c.Identifier))) // a lost card's own curve comes back from AmdFan's file, on the next start
            try { if (ByAdlx(control)) _amd!.HandBack(); else control.Control?.SetDefault(); }
            catch (Exception ex) { AppLog.Write($"Fans: couldn't hand {control.Name} back — {ex.Message}"); }
        _driven.Clear();
        _lastSet.Clear();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_stop) return; // the window's Closed and the app's Exit both end it
            _stop = true;
            HandBack();
            if (GpuWatch.Gone) return; // closing calls the old driver's library too; the process is about to end
            _amd?.Dispose();
            _computer.Close();
        }
    }
}

/// <summary>
/// Notices the graphics driver being replaced: Windows takes the card away and brings it back. A driver's library called
/// after that reads memory that isn't there any more, which ends the process and can't be caught (AMD's, 19 November and
/// 17 December 2026, both while its driver was installing). So from then on nothing here calls it, and once the card
/// has been back for a minute, Sysoptimizer starts again with the new driver.
/// </summary>
internal static unsafe class GpuWatch
{
    private static readonly Guid DisplayAdapters = new("5b45201d-f2f2-4f3b-85bb-30ff1f953599"); // GUID_DEVINTERFACE_DISPLAY_ADAPTER
    private static volatile bool _gone;
    private static int _change;
    private static Action? _back;

    /// <summary>A graphics card left since Sysoptimizer started: its libraries must not be called again.</summary>
    public static bool Gone => _gone;

    /// <summary>True for a graphics card's hardware, sensor or control once a card has left.</summary>
    public static bool Lost(Identifier id) => _gone && id.ToString().StartsWith("/gpu");

    /// <param name="back">Called once, on a background thread, when the card has been back for a minute.</param>
    public static void Start(Action back)
    {
        _back = back;
        byte* filter = stackalloc byte[416]; // CM_NOTIFY_FILTER: size, flags, type (0: a device interface), reserved, the interface's class
        new Span<byte>(filter, 416).Clear();
        *(int*)filter = 416;
        *(Guid*)(filter + 16) = DisplayAdapters;
        int error = CM_Register_Notification(filter, 0, &Changed, out _); // for the process' whole life
        if (error != 0) AppLog.Write($"Graphics driver changes won't be noticed (error {error})");
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvStdcall) })]
    private static int Changed(nint notification, nint context, int action, byte* data, int size)
    {
        // CM_NOTIFY_EVENT_DATA: type, reserved, the class, then the device's path. Virtual displays (remote desktops) come and go: only real cards count.
        On(action, new string((char*)(data + 24)));
        return 0;
    }

    /// <summary>Action 0: a card arrived; 1: it left.</summary>
    internal static void On(int action, string device, int settleMs = 60_000)
    {
        if (action is not (0 or 1) || !device.Contains("PCI#", StringComparison.OrdinalIgnoreCase)) return;
        if (action == 1 && !_gone)
        {
            _gone = true;
            Task.Run(() => AppLog.Write("The graphics card left (its driver is changing?): not reading it until Sysoptimizer starts again"));
        }
        int change = Interlocked.Increment(ref _change); // an installer may do this more than once: the last one counts
        if (action == 0 && _gone) Task.Delay(settleMs).ContinueWith(_ => { if (change == Volatile.Read(ref _change)) _back?.Invoke(); });
    }

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Register_Notification(byte* filter, nint context, delegate* unmanaged[Stdcall]<nint, nint, int, byte*, int, int> callback, out nint notification);
}

/// <summary>
/// The fan of an AMD Radeon RX 7000 or 9000 through ADLX (amdadlx64.dll, installed with the driver; the SDK is
/// MIT): LibreHardwareMonitor's setting is ignored on these cards. The card only takes a fan curve, so a speed is
/// written as a curve flat at that speed. The curve and Zero RPM as they were go to a file before the first
/// change and come back on HandBack, or on the next start after a crash: the driver keeps them across restarts.
/// Called from the fan thread only. ADLX is C interfaces: a pointer to a table of function pointers.
/// </summary>
internal sealed unsafe class AmdFan : IDisposable
{
    private record struct Range(int Min, int Max, int Step);
    private sealed record Backup(int[] Speeds, int[] Temps, bool ZeroRpm);

    private static readonly string BackupFile = Path.Combine(Path.GetDirectoryName(HistoryStore.Folder)!, "amd-fan-backup.json");
    private readonly nint _lib, _gpu, _tuning;
    private readonly Range _speed;
    private readonly bool _zeroRpmSupported;
    private int? _set;

    private static void** Vtbl(nint obj) => *(void***)obj;
    private static int Check(int result, string what) => result == 0 ? 0 : throw new InvalidOperationException($"ADLX {what} failed ({result})");
    private static void Release(nint obj) { if (obj != 0) ((delegate* unmanaged<nint, long>)Vtbl(obj)[1])(obj); }

    /// <summary>The first AMD card whose fan ADLX lets software tune, or null (no AMD driver, an older card).</summary>
    public static AmdFan? Open()
    {
        if (!NativeLibrary.TryLoad("amdadlx64.dll", out var lib)) return null;
        try { return new AmdFan(lib); }
        catch (Exception ex) when (ex is InvalidOperationException or EntryPointNotFoundException)
        {
            AppLog.Write($"Fans: AMD card fan not available — {ex.Message}");
            ((delegate* unmanaged[Cdecl]<int>)NativeLibrary.GetExport(lib, "ADLXTerminate"))();
            NativeLibrary.Free(lib);
            return null;
        }
    }

    private AmdFan(nint lib)
    {
        _lib = lib;
        ulong version;
        Check(((delegate* unmanaged[Cdecl]<ulong*, int>)NativeLibrary.GetExport(lib, "ADLXQueryFullVersion"))(&version), "version");
        nint system;
        Check(((delegate* unmanaged[Cdecl]<ulong, nint*, int>)NativeLibrary.GetExport(lib, "ADLXInitialize"))(version, &system), "start");
        nint list, services;
        Check(((delegate* unmanaged<nint, nint*, int>)Vtbl(system)[1])(system, &list), "GPU list"); // GetGPUs
        Check(((delegate* unmanaged<nint, nint*, int>)Vtbl(system)[8])(system, &services), "tuning"); // GetGPUTuningServices
        try
        {
            uint count = ((delegate* unmanaged<nint, uint>)Vtbl(list)[3])(list); // Size
            for (uint i = 0; i < count && _tuning == 0; i++)
            {
                nint gpu;
                if (((delegate* unmanaged<nint, uint, nint*, int>)Vtbl(list)[11])(list, i, &gpu) != 0) continue; // At_GPUList
                byte supported = 0;
                nint tuning = 0;
                if (((delegate* unmanaged<nint, nint, byte*, int>)Vtbl(services)[10])(services, gpu, &supported) == 0 && supported != 0 // IsSupportedManualFanTuning
                    && ((delegate* unmanaged<nint, nint, nint*, int>)Vtbl(services)[16])(services, gpu, &tuning) == 0) // GetManualFanTuning
                {
                    (_gpu, _tuning) = (gpu, tuning);
                }
                else Release(gpu);
            }
        }
        finally { Release(list); Release(services); }
        if (_tuning == 0) throw new InvalidOperationException("no card lets software tune its fan");
        Range speed, temp;
        Check(((delegate* unmanaged<nint, Range*, Range*, int>)Vtbl(_tuning)[3])(_tuning, &speed, &temp), "ranges"); // GetFanTuningRanges
        _speed = speed;
        byte zero = 0;
        _zeroRpmSupported = ((delegate* unmanaged<nint, byte*, int>)Vtbl(_tuning)[8])(_tuning, &zero) == 0 && zero != 0; // IsSupportedZeroRPM
        if (File.Exists(BackupFile)) HandBack(); // the last run ended without handing the card back
    }

    /// <summary>The curve's points: (speed, temperature) for each, in the card's order.</summary>
    private List<(int Speed, int Temp)> States(out nint list)
    {
        nint l;
        Check(((delegate* unmanaged<nint, nint*, int>)Vtbl(_tuning)[4])(_tuning, &l), "fan curve"); // GetFanTuningStates
        list = l;
        var states = new List<(int, int)>();
        uint count = ((delegate* unmanaged<nint, uint>)Vtbl(l)[3])(l);
        for (uint i = 0; i < count; i++)
        {
            nint state;
            Check(((delegate* unmanaged<nint, uint, nint*, int>)Vtbl(l)[11])(l, i, &state), "fan point");
            int speed, temp;
            ((delegate* unmanaged<nint, int*, int>)Vtbl(state)[3])(state, &speed); // GetFanSpeed
            ((delegate* unmanaged<nint, int*, int>)Vtbl(state)[5])(state, &temp); // GetTemperature
            Release(state);
            states.Add((speed, temp));
        }
        return states;
    }

    private bool ZeroRpm()
    {
        byte on = 0;
        if (_zeroRpmSupported) ((delegate* unmanaged<nint, byte*, int>)Vtbl(_tuning)[9])(_tuning, &on); // GetZeroRPMState
        return on != 0;
    }

    private void Write(IReadOnlyList<int> speeds, IReadOnlyList<int>? temps, bool zeroRpm)
    {
        States(out var list);
        try
        {
            uint count = ((delegate* unmanaged<nint, uint>)Vtbl(list)[3])(list);
            for (uint i = 0; i < count && i < speeds.Count; i++)
            {
                nint state;
                Check(((delegate* unmanaged<nint, uint, nint*, int>)Vtbl(list)[11])(list, i, &state), "fan point");
                ((delegate* unmanaged<nint, int, int>)Vtbl(state)[4])(state, speeds[(int)i]); // SetFanSpeed
                if (temps != null) ((delegate* unmanaged<nint, int, int>)Vtbl(state)[6])(state, temps[(int)i]); // SetTemperature
                Release(state);
            }
            // Zero RPM first: with it on, the card stops the fan below its own threshold whatever the curve says.
            if (_zeroRpmSupported) ((delegate* unmanaged<nint, byte, int>)Vtbl(_tuning)[10])(_tuning, zeroRpm ? (byte)1 : (byte)0);
            int bad;
            Check(((delegate* unmanaged<nint, nint, int*, int>)Vtbl(_tuning)[6])(_tuning, list, &bad), $"fan curve check (point {bad})"); // IsValidFanTuningStates
            Check(((delegate* unmanaged<nint, nint, int>)Vtbl(_tuning)[7])(_tuning, list), "fan curve"); // SetFanTuningStates
        }
        finally { Release(list); }
    }

    /// <summary>The fan at this speed, as near as the card allows (its range is often 15 or 20% and up).</summary>
    public void Set(double percent)
    {
        int speed = (int)Math.Round(Math.Clamp(percent, _speed.Min, _speed.Max));
        if (_set == speed) return;
        if (!File.Exists(BackupFile))
        {
            var before = States(out var list);
            Release(list);
            File.WriteAllText(BackupFile, JsonSerializer.Serialize(new Backup(before.Select(s => s.Speed).ToArray(), before.Select(s => s.Temp).ToArray(), ZeroRpm())));
        }
        int points = States(out var l).Count;
        Release(l);
        Write(Enumerable.Repeat(speed, points).ToList(), null, zeroRpm: false);
        _set = speed;
    }

    /// <summary>The card's curve and Zero RPM as they were before Sysoptimizer changed them.</summary>
    public void HandBack()
    {
        _set = null;
        if (!File.Exists(BackupFile)) return;
        var backup = JsonSerializer.Deserialize<Backup>(File.ReadAllText(BackupFile))!;
        Write(backup.Speeds, backup.Temps, backup.ZeroRpm);
        File.Delete(BackupFile);
    }

    public void Dispose()
    {
        Release(_tuning);
        Release(_gpu);
        ((delegate* unmanaged[Cdecl]<int>)NativeLibrary.GetExport(_lib, "ADLXTerminate"))();
        NativeLibrary.Free(_lib);
    }
}
