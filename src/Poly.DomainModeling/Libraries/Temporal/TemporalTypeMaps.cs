using Poly.DomainModeling.Meaning;

namespace Poly.DomainModeling.Libraries.Temporal;

/// <summary>Neutral domain words for temporal catalog types; storage adds their SQL column types.</summary>
public static class TemporalTypeMaps {
    public static void Apply(DomainTypeMap maps) {
        ArgumentNullException.ThrowIfNull(maps);
        maps.Override("DateTime", "DateTime");
        maps.Override("Timestamp", "DateTime");
        maps.Override("Date", "Date");
        maps.Override("DateOnly", "Date");
        maps.Override("Time", "Time");
        maps.Override("TimeOnly", "Time");
        maps.Override("Duration", "Duration");
        maps.Override("TimeSpan", "Duration");
        maps.MarkTemporal();
    }
}
