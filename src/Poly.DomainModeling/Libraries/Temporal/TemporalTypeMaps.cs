using Poly.DomainModeling.Meaning;

namespace Poly.DomainModeling.Libraries.Temporal;

/// <summary>Target type spellings for temporal catalog types; storage adds their SQL column types.</summary>
public static class TemporalTypeMaps {
    public static void Apply(DomainTypeMap maps) {
        ArgumentNullException.ThrowIfNull(maps);
        maps.Override("DateTime", "DateTime");
        maps.Override("Timestamp", "DateTime");
        maps.Override("Date", "DateOnly");
        maps.Override("DateOnly", "DateOnly");
        maps.Override("Time", "TimeOnly");
        maps.Override("TimeOnly", "TimeOnly");
        maps.Override("Duration", "TimeSpan");
        maps.Override("TimeSpan", "TimeSpan");
    }
}