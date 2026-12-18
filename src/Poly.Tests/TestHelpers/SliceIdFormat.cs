namespace Poly.Tests.TestHelpers;

/// <summary>The one slice-id shape every ledger theme and owner is checked against.</summary>
public static class SliceIdFormat {
    public const string ThemeFormat = @"\A[A-Z]{1,2}-[0-9]{2}[a-z]?\z";

    public static bool IsSliceId(string value) => System.Text.RegularExpressions.Regex.IsMatch(value, ThemeFormat);
}