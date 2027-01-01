using Pigeon.World.Desktop.Capabilities;

namespace Pigeon.Desktop.Linux;

public static class WaylandOutputs
{
    public static CapabilityCheck Check(IReadOnlyCollection<string> globals)
    {
        ArgumentNullException.ThrowIfNull(globals);
        var outputs = globals.Count(g => g == "wl_output");
        if (outputs == 0)
        {
            return new(Capability.MonitorEnumeration, CapabilityStatus.Unavailable, "wl_output", "выходы не объявлены");
        }

        var mechanism = globals.Contains("zxdg_output_manager_v1") ? "wl_output + zxdg_output_manager_v1" : "wl_output";
        return new CapabilityCheck(Capability.MonitorEnumeration, CapabilityStatus.Limited, mechanism,
            $"объявлений wl_output — {outputs}, геометрия мониторов не прочитана") { DeclarationOnly = true };
    }
}
