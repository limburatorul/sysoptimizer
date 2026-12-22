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
    /// <summary>Its processes listed under it, one row each (an app that runs several).</summary>
    public bool IsExpanded { get => _expanded; set { _expanded = value; Raise(); } }
    private bool _expanded;
    public System.Windows.Visibility ChevronVisibility => Usage.Children?.Count > 1 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Hidden;

    public string Title => (Usage.Description ?? Name) + (Usage.Instances > 1 ? $"  ({Usage.Instances})" : "");
    public string Description => Usage.Description is { } d
        ? (Usage.Company is { } c ? $"{d} · {c}" : d)
        : Usage.Path ?? "";
    /// <summary>The exe beside the friendly name: "Microsoft Edge  msedge.exe".</summary>
    public string ExeText => Usage.Path is { } path ? System.IO.Path.GetFileName(path) : "";
    public string CpuText => $"{Usage.Cpu:0.0}%";
    public string RamText => Usage.RamMB >= 1024 ? $"{Usage.RamMB / 1024:0.0} GB" : $"{Usage.RamMB:0} MB";
    public string GpuText => Usage.Gpu >= 0.05 ? $"{Usage.Gpu:0.0}%" : "0%";
    public string PidText => Usage.Instances == 1 && Usage.Pid > 0 ? Usage.Pid.ToString() : "";
    public string ReadText => Rate(Usage.ReadMBs);
    public string WriteText => Rate(Usage.WriteMBs);
    public string IoText => Rate(Usage.IoMBs);
    public string NetText => Rate(Usage.NetMBs);
    public static string Rate(double mbs) => mbs >= 100 ? $"{mbs:0} MB/s" : mbs >= 1 ? $"{mbs:0.0} MB/s" : mbs * 1024 >= 1 ? $"{mbs * 1024:0} KB/s" : "0";

    // Heat map: a cell tints with the row's share of its column, so the heavy ones stand out at a glance.
    public double CpuHeat { get; private set; }
    public double RamHeat { get; private set; }
    public double ReadHeat { get; private set; }
    public double WriteHeat { get; private set; }
    public double GpuHeat { get; private set; }
    public double IoHeat { get; private set; }
    public double NetHeat { get; private set; }
    internal static double Heat(double value, double total) => total <= 0 || value / total < 0.05 ? 0 : Math.Min(0.55, 0.15 + value / total * 0.6);

    public void SetHeat(double cpu, double ram, double read, double write, double io, double gpu, double net)
    {
        (CpuHeat, RamHeat, ReadHeat, WriteHeat, IoHeat, GpuHeat, NetHeat) =
            (Heat(Usage.Cpu, cpu), Heat(Usage.RamMB, ram), Heat(Usage.ReadMBs, read), Heat(Usage.WriteMBs, write), Heat(Usage.IoMBs, io), Heat(Usage.Gpu, gpu), Heat(Usage.NetMBs, net));
        Raise(nameof(CpuHeat)); Raise(nameof(RamHeat)); Raise(nameof(ReadHeat)); Raise(nameof(WriteHeat)); Raise(nameof(IoHeat)); Raise(nameof(GpuHeat)); Raise(nameof(NetHeat));
    }

    // The exe's icon and signature, null until AppIdentity has worked them out. Asked for by the list, so only for the
    // rows on screen: a signature check reads the whole exe, and every running app's at once kept all cores busy.
    private AppIdentity.Info? _identity;
    private AppIdentity.Info? Identity => _identity ??= Usage.Path is { } path
        ? AppIdentity.Get(path, ready => { if (Usage.Path == ready) RaiseIdentity(); })
        : null;
    public System.Windows.Media.ImageSource? Icon => Identity?.Icon;
    public string? Badge => Identity?.Signature switch
    {
        SignatureState.Unsigned => "Unsigned", SignatureState.Untrusted => "Bad signature", _ => null,
    };
    public System.Windows.Visibility BadgeVisibility => Badge == null ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

    private void RaiseIdentity()
    {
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
        Raise(nameof(IoText));
        Raise(nameof(NetText));
        Raise(nameof(ChevronVisibility));
        if (infoChanged)
        {
            Raise(nameof(Description));
            _identity = null;
            RaiseIdentity();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>One process of an app that runs several, under its app's row when that is unfolded.</summary>
public sealed class ProcessChildRow : INotifyPropertyChanged
{
    public required int Pid { get; init; }
    public ProcessUsage Usage { get; private set; } = null!;
    /// <summary>How far in its name sits: under its app's row, or its place in the Tree view.</summary>
    public double Indent { get; set; } = 64;
    public System.Windows.Thickness TitleMargin => new(Indent, 0, 0, 0);
    public string Title => Usage.Name + ".exe";
    public string PidText => Pid.ToString();
    public string CpuText => $"{Usage.Cpu:0.0}%";
    public string RamText => Usage.RamMB >= 1024 ? $"{Usage.RamMB / 1024:0.0} GB" : $"{Usage.RamMB:0.0} MB";
    public string ReadText => ProcessRow.Rate(Usage.ReadMBs);
    public string WriteText => ProcessRow.Rate(Usage.WriteMBs);
    public string IoText => ProcessRow.Rate(Usage.IoMBs);
    public string GpuText => Usage.Gpu >= 0.05 ? $"{Usage.Gpu:0.0}%" : "0%";
    public string NetText => ProcessRow.Rate(Usage.NetMBs);

    public void Update(ProcessUsage usage)
    {
        Usage = usage;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null)); // all of them
    }

    public event PropertyChangedEventHandler? PropertyChanged;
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
    public string IoText { get; private set; } = "";
    public string NetText { get; private set; } = "";

    public void Update(IReadOnlyCollection<ProcessUsage> members)
    {
        Count = members.Count;
        CpuText = $"{members.Sum(p => p.Cpu):0}%";
        double ram = members.Sum(p => p.RamMB);
        RamText = ram >= 1024 ? $"{ram / 1024:0.00} GB" : $"{ram:0} MB";
        ReadText = ProcessRow.Rate(members.Sum(p => p.ReadMBs));
        WriteText = ProcessRow.Rate(members.Sum(p => p.WriteMBs));
        GpuText = $"{members.Sum(p => p.Gpu):0.#}%";
        IoText = ProcessRow.Rate(members.Sum(p => p.IoMBs));
        NetText = ProcessRow.Rate(members.Sum(p => p.NetMBs));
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

/// <summary>A row of History's process table, at a moment or averaged over the range — its columns, our readings.</summary>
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
