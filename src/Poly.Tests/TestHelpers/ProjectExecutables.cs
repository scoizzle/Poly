using System.Xml.Linq;

namespace Poly.Tests.TestHelpers;

/// <summary>Project-XML detection of executable projects: explicit Exe/WinExe, or an SDK whose default OutputType is Exe.</summary>
internal static class ProjectExecutables {
    private static readonly HashSet<string> ExecutableDefaultSdks = new(StringComparer.OrdinalIgnoreCase) {
        "Microsoft.NET.Sdk.Web",
    };

    public static bool IsExecutableProject(string projectFullPath) {
        var document = XDocument.Load(projectFullPath);
        var outputTypes = document.Descendants("OutputType")
            .Select(element => element.Value.Trim())
            .Where(value => value.Length > 0)
            .ToList();
        if (outputTypes.Count > 0)
            return outputTypes.Any(value =>
                string.Equals(value, "Exe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "WinExe", StringComparison.OrdinalIgnoreCase));

        var sdkAttribute = (string?)document.Root?.Attribute("Sdk");
        if (string.IsNullOrWhiteSpace(sdkAttribute))
            return false;
        return sdkAttribute.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(sdk => ExecutableDefaultSdks.Contains(sdk.Split('/', 2, StringSplitOptions.TrimEntries)[0]));
    }
}
