using System.ComponentModel;
using System.Runtime.CompilerServices;
using Sysoptimizer.Services;

namespace Sysoptimizer.Models;

/// <summary>
/// One app in the Processes tab. Updated in place every refresh (not rebuilt), so a ticked checkbox and
/// the scroll position survive the list re-sorting under the cursor.
/// </summary>
public sealed class ProcessRow : INotifyPropertyChanged
{
    public required string Name { get; init; }
    public bool IsChecked { get; set; }
    public ProcessUsage Usage { get; private set; } = null!;
    /// <summary>Shown in the details pane.</summary>
    public bool IsSelected { get => _selected; set { _selected = value; Raise(); } }
    private bool _selected;

    public string Title => (Usage.Description ?? Name) + (Usage.Instances > 1 ? $"  ({Usage.Instances})" : "");
    public string Description => Usage.Description is { } d
        ? (Usage.Company is { } c ? $"{d} · {c}" : d)
        : Usage.Path ?? "";
    /// <summary>The exe beside the friendly name, as Argus shows it: "Microsoft Edge  msedge.exe".</summary>
    public string ExeText => Usage.Path is { } path ? System.IO.Path.GetFileName(path) : "";
    public string CpuText => $"{Usage.Cpu:0.0}%";
    public string RamText => Usage.RamMB >= 1024 ? $"{Usage.RamMB / 1024:0.0} GB" : $"{Usage.RamMB:0} MB";
    public string GpuText => Usage.Gpu >= 0.05 ? $"{Usage.Gpu:0.0}%" : "0%";
    public string PidText => Usage.Instances == 1 && Usage.Pid > 0 ? Usage.Pid.ToString() : "";
    public string ReadText => Rate(Usage.ReadMBs);
    public string WriteText => Rate(Usage.WriteMBs);
    public static string Rate(double mbs) => mbs >= 100 ? $"{mbs:0} MB/s" : mbs >= 1 ? $"{mbs:0.0} MB/s" : mbs * 1024 >= 1 ? $"{mbs * 1024:0} KB/s" : "0";

    // Argus' heat map: a cell tints with the row's share of its column, so the heavy ones stand out at a glance.
    public double CpuHeat { get; private set; }
    public double RamHeat { get; private set; }
    public double ReadHeat { get; private set; }
    public double WriteHeat { get; private set; }
    public double GpuHeat { get; private set; }
    internal static double Heat(double value, double total) => total <= 0 || value / total < 0.05 ? 0 : Math.Min(0.55, 0.15 + value / total * 0.6);

    public void SetHeat(double cpu, double ram, double read, double write, double gpu)
    {
        (CpuHeat, RamHeat, ReadHeat, WriteHeat, GpuHeat) =
            (Heat(Usage.Cpu, cpu), Heat(Usage.RamMB, ram), Heat(Usage.ReadMBs, read), Heat(Usage.WriteMBs, write), Heat(Usage.Gpu, gpu));
        Raise(nameof(CpuHeat)); Raise(nameof(RamHeat)); Raise(nameof(ReadHeat)); Raise(nameof(WriteHeat)); Raise(nameof(GpuHeat));
    }

    // The exe's icon and signature, filled in when AppIdentity has worked them out (null until then).
    private AppIdentity.Info? _identity;
    public System.Windows.Media.ImageSource? Icon => _identity?.Icon;
    public string? Badge => _identity?.Signature switch
    {
        SignatureState.Unsigned => "Unsigned", SignatureState.Untrusted => "Bad signature", _ => null,
    };
    public System.Windows.Visibility BadgeVisibility => Badge == null ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

    private void LookUpIdentity()
    {
        _identity = Usage.Path is { } path
            ? AppIdentity.Get(path, ready => { if (Usage.Path == ready) LookUpIdentity(); })
            : null;
        Raise(nameof(Icon));
        Raise(nameof(Badge));
        Raise(nameof(BadgeVisibility));
    }

    public void Update(ProcessUsage usage)
    {
        bool infoChanged = Usage == null || usage.Path != Usage.Path || usage.Description != Usage.Description;
        Usage = usage;
        Raise(nameof(Title));
        Raise(nameof(ExeText));
        Raise(nameof(CpuText));
        Raise(nameof(RamText));
        Raise(nameof(GpuText));
        Raise(nameof(PidText));
        Raise(nameof(ReadText));
        Raise(nameof(WriteText));
        if (infoChanged)
        {
            Raise(nameof(Description));
            LookUpIdentity();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>A group's header in the process table — "Apps 8" — with its totals; a click folds it.</summary>
public sealed class ProcessGroupRow : INotifyPropertyChanged
{
    public required string Title { get; init; }
    public bool IsExpanded { get; set; } = true;
    public int Count { get; private set; }
    public string CpuText { get; private set; } = "";
    public string RamText { get; private set; } = "";
    public string ReadText { get; private set; } = "";
    public string WriteText { get; private set; } = "";
    public string GpuText { get; private set; } = "";

    public void Update(IReadOnlyCollection<ProcessUsage> members)
    {
        Count = members.Count;
        CpuText = $"{members.Sum(p => p.Cpu):0}%";
        double ram = members.Sum(p => p.RamMB);
        RamText = ram >= 1024 ? $"{ram / 1024:0.00} GB" : $"{ram:0} MB";
        ReadText = ProcessRow.Rate(members.Sum(p => p.ReadMBs));
        WriteText = ProcessRow.Rate(members.Sum(p => p.WriteMBs));
        GpuText = $"{members.Sum(p => p.Gpu):0.#}%";
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null)); // all of them
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>A row of the startup table: the entry, its program's icon (looked up in the background) and its switch.</summary>
public sealed class StartupRow : INotifyPropertyChanged
{
    public required StartupService.StartupItem Item { get; set; }
    public string Name => Item.Name;
    public string Publisher => Item.Publisher ?? "—";
    public string Location => Item.Location == StartupService.LegacyDisabled ? "Turned off by Sysoptimizer" : Item.Location;
    public string Command => Item.Command;
    public System.Windows.Visibility MissingVisibility => Item.FileMissing ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    public bool IsOn { get => Item.IsOn; set { } } // the click is handled by the page, which flips it and reloads

    private AppIdentity.Info? _identity;
    public System.Windows.Media.ImageSource? Icon
    {
        get
        {
            if (_identity == null && Item.Path is { } path && !Item.FileMissing)
                _identity = AppIdentity.Get(path, _ => { _identity = null; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon))); });
            return _identity?.Icon;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>A row of the services table; the ones Sysoptimizer knows can be turned off carry its advice.</summary>
public sealed class ServiceRow
{
    public required ServiceManager.ServiceInfo Info { get; init; }
    public bool IsChecked { get; set; }
    public string Name => Info.Name;
    public string Key => Info.Key;
    public string PidText => Info.Pid > 0 ? Info.Pid.ToString() : "";
    public string Status => Info.Status;
    public string StartType => Info.StartType;
    public string Description => Advice ?? Info.Description ?? "";
    public string? Advice { get; init; }
    public bool IsRunning => Info.Status == "Running";
    public bool IsDisabled => Info.StartType == "Disabled";
    public System.Windows.Visibility AdviceVisibility => Advice == null ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
}

/// <summary>A row of History's process table, at a moment or averaged over the range — Argus' columns, our readings.</summary>
public sealed class HistoryAppRow
{
    public required string Name { get; init; }
    public string Detail { get; init; } = "";
    public System.Windows.Media.Geometry? Trend { get; set; }
    public float Cpu { get; init; }
    public float RamMB { get; init; }
    public float Gpu { get; init; }
    public float Watts { get; init; }
    public string CpuText => $"{Cpu:0.0}";
    public string RamText => RamMB >= 1024 ? $"{RamMB / 1024:0.00} GB" : $"{RamMB:0} MB";
    public string GpuText => Gpu >= 0.05 ? $"{Gpu:0.0}" : "0";
    public string PowerText => Watts >= 0.05 ? $"{Watts:0.0} W" : "—";
    public double CpuHeat { get; private set; }
    public double RamHeat { get; private set; }
    public double GpuHeat { get; private set; }
    public double PowerHeat { get; private set; }

    /// <summary>Shades each cell by its share of the column, as on the Activity page.</summary>
    public static void SetHeat(IReadOnlyList<HistoryAppRow> rows)
    {
        double cpu = rows.Sum(r => r.Cpu), ram = rows.Sum(r => r.RamMB), gpu = rows.Sum(r => r.Gpu), watts = rows.Sum(r => r.Watts);
        foreach (var r in rows)
            (r.CpuHeat, r.RamHeat, r.GpuHeat, r.PowerHeat) = (ProcessRow.Heat(r.Cpu, cpu), ProcessRow.Heat(r.RamMB, ram), ProcessRow.Heat(r.Gpu, gpu), ProcessRow.Heat(r.Watts, watts));
    }
}
