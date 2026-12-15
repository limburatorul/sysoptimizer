namespace Sysoptimizer.Models;

public class OptionItem
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public bool IsChecked { get; set; }
    public string Note { get; set; } = "";
    public object? Tag { get; set; }
    /// <summary>A small curve beside an app in History's lists: how its use went across the range.</summary>
    public System.Windows.Media.Geometry? Trend { get; set; }
}
