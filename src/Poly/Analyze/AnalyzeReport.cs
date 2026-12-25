using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

using Poly.Extensions.Ingestion;
using Poly.Hosting.Conversions;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Interpretation.Contracts;

namespace Poly.Hosting.Analyze;

/// <summary>The renderings of one analyze answer: findings, their diagnostic projection, and the whole coverage.</summary>
internal static class AnalyzeReport {
    private const string Uncategorized = "uncategorized";

    internal static JsonSerializerOptions JsonOptions { get; } = new() {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static string Text(
        AnalyzeQueryAnswer answer, IReadOnlyList<AnalysisFinding> listed, string? note, bool summaryOnly = false,
        bool includeEntries = true) {
        var (result, matched) = answer;
        var text = new StringBuilder();
        if (!summaryOnly) {
            foreach (var finding in listed) {
                var traits = finding.Traits.Count == 0 ? "-" : string.Join(", ", finding.Traits);
                var detail = finding.FactKind switch {
                    AnalysisFactKinds.Conversion => ConversionDetail(finding),
                    AnalysisFactKinds.DataContract => DataContractDetail(finding),
                    _ => FailureDetail(finding),
                };
                Line($"{Position(finding.Span)}  {finding.Severity} {finding.Code}  {finding.FactKind}/{finding.Kind}  {finding.Site}  {finding.Category ?? Uncategorized}  [{traits}]  {finding.Member ?? "-"}  {detail}  {finding.Message}");
            }
            if (listed.Count > 0)
                Line("");
        }
        Line($"Findings: {matched.Count} matched, {result.Findings.Count} found");
        if (note is not null)
            Line(note);
        Counts("By fact kind:", matched.Select(static finding => finding.FactKind));
        Counts("By kind:", matched.Select(static finding => finding.Kind));
        Counts("By site:", matched.Select(static finding => finding.Site));
        Counts("By category:", matched.Select(static finding => finding.Category ?? Uncategorized));
        Counts("By severity:", matched.Select(static finding => finding.Severity));
        Counts("By trait:", matched.SelectMany(static finding => finding.Traits));

        var totals = result.Totals;
        var entries = result.Coverage.Entries;
        Line("");
        Line($"Coverage: {(result.Coverage.IsComplete ? "complete" : "partial")}");
        Line($"  documents: {totals.DocumentsRead}/{totals.Documents} read, {totals.DocumentsWithErrors} with errors");
        if (totals.Members is { } members)
            Line($"  members: {totals.MembersCovered}/{members} covered");
        else
            Line("  members: not counted");
        Counts("Not covered:", entries.Select(static entry => $"{entry.Kind} {entry.Code}"));
        if (entries.Count > 0) {
            Line("Top not covered constructs:");
            foreach (var (construct, count) in Count(entries.Select(static entry => entry.Construct)).Take(5))
                Line($"  {count}  {construct}");
            var membersTop = Count(entries.Where(static entry => entry.Member is not null).Select(static entry => entry.Member!));
            if (membersTop.Count > 0) {
                Line("Top not covered members:");
                foreach (var (member, count) in membersTop.Take(5))
                    Line($"  {count}  {member}");
            }
        }
        if (includeEntries && !summaryOnly && entries.Count > 0) {
            Line("Entries:");
            foreach (var entry in entries)
                Line(EntryLine(entry));
        }
        return text.ToString();

        void Line(string line) => text.Append(Printable(line)).Append('\n');

        void Counts(string title, IEnumerable<string> names) {
            var counts = Count(names);
            if (counts.Count > 0)
                Line(title);
            foreach (var (name, count) in counts)
                Line($"  {count}  {name}");
        }
    }

    internal static string Json(
        AnalyzeQueryAnswer answer, bool summaryOnly = false, IReadOnlyList<AnalysisFinding>? listed = null,
        int? listedCount = null) {
        var model = Model(answer, listed ?? answer.Matched, summaryOnly);
        if (listedCount is not { } count)
            return JsonSerializer.Serialize(model, JsonOptions) + "\n";
        var json = JsonSerializer.SerializeToNode(model, JsonOptions)!.AsObject();
        json["listed"] = count;
        return JsonSerializer.Serialize(json, JsonOptions) + "\n";
    }

    /// <summary>The command's JSON with only <paramref name="listed"/> findings and <paramref name="listedEntries"/> ledger entries, and where they are among them.</summary>
    internal static JsonElement JsonPage(
        AnalyzeQueryAnswer answer, IReadOnlyList<AnalysisFinding> listed, IReadOnlyList<CoverageLedgerEntry> listedEntries,
        bool summaryOnly, int offset, int entryOffset, string? nextCursor) {
        var json = JsonSerializer.SerializeToNode(Model(answer, listed, summaryOnly, listedEntries), JsonOptions)!.AsObject();
        json["page"] = JsonSerializer.SerializeToNode(new {
            offset, count = listed.Count, total = answer.Matched.Count, nextCursor,
            entriesOffset = entryOffset, entriesCount = listedEntries.Count, entriesTotal = answer.Result.Coverage.Entries.Count,
        });
        return JsonSerializer.SerializeToElement(json);
    }

    private static object Model(
        AnalyzeQueryAnswer answer, IReadOnlyList<AnalysisFinding> listed, bool summaryOnly,
        IReadOnlyList<CoverageLedgerEntry>? listedEntries = null) {
        var (result, matched) = answer;
        var entries = result.Coverage.Entries;
        return new {
            package = new { id = result.Package.Id, language = result.Package.Language, root = result.Package.Root, revision = result.Package.Revision },
            producer = result.Producer,
            summary = new {
                found = result.Findings.Count,
                matched = matched.Count,
                byFactKind = Count(matched.Select(static finding => finding.FactKind)),
                byKind = Count(matched.Select(static finding => finding.Kind)),
                bySite = Count(matched.Select(static finding => finding.Site)),
                byCategory = Count(matched.Select(static finding => finding.Category ?? Uncategorized)),
                bySeverity = Count(matched.Select(static finding => finding.Severity)),
                byTrait = Count(matched.SelectMany(static finding => finding.Traits)),
            },
            findings = summaryOnly ? Enumerable.Empty<Dictionary<string, object?>>() : listed.Select(FindingJson),
            diagnostics = summaryOnly
                ? Enumerable.Empty<Dictionary<string, object?>>()
                : listed.Select(finding => DiagnosticJson(AnalysisDiagnostic.From(finding))),
            coverage = new {
                complete = result.Coverage.IsComplete,
                totals = new {
                    documents = result.Totals.Documents,
                    documentsRead = result.Totals.DocumentsRead,
                    documentsWithErrors = result.Totals.DocumentsWithErrors,
                    members = result.Totals.Members,
                    membersCovered = result.Totals.MembersCovered,
                },
                summary = CoverageSummary(entries),
                entries = summaryOnly ? Enumerable.Empty<object>() : (listedEntries ?? entries).Select(EntryJson),
            },
        };
    }

    private static object CoverageSummary(IReadOnlyList<CoverageLedgerEntry> entries) => new {
        entries = entries.Count,
        byKind = entries.Select(static entry => entry.Kind.ToString()).CountBy(static kind => kind)
            .OrderByDescending(static pair => pair.Value).ThenBy(static pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal),
        topConstructs = Count(entries.Select(static entry => entry.Construct)).Take(5)
            .Select(static pair => new { construct = pair.Key, count = pair.Value }).ToList(),
        topMembers = Count(entries.Where(static entry => entry.Member is not null).Select(static entry => entry.Member!)).Take(5)
            .Select(static pair => new { member = pair.Key, count = pair.Value }).ToList(),
    };

    private static Dictionary<string, object?> FindingJson(AnalysisFinding finding) {
        var json = new Dictionary<string, object?> {
            ["id"] = finding.Id,
            ["language"] = finding.Language,
        };
        if (finding.Span is SourceRange range) {
            json["file"] = range.Document;
            json["offset"] = range.Offset;
            json["length"] = range.Length;
        }
        else {
            json["file"] = finding.Span.Document;
            json["line"] = finding.Span.Line;
            json["column"] = finding.Span.Column;
            json["endLine"] = finding.Span.EndLine;
            json["endColumn"] = finding.Span.EndColumn;
        }
        json["member"] = finding.Member;
        json["factKind"] = finding.FactKind;
        json["kind"] = finding.Kind;
        json["site"] = finding.Site;
        json["category"] = finding.Category;
        json["traits"] = finding.Traits;
        json["severity"] = finding.Severity;
        json["code"] = finding.Code;
        json["message"] = finding.Message;
        json["occurrence"] = finding.Occurrence;
        if (finding.FactKind == AnalysisFactKinds.Conversion) {
            json["source"] = finding.SourceType;
            json["target"] = finding.TargetType;
            json["innerKind"] = finding.InnerKind;
            json["implicit"] = finding.IsImplicit;
            json["method"] = finding.Method;
            json["constant"] = finding.Constant;
        }
        else if (finding.FactKind == AnalysisFactKinds.DataContract) {
            json["dimension"] = finding.ContractDimension?.ToString();
            json["local"] = finding.ContractLocal is { } local ? ContractFieldJson(local) : null;
            json["remote"] = finding.ContractRemote is { } remote ? ContractFieldJson(remote) : null;
            json["table"] = TableOf(finding);
            json["column"] = ColumnOf(finding);
            json["counterpart"] = DataContractReferenceJson(finding.ContractCounterpart);
            json["provider"] = DataContractReferenceJson(finding.ContractProvider);
        }
        else {
            json["handler"] = finding.Handler is { } handler ? new {
                exceptionNames = handler.ExceptionNames,
                catchesAll = handler.CatchesAll,
                hasFilter = handler.HasFilter,
                bodyEmpty = handler.BodyEmpty,
                outcome = handler.Outcome.ToString(),
            } : null;
            json["propagation"] = finding.Propagation?.ToString();
            json["crossing"] = finding.Crossing is { } crossing ? new {
                crossesCall = crossing.CrossesCall,
                callee = crossing.Callee,
                boundary = crossing.Boundary,
                condition = crossing.Condition,
            } : null;
            json["transaction"] = finding.Transaction is { } transaction ? new {
                action = transaction.Action.ToString(),
                savepoint = transaction.Savepoint,
            } : null;
            json["evidence"] = finding.Evidence?.ToString();
            json["provider"] = finding.Provider is { } provider ? new {
                language = provider.Language,
                root = provider.Root,
                file = provider.Document,
                line = provider.Span?.Line,
                column = provider.Span?.Column,
                endLine = provider.Span?.EndLine,
                endColumn = provider.Span?.EndColumn,
                member = provider.Member,
                callableId = provider.CallableId,
            } : null;
        }
        return json;
    }

    private static Dictionary<string, object?> DiagnosticJson(AnalysisDiagnostic diagnostic) {
        var json = new Dictionary<string, object?> {
            ["code"] = diagnostic.Code,
            ["severity"] = diagnostic.Severity,
            ["file"] = diagnostic.File,
        };
        if (diagnostic.Offset is { } offset) {
            json["offset"] = offset;
            json["length"] = diagnostic.Length;
        }
        else {
            json["line"] = diagnostic.Line;
            json["column"] = diagnostic.Column;
            json["endLine"] = diagnostic.EndLine;
            json["endColumn"] = diagnostic.EndColumn;
        }
        json["member"] = diagnostic.Member;
        json["message"] = diagnostic.Message;
        return json;
    }

    private static string EntryLine(CoverageLedgerEntry entry) =>
        $"  {(entry.Span is { } span ? Position(span) : entry.Document ?? "-")}  {entry.Kind} {entry.Code}  {entry.Construct}"
        + (entry.Member is null ? "" : $"  in {entry.Member}")
        + (entry.Count is { } count ? $"  ({count} occurrences" + (entry.Example is null ? ")" : $", e.g. {entry.Example})") : "");

    private static Dictionary<string, object?> EntryJson(CoverageLedgerEntry entry) {
        Dictionary<string, object?> json = entry.Span is SourceRange range
            ? new() {
                ["kind"] = entry.Kind.ToString(),
                ["construct"] = entry.Construct,
                ["code"] = entry.Code,
                ["file"] = entry.Document,
                ["offset"] = range.Offset,
                ["length"] = range.Length,
                ["member"] = entry.Member,
            }
            : new() {
                ["kind"] = entry.Kind.ToString(),
                ["construct"] = entry.Construct,
                ["code"] = entry.Code,
                ["file"] = entry.Document,
                ["line"] = entry.Span?.Line,
                ["column"] = entry.Span?.Column,
                ["endLine"] = entry.Span?.EndLine,
                ["endColumn"] = entry.Span?.EndColumn,
                ["member"] = entry.Member,
            };
        json["count"] = entry.Count;
        json["example"] = entry.Example;
        return json;
    }

    /// <summary>SARIF 2.1.0: one result per matched finding, and a tool notification per coverage entry.</summary>
    internal static string Sarif(AnalyzeQueryAnswer answer, IReadOnlyList<AnalysisFinding>? listed = null) {
        var (result, _) = answer;
        var matched = listed ?? answer.Matched;
        var rules = matched.Select(static finding => finding.Code).Distinct().Order(StringComparer.Ordinal).ToList();
        var results = matched.Select(finding => SarifResult(finding, result.Package.Root, rules));
        return SarifWriter.Write(result.Package.Root, result.Producer, rules, results, result.Coverage.Entries);
    }

    private static object SarifResult(AnalysisFinding finding, string consumerRoot, List<string> rules) {
        if (finding.FactKind != AnalysisFactKinds.DataContract) {
            return new {
                ruleId = finding.Code,
                ruleIndex = rules.BinarySearch(finding.Code, StringComparer.Ordinal),
                level = finding.Severity == "warning" ? "warning" : "note",
                message = SarifWriter.Message(finding.Message),
                locations = new[] { SarifWriter.Location(finding.Span.Document, finding.Span, finding.Member) },
                relatedLocations = finding.Provider is { } provider
                    ? new[] { SarifWriter.RelatedLocation(provider, consumerRoot) }
                    : null,
                partialFingerprints = new Dictionary<string, string> {
                    ["findingId/v1"] = finding.Id,
                    ["providerCallable/v1"] = finding.Provider?.CallableId ?? "",
                },
                properties = new {
                    severity = finding.Severity,
                    factKind = finding.FactKind,
                    kind = finding.Kind,
                    site = finding.Site,
                    category = finding.Category,
                    traits = finding.Traits,
                    handler = finding.Handler,
                    propagation = finding.Propagation?.ToString(),
                    crossing = finding.Crossing,
                    evidence = finding.Evidence?.ToString(),
                },
            };
        }
        List<object> related = [];
        if (finding.ContractProvider is { } contractProvider)
            related.Add(SarifWriter.RelatedLocation(contractProvider, consumerRoot));
        if (finding.ContractCounterpart is { } contractCounterpart)
            related.Add(SarifWriter.RelatedLocation(contractCounterpart, consumerRoot));
        return new {
            ruleId = finding.Code,
            ruleIndex = rules.BinarySearch(finding.Code, StringComparer.Ordinal),
            level = "note",
            message = SarifWriter.Message(finding.Message),
            locations = new[] { SarifWriter.Location(finding.Span.Document, finding.Span, finding.Member) },
            relatedLocations = related.Count > 0 ? related : null,
            partialFingerprints = new Dictionary<string, string> { ["findingId/v1"] = finding.Id },
            properties = new {
                severity = finding.Severity,
                factKind = finding.FactKind,
                kind = finding.Kind,
                site = finding.Site,
                category = finding.Category,
                dimension = finding.ContractDimension?.ToString(),
                table = TableOf(finding),
                column = ColumnOf(finding),
                traits = finding.Traits,
            },
        };
    }

    private static string? TableOf(AnalysisFinding finding) {
        var column = finding.ContractRemote?.Origin.Column ?? finding.ContractLocal?.Origin.Column;
        return column is null ? null : column.Owner is null ? column.Table : $"{column.Owner}.{column.Table}";
    }

    private static string? ColumnOf(AnalysisFinding finding) =>
        (finding.ContractRemote?.Origin.Column ?? finding.ContractLocal?.Origin.Column)?.Column;

    private static Dictionary<string, object?>? ContractFieldJson(ContractField field) => new() {
        ["role"] = field.Origin.Role.ToString(),
        ["identity"] = field.Origin.Identity,
        ["name"] = field.Name,
        ["member"] = field.Origin.Member,
        ["type"] = new {
            typeSystem = field.Type.TypeSystem,
            name = field.Type.Name,
            family = field.Type.Family.ToString(),
        },
        ["bounds"] = new {
            length = field.Bounds.Length,
            unit = field.Bounds.Unit.ToString(),
            precision = field.Bounds.Precision,
            scale = field.Bounds.Scale,
        },
        ["nullability"] = field.Nullability.ToString(),
        ["column"] = field.Origin.Column is { } column ? new {
            owner = column.Owner,
            table = column.Table,
            column = column.Column,
        } : null,
    };

    private static Dictionary<string, object?>? DataContractReferenceJson(DataContractReference? reference) {
        if (reference is null)
            return null;
        var json = new Dictionary<string, object?> {
            ["language"] = reference.Language,
            ["packageId"] = reference.PackageId,
            ["root"] = reference.Root,
            ["role"] = reference.Role.ToString(),
            ["identity"] = reference.Identity,
            ["member"] = reference.Member,
            ["file"] = reference.Document,
        };
        if (reference.Span is SourceRange range) {
            json["offset"] = range.Offset;
            json["length"] = range.Length;
        }
        else {
            json["line"] = reference.Span?.Line;
            json["column"] = reference.Span?.Column;
            json["endLine"] = reference.Span?.EndLine;
            json["endColumn"] = reference.Span?.EndColumn;
        }
        return json;
    }

    private static string DataContractDetail(AnalysisFinding finding) {
        var parts = new List<string> { $"dimension={finding.ContractDimension}" };
        if (TableOf(finding) is { } table)
            parts.Add($"table={table}");
        if (ColumnOf(finding) is { } column)
            parts.Add($"column={column}");
        if (finding.ContractLocal is { } local)
            parts.Add("local[" + ContractFieldDetail(local) + "]");
        if (finding.ContractRemote is { } remote)
            parts.Add("remote[" + ContractFieldDetail(remote) + "]");
        if (finding.ContractCounterpart is { } counterpart)
            parts.Add($"counterpart={ReferenceDetail(counterpart)}");
        if (finding.ContractProvider is { } provider)
            parts.Add($"provider={ReferenceDetail(provider)}");
        return string.Join(' ', parts);
    }

    private static string ContractFieldDetail(ContractField field) =>
        $"role={field.Origin.Role} identity={field.Origin.Identity} type={field.Type.TypeSystem}.{field.Type.Name} "
        + $"family={field.Type.Family} bounds=length:{FormatNullable(field.Bounds.Length)},unit:{field.Bounds.Unit},"
        + $"precision:{FormatNullable(field.Bounds.Precision)},scale:{FormatNullable(field.Bounds.Scale)} "
        + $"nullability={field.Nullability}";

    private static string ReferenceDetail(DataContractReference reference) =>
        $"{reference.Language}:{reference.PackageId}:{reference.Role}:{reference.Identity}"
        + (reference.Document is null ? "" : $"@{reference.Document}")
        + (reference.Span is { } span ? $"@{span.Line}:{span.Column}" : "");

    private static string FormatNullable(int? value) =>
        value is { } number ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) : "unknown";

    private static string ConversionDetail(AnalysisFinding finding) {
        var text = $"{finding.SourceType} -> {finding.TargetType} [{(finding.IsImplicit == true ? "implicit" : "explicit")}]";
        if (finding.Method is not null)
            text += $" via {finding.Method}";
        if (finding.Constant is not null)
            text += $" = {finding.Constant}";
        return text;
    }

    private static string FailureDetail(AnalysisFinding finding) {
        var parts = new List<string>();
        if (finding.Handler is { } handler)
            parts.Add($"handler[{string.Join(",", handler.ExceptionNames)} catchesAll={handler.CatchesAll} filter={handler.HasFilter} empty={handler.BodyEmpty} outcome={handler.Outcome}]");
        if (finding.Propagation is { } propagation)
            parts.Add($"propagation={propagation}");
        if (finding.Crossing is { } crossing)
            parts.Add($"crossing[crossesCall={crossing.CrossesCall} callee={crossing.Callee ?? "-"} boundary={crossing.Boundary ?? "-"} condition={crossing.Condition ?? "-"}]");
        if (finding.Transaction is { } transaction)
            parts.Add($"transaction[{transaction.Action}{(transaction.Savepoint is null ? "" : " " + transaction.Savepoint)}]");
        return parts.Count == 0 ? "-" : string.Join("; ", parts);
    }

    private static string Printable(string line) => line.Any(IsControl)
        ? string.Concat(line.Select(static character => IsControl(character) ? $"\\u{(int)character:X4}" : character.ToString()))
        : line;

    private static bool IsControl(char character) => char.IsControl(character) || character is '\u2028' or '\u2029';

    private static string Position(SourceSpan span) => span is SourceRange range
        ? $"{range.Document}@{range.Offset}+{range.Length}"
        : $"{span.Document}:{span.Line}:{span.Column}-{span.EndLine}:{span.EndColumn}";

    private static OrderedDictionary<string, int> Count(IEnumerable<string> names) => new(names.CountBy(static name => name)
        .OrderByDescending(static pair => pair.Value).ThenBy(static pair => pair.Key, StringComparer.Ordinal));
}
