namespace Sysoptimizer.Models;

public class Tweak
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>"Safe": nothing you'd miss. "Caution": a trade-off worth reading. "Expert": can break something; never in a preset.</summary>
    public string Risk { get; set; } = "Safe";
    /// <summary>In the Minimal preset: privacy and ads, nothing that changes how Windows looks or behaves.</summary>
    public bool Minimal { get; set; }
    public Func<bool> IsApplied { get; set; } = () => false;
    public Action Apply { get; set; } = () => { };
    public Action Revert { get; set; } = () => { };
}
