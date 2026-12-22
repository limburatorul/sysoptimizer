using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Sysoptimizer.Services;

namespace Sysoptimizer.Models;

/// <summary>A temperature a curve can go by, as the Fan Controls page lists it: "AMD Ryzen 9 5900X · Core (Tctl/Tdie)".
/// Its label changes in place when a custom sensor is renamed, so the lists keep their choice.</summary>
public sealed class FanSensorChoice(string id, string label) : INotifyPropertyChanged
{
    public string Id { get; } = id;
    private string _label = label;
    public string Label { get => _label; set { _label = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public abstract class FanRowBase : INotifyPropertyChanged
{
    /// <summary>Called after every edit: the page saves and hands the settings to the fan thread.</summary>
    public required Action Changed { get; init; }
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected bool Frozen;
    protected void Edit(Action set, [CallerMemberName] string? name = null) { if (Frozen) return; set(); Raise(name); Changed(); }
}

/// <summary>One fan header (or the graphics card's fan) on the Fan Controls page.</summary>
public sealed class FanControlRow : FanRowBase
{
    public required string Id { get; init; }
    public required string Group { get; init; }
    public required string DefaultName { get; init; }
    public required FanAssignment Assignment { get; set; }

    /// <summary>Holds edits back while the page swaps profiles: the curves' list, emptied under the card, would write a blank choice.</summary>
    public void Hold() => Frozen = true;

    /// <summary>Shows another profile's settings for this fan, in the same card.</summary>
    public void Use(FanAssignment assignment)
    {
        Assignment = assignment;
        Frozen = false;
        Raise(string.Empty); // every binding reads again
    }
    public required ObservableCollection<FanCurveRow> Curves { get; init; }

    public string Name
    {
        get => Assignment.Name ?? DefaultName;
        set => Edit(() => Assignment.Name = string.IsNullOrWhiteSpace(value) || value == DefaultName ? null : value.Trim());
    }
    public string Mode { get => Assignment.Mode; set => Edit(() => Assignment.Mode = value); }
    public double Percent { get => Assignment.Percent; set => Edit(() => Assignment.Percent = Math.Round(value)); }
    public Guid? Curve { get => Assignment.Curve; set => Edit(() => Assignment.Curve = value); }
    public double MinPercent { get => Assignment.MinPercent; set => Edit(() => Assignment.MinPercent = Math.Clamp(value, 0, 100)); }
    public double StopBelowPercent { get => Assignment.StopBelowPercent; set => Edit(() => Assignment.StopBelowPercent = Math.Clamp(value, 0, 100)); }
    public bool Hidden { get => Assignment.Hidden; set => Edit(() => Assignment.Hidden = value); }
    public double StartPercent { get => Assignment.StartPercent; set => Edit(() => Assignment.StartPercent = Math.Clamp(value, 0, 100)); }
    public double StepPercent { get => Assignment.StepPercent; set => Edit(() => Assignment.StepPercent = Math.Clamp(value, 0, 100)); }
    public double AvoidFrom { get => Assignment.AvoidFrom; set => Edit(() => Assignment.AvoidFrom = Math.Clamp(value, 0, 100)); }
    public double AvoidTo { get => Assignment.AvoidTo; set => Edit(() => Assignment.AvoidTo = Math.Clamp(value, 0, 100)); }

    private string _calibration = "";
    /// <summary>"Turns from 20% · 410 to 1,780 RPM", once calibrated; or how far a calibration has got.</summary>
    public string CalibrationText { get => _calibration; set { _calibration = value; Raise(); } }

    public string RpmText { get; private set; } = "";
    public string PercentText { get; private set; } = "";

    public void Show(FanControlState state)
    {
        RpmText = double.IsNaN(state.Rpm) ? "no speed reading" : $"{state.Rpm:0} RPM";
        PercentText = double.IsNaN(state.Percent) ? "" : $"{state.Percent:0}%";
        Raise(nameof(RpmText));
        Raise(nameof(PercentText));
    }
}

/// <summary>A curve on the Fan Controls page, with its live reading.</summary>
public sealed class FanCurveRow : FanRowBase
{
    public required FanCurve Curve { get; init; }
    public required ObservableCollection<FanSensorChoice> Sensors { get; init; }
    public ObservableCollection<FanMixChoice> MixChoices { get; } = new();

    public Guid Id => Curve.Id;
    public string Name { get => Curve.Name; set => Edit(() => Curve.Name = string.IsNullOrWhiteSpace(value) ? "Curve" : value.Trim()); }
    public string Kind { get => Curve.Kind; set => Edit(() => Curve.Kind = value); }
    public string? Sensor { get => Curve.Sensor; set => Edit(() => Curve.Sensor = value); }
    public IReadOnlyList<FanPoint> Points { get => Curve.Points; set => Edit(() => Curve.Points = value.OrderBy(p => p.TempC).ToList()); }
    public double HysteresisC { get => Curve.HysteresisC; set => Edit(() => Curve.HysteresisC = Math.Clamp(value, 0, 20)); }
    public double ResponseSeconds { get => Curve.ResponseSeconds; set => Edit(() => Curve.ResponseSeconds = Math.Clamp(value, 0, 60)); }
    public double FlatPercent { get => Curve.FlatPercent; set => Edit(() => Curve.FlatPercent = Math.Round(value)); }
    public string MixFunction { get => Curve.MixFunction; set => Edit(() => Curve.MixFunction = value); }
    public double LowTemp { get => Curve.LowTemp; set => Edit(() => Curve.LowTemp = Math.Clamp(value, 0, 120)); }
    public double HighTemp { get => Curve.HighTemp; set => Edit(() => Curve.HighTemp = Math.Clamp(value, 0, 120)); }
    public double LowPercent { get => Curve.LowPercent; set => Edit(() => Curve.LowPercent = Math.Clamp(value, 0, 100)); }
    public double HighPercent { get => Curve.HighPercent; set => Edit(() => Curve.HighPercent = Math.Clamp(value, 0, 100)); }
    public double TargetTemp { get => Curve.TargetTemp; set => Edit(() => Curve.TargetTemp = Math.Clamp(value, 20, 110)); }
    public double TargetStep { get => Curve.TargetStep; set => Edit(() => Curve.TargetStep = Math.Clamp(value, 0.1, 50)); }
    public string? SyncControl { get => Curve.SyncControl; set => Edit(() => Curve.SyncControl = value); }
    public double SyncOffset { get => Curve.SyncOffset; set => Edit(() => Curve.SyncOffset = Math.Clamp(value, -100, 100)); }
    /// <summary>The fans a "sync" curve can follow.</summary>
    public required ObservableCollection<FanControlRow> Fans { get; init; }

    /// <summary>The temperature the curve reads now (NaN when it has no sensor), and the speed it gives.</summary>
    public double LiveTemp { get; private set; } = double.NaN;
    public double LiveOutput { get; private set; } = double.NaN;
    public string LiveText { get; private set; } = "";

    public void Show(double tempC, double output)
    {
        LiveTemp = tempC;
        LiveOutput = output;
        LiveText = double.IsNaN(output) ? "" : !double.IsNaN(tempC) ? $"{tempC:0} °C → {output:0}%" : $"{output:0}%";
        Raise(nameof(LiveTemp));
        Raise(nameof(LiveOutput));
        Raise(nameof(LiveText));
    }

    /// <summary>The other curves, ticked when this mix takes them in.</summary>
    public void RefreshMixChoices(IEnumerable<FanCurveRow> all)
    {
        MixChoices.Clear();
        foreach (var other in all.Where(c => c != this))
            MixChoices.Add(new FanMixChoice(this, other));
    }

    internal void SetMix(Guid other, bool on) => Edit(() =>
    {
        Curve.MixOf.Remove(other);
        if (on) Curve.MixOf.Add(other);
    }, nameof(MixChoices));
}

/// <summary>A custom sensor on the Fan Controls page, with its live reading.</summary>
public sealed class CustomSensorRow : FanRowBase
{
    public required CustomSensor Sensor { get; init; }
    public required ObservableCollection<FanSensorChoice> Sensors { get; init; }

    public string Key => Sensor.Key;
    public string Name { get => Sensor.Name; set => Edit(() => Sensor.Name = string.IsNullOrWhiteSpace(value) ? "Custom sensor" : value.Trim()); }
    public string Kind { get => Sensor.Kind; set => Edit(() => Sensor.Kind = value); }
    public string? Source { get => Sensor.Source; set => Edit(() => Sensor.Source = value); }
    /// <summary>The temperatures it can start from: any but itself.</summary>
    public ICollectionView Sources => _sources ??= new System.Windows.Data.ListCollectionView(Sensors) { Filter = s => ((FanSensorChoice)s).Id != Key };
    private ICollectionView? _sources;
    public double Offset { get => Sensor.Offset; set => Edit(() => Sensor.Offset = Math.Clamp(value, -100, 100)); }
    public double Seconds { get => Sensor.Seconds; set => Edit(() => Sensor.Seconds = Math.Clamp(value, 1, 600)); }
    public string MixFunction { get => Sensor.MixFunction; set => Edit(() => Sensor.MixFunction = value); }
    public string? FilePath { get => Sensor.FilePath; set => Edit(() => Sensor.FilePath = string.IsNullOrWhiteSpace(value) ? null : value.Trim()); }

    /// <summary>The other temperatures, ticked when this mix takes them in.</summary>
    public IEnumerable<SensorMixChoice> MixChoices => Sensors.Where(s => s.Id != Key).Select(s => new SensorMixChoice(this, s)).ToList();
    public void RefreshMixChoices() => Raise(nameof(MixChoices));

    public string LiveText { get; private set; } = "";
    public void Show(double value)
    {
        LiveText = double.IsNaN(value) ? "no reading" : $"{value:0.0} °C";
        Raise(nameof(LiveText));
    }

    internal void SetMix(string id, bool on) => Edit(() =>
    {
        Sensor.Sources.Remove(id);
        if (on) Sensor.Sources.Add(id);
    }, nameof(MixChoices));
}

public sealed class SensorMixChoice(CustomSensorRow mix, FanSensorChoice other)
{
    public string Label => other.Label;
    public bool IsChecked { get => mix.Sensor.Sources.Contains(other.Id); set => mix.SetMix(other.Id, value); }
}

public sealed class FanMixChoice(FanCurveRow mix, FanCurveRow other)
{
    public string Name => other.Name;
    public bool IsChecked { get => mix.Curve.MixOf.Contains(other.Id); set => mix.SetMix(other.Id, value); }
}
