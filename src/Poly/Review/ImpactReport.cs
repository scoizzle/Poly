using System.Text;
using System.Text.Json;

using Poly.Extensions.Ingestion;

namespace Poly.Hosting.Review;

/// <summary>The JSON and text renderings of an impact answer, shared by <c>poly refs</c> and <c>poly_impact</c>.</summary>
internal static class ImpactReport {
    internal static string Json(ImpactResult result) =>
        JsonSerializer.Serialize(new {
            query = result.Query,
            symbol = result.Symbol,
            symbolKind = result.SymbolKind,
            status = result.Status,
            reason = result.Reason,
            mode = result.Mode,
            root = result.Root,
            scope = new {
                mode = result.Scope.Mode,
                root = result.Scope.Root,
                path = result.Scope.Path,
                framework = result.Scope.Framework,
                projects = result.Scope.Projects,
                skippedProjects = result.Scope.SkippedProjects,
                declaringProject = result.Scope.DeclaringProject,
                searchProjects = result.Scope.SearchProjects,
            },
            count = result.References.Count,
            declaringProject = result.DeclaringProject,
            dependentProjects = result.DependentProjects,
            candidates = result.Candidates,
            declaration = result.Declaration is { } declaration ? new {
                project = declaration.Project,
                file = declaration.File,
                solutionFile = declaration.SolutionFile,
                line = declaration.Line,
                column = declaration.Column,
                endLine = declaration.EndLine,
                endColumn = declaration.EndColumn,
                kind = declaration.Kind,
                member = declaration.Member,
            } : null,
            references = result.References.Select(HitJson),
            projects = result.Projects.Select(static project => new {
                project = project.Project,
                isTest = project.IsTest,
                count = project.Files.Sum(static file => file.Members.Sum(static member => member.References.Count)),
                files = project.Files.Select(static file => new {
                    file = file.File,
                    count = file.Members.Sum(static member => member.References.Count),
                    members = file.Members.Select(static member => new {
                        member = member.Member,
                        count = member.References.Count,
                        references = member.References.Select(HitJson),
                    }),
                }),
            }),
            callers = result.Callers.Select(HitJson),
            writes = result.Writes.Select(HitJson),
            tests = result.TestsSkipped
                ? (object)new { skipped = true }
                : result.Tests.Select(HitJson).ToList(),
            coverage = new {
                complete = result.Coverage.Count == 0,
                entries = result.Coverage.Select(EntryJson),
            },
            summary = new {
                references = result.References.Count,
                callers = result.Callers.Count,
                writes = result.Writes.Count,
                tests = result.Tests.Count,
                testsSkipped = result.TestsSkipped,
                projects = result.Projects.Count,
                coverageComplete = result.Coverage.Count == 0,
            },
        }, Poly.Hosting.Analyze.AnalyzeReport.JsonOptions) + "\n";

    private static object HitJson(ImpactReference hit) => new {
        project = hit.Project,
        file = hit.File,
        solutionFile = hit.SolutionFile,
        line = hit.Line,
        column = hit.Column,
        endLine = hit.EndLine,
        endColumn = hit.EndColumn,
        kind = hit.Kind,
        text = hit.Text,
        member = hit.Member,
        isTest = hit.IsTest,
        sourceLine = hit.SourceLine,
    };

    private static Dictionary<string, object?> EntryJson(CoverageLedgerEntry entry) {
        var json = new Dictionary<string, object?> {
            ["kind"] = entry.Kind.ToString(),
            ["construct"] = entry.Construct,
            ["code"] = entry.Code,
            ["file"] = entry.Document,
            ["line"] = entry.Span?.Line,
            ["column"] = entry.Span?.Column,
            ["endLine"] = entry.Span?.EndLine,
            ["endColumn"] = entry.Span?.EndColumn,
            ["member"] = entry.Member,
            ["count"] = entry.Count,
            ["example"] = entry.Example,
        };
        return json;
    }

    internal static string Text(ImpactResult result) {
        var text = new StringBuilder();
        if (result.Status == "ambiguous") {
            text.Append("symbol '").Append(result.Query).Append("' is ambiguous");
            if (result.Candidates.Count > 0)
                text.Append(": ").Append(string.Join(", ", result.Candidates));
            text.Append(". Use a qualified name or signature.\n");
            return text.ToString();
        }
        if (result.Status == "notFound") {
            text.Append("symbol '").Append(result.Query).Append("' was not found");
            if (result.Candidates.Count > 0)
                text.Append(". Did you mean: ").Append(string.Join(", ", result.Candidates)).Append('?');
            text.Append('\n');
            AppendScope(text, result.Scope);
            return text.ToString();
        }
        if (result.Status == "unresolved") {
            text.Append("symbol '").Append(result.Query).Append("' is unresolved: source text mentions it but no declaration bound");
            if (result.Candidates.Count > 0)
                text.Append(". Did you mean: ").Append(string.Join(", ", result.Candidates)).Append('?');
            text.Append('\n');
            AppendScope(text, result.Scope);
            return text.ToString();
        }
        if (result.Declaration is { } declaration) {
            if (declaration.Kind == "declaration (metadata)") {
                text.Append("declaration (metadata) ").Append(declaration.File).Append('\n');
            }
            else {
                text.Append("declaration: ");
                if (declaration.Project is not null)
                    text.Append(declaration.Project).Append(' ');
                text.Append(declaration.File).Append(':').Append(declaration.Line)
                    .Append("  ").Append(declaration.Kind);
                if (!string.IsNullOrEmpty(declaration.Member))
                    text.Append("  ").Append(declaration.Member);
                if (!string.IsNullOrEmpty(declaration.SourceLine))
                    text.Append("  ").Append(declaration.SourceLine);
                text.Append('\n');
            }
        }
        if (result.References.Count == 0) {
            text.Append("no references for ").Append(result.Symbol).Append('\n');
            return text.ToString();
        }
        text.Append("References (").Append(result.References.Count).Append("):\n");
        foreach (var project in result.Projects) {
            if (project.Project.Length > 0)
                text.Append("  project ").Append(project.Project).Append(project.IsTest ? " [test]" : "").Append('\n');
            foreach (var hit in project.Files.SelectMany(static file => file.Members).SelectMany(static member => member.References)) {
                if (hit.Kind == "declaration (metadata)") {
                    text.Append("    declaration (metadata) ").Append(hit.File).Append('\n');
                    continue;
                }
                text.Append("    ").Append(hit.File).Append(':').Append(hit.Line).Append("  ").Append(hit.Kind);
                if (!string.IsNullOrEmpty(hit.Member))
                    text.Append("  ").Append(hit.Member);
                if (!string.IsNullOrEmpty(hit.SourceLine))
                    text.Append("  ").Append(hit.SourceLine);
                text.Append('\n');
            }
        }
        if (result.Callers.Count > 0) {
            text.Append("Callers (").Append(result.Callers.Count).Append("):\n");
            foreach (var hit in result.Callers)
                AppendHit(text, hit);
        }
        if (result.Writes.Count > 0) {
            text.Append("Writes (").Append(result.Writes.Count).Append("):\n");
            foreach (var hit in result.Writes)
                AppendHit(text, hit);
        }
        if (result.TestsSkipped) {
            text.Append("Tests: skipped (includeTests=false)\n");
        }
        else if (result.Tests.Count > 0) {
            text.Append("Tests (").Append(result.Tests.Count).Append("):\n");
            foreach (var hit in result.Tests)
                AppendHit(text, hit);
        }
        if (result.DependentProjects.Count > 0) {
            text.Append("Dependent projects (").Append(result.DependentProjects.Count).Append("):\n");
            foreach (var project in result.DependentProjects)
                text.Append("  ").Append(project).Append('\n');
        }
        text.Append("Coverage: ").Append(result.Coverage.Count == 0 ? "complete" : $"partial ({result.Coverage.Count} unresolved)").Append('\n');
        foreach (var entry in result.Coverage) {
            text.Append("  ").Append(entry.Kind).Append(' ').Append(entry.Code).Append("  ").Append(entry.Construct);
            if (entry.Document is not null)
                text.Append("  ").Append(entry.Document);
            text.Append('\n');
        }
        return text.ToString();

        static void AppendHit(StringBuilder text, ImpactReference hit) {
            text.Append("  ");
            if (hit.Project is not null)
                text.Append(hit.Project).Append("  ");
            text.Append(hit.File).Append(':').Append(hit.Line).Append("  ").Append(hit.Kind);
            if (!string.IsNullOrEmpty(hit.Member))
                text.Append("  ").Append(hit.Member);
            if (!string.IsNullOrEmpty(hit.SourceLine))
                text.Append("  ").Append(hit.SourceLine);
            text.Append('\n');
        }

        static void AppendScope(StringBuilder text, ImpactScope scope) {
            text.Append("searched: ").Append(scope.Mode).Append(' ').Append(scope.Path);
            if (scope.Projects.Count > 0)
                text.Append("  projects: ").Append(string.Join(", ", scope.Projects));
            if (scope.SkippedProjects.Count > 0)
                text.Append("  skipped tests: ").Append(string.Join(", ", scope.SkippedProjects));
            text.Append('\n');
        }
    }
}
