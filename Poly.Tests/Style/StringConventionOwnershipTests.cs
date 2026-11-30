using System.Text;

using Poly.Tests.Polyc;

namespace Poly.Tests.Style;

/// <summary>
/// #952: two string conventions are stated once and read everywhere. A hand-written literal re-derives the
/// convention and drifts, so production code may not name it: the policy negation marker (<c>"not_"</c>) only in
/// <see cref="NegationOwner"/> and the generated stage enum name (<c>$"{entity.Name}Stage"</c>) only in
/// <see cref="StageOwner"/>. Comments are stripped first, so documentation may still describe the forms.
/// </summary>
public class StringConventionOwnershipTests {
    private const string NegationOwner = "Poly/DomainModeling/Analysis/PolicyNegation.cs";
    private const string StageOwner = "Poly/DomainModeling/Analysis/StageEnumName.cs";

    private static readonly string[] ScannedRoots = ["Poly", "Poly.Mcp", "Poly.Runtime", "src"];

    [Test]
    public async Task NegationMarker_LiteralNotOutsideOwner_IsAbsent() {
        var offenders = ScanLines(NegationOwner, "\"not_");

        await Assert.That(string.Join(", ", offenders)).IsEmpty()
            .Because($"use PolicyNegation (NameOf/IsMarker/TryGetNegated) instead of the literal \"not_\"; "
                + $"the convention is stated once in {NegationOwner}");
    }

    [Test]
    public async Task StageEnumName_InterpolationOutsideOwner_IsAbsent() {
        var offenders = ScanLines(StageOwner, "}Stage\"").Concat(ScanLines(StageOwner, "\"Stage\"")).ToList();

        await Assert.That(string.Join(", ", offenders)).IsEmpty()
            .Because($"use StageEnumName.Default(entityName) instead of $\"{{...}}Stage\"; "
                + $"the convention is stated once in {StageOwner}");
    }


    private static List<string> ScanLines(string owner, string marker) {
        var repo = PolycTestSupport.RepoRoot();
        var offenders = new List<string>();
        var scanned = 0;
        foreach (var root in ScannedRoots) {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(repo, root), "*.cs", SearchOption.AllDirectories)) {
                var relative = Path.GetRelativePath(repo, file).Replace('\\', '/');
                if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal)
                    || relative.EndsWith(".g.cs", StringComparison.Ordinal) || relative == owner)
                    continue;
                scanned++;
                var lines = StripComments(File.ReadAllText(file)).Split('\n');
                for (var line = 0; line < lines.Length; line++)
                    if (lines[line].Contains(marker, StringComparison.Ordinal))
                        offenders.Add($"{relative}:{line + 1}");
            }
        }
        if (scanned < 500)
            throw new InvalidOperationException($"The scan read only {scanned} files; a broken filter would pass silently.");
        return offenders;
    }

    /// <summary>Replaces comments with spaces, newlines kept, so a line number still points at the source line.
    /// String and char literals are preserved: the scan is for literals. Known blind spot: a raw string literal
    /// (<c>"""</c>) with an inner quote can put the scanner out of step for the rest of its file; none of the
    /// files that contain one names either convention.</summary>
    private static string StripComments(string text) {
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length;) {
            if (chars[i] == '"') {
                var verbatim = i > 0 && chars[i - 1] == '@';
                i++;
                while (i < chars.Length) {
                    if (!verbatim && chars[i] == '\\') { i += 2; continue; }
                    if (chars[i] == '"') {
                        if (verbatim && i + 1 < chars.Length && chars[i + 1] == '"') { i += 2; continue; }
                        i++;
                        break;
                    }
                    i++;
                }
                continue;
            }
            if (chars[i] == '\'') {
                i++;
                while (i < chars.Length) {
                    if (chars[i] == '\\') { i += 2; continue; }
                    if (chars[i] == '\'') { i++; break; }
                    i++;
                }
                continue;
            }
            if (chars[i] == '/' && i + 1 < chars.Length && chars[i + 1] == '/') {
                while (i < chars.Length && chars[i] != '\n') chars[i++] = ' ';
                continue;
            }
            if (chars[i] == '/' && i + 1 < chars.Length && chars[i + 1] == '*') {
                while (i < chars.Length && !(chars[i] == '*' && i + 1 < chars.Length && chars[i + 1] == '/')) {
                    if (chars[i] != '\n') chars[i] = ' ';
                    i++;
                }
                if (i + 1 < chars.Length) { chars[i] = ' '; chars[i + 1] = ' '; i += 2; }
                continue;
            }
            i++;
        }
        return new string(chars);
    }
}