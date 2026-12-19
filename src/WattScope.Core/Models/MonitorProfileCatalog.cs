namespace WattScope.Core.Models;

public sealed record MonitorSpec(
    string Pattern,
    string DisplayName,
    double MinWatts,
    double MaxWatts,
    double StandbyWatts);

public static class MonitorProfileCatalog
{
    public static readonly MonitorSpec GenericDefault = new(
        "Generic",
        "Generic Monitor (12–32 W)",
        MinWatts: 12.0,
        MaxWatts: 32.0,
        StandbyWatts: 0.5);

    public static IReadOnlyList<MonitorSpec> KnownProfiles { get; } =
    [
        new MonitorSpec("MSI PRO MP223", "MSI PRO MP223 (21.5\" VA 100Hz)", 8.5, 22.0, 0.5),
        new MonitorSpec("MSI MP223", "MSI MP223 (21.5\" VA 100Hz)", 8.5, 22.0, 0.5),
        new MonitorSpec("MP223", "MSI MP223 (21.5\" VA 100Hz)", 8.5, 22.0, 0.5),
        new MonitorSpec("MP243", "MSI MP243 (23.8\" IPS)", 10.0, 26.0, 0.5),
        new MonitorSpec("MP273", "MSI MP273 (27\" IPS)", 11.5, 30.0, 0.5)
    ];

    public static MonitorSpec? Match(string? displayOrModelName)
    {
        if (string.IsNullOrWhiteSpace(displayOrModelName))
        {
            return null;
        }

        foreach (var spec in KnownProfiles)
        {
            if (displayOrModelName.Contains(spec.Pattern, StringComparison.OrdinalIgnoreCase))
            {
                return spec;
            }
        }

        return null;
    }

    public static MonitorSpec ResolveOrDefault(string? displayOrModelName) =>
        Match(displayOrModelName) ?? GenericDefault;
}
