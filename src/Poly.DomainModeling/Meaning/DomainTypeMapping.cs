namespace Poly.DomainModeling.Meaning;

/// <summary>
/// Neutral naming helpers shared by domain lowering, storage projections and codegen.
/// A domain word's target type mapping lives in <see cref="DomainTypeMap"/>; SQL and CLR
/// overrides live with the storage extension that owns them.
/// </summary>
public static class DomainTypeMapping {
    public static string ToCamelCase(string name) {
        if (string.IsNullOrEmpty(name) || char.IsLower(name[0]))
            return name;

        int upperCount = 0;
        for (int i = 0; i < name.Length && char.IsUpper(name[i]); i++)
            upperCount++;

        if (upperCount <= 1)
            return char.ToLowerInvariant(name[0]) + name.Substring(1);

        return name.Substring(0, upperCount).ToLowerInvariant()
             + name.Substring(upperCount);
    }

    public static string ToPascalCase(string name) =>
        string.IsNullOrEmpty(name) || char.IsUpper(name[0])
            ? name
            : char.ToUpperInvariant(name[0]) + name.Substring(1);
}
