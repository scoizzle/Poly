using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;
using Poly.Hosting.Conversions;

namespace Poly.Hosting.Review;

internal sealed record ReviewOutlineItem(
    string File,
    int? Line,
    int? Column,
    int? EndLine,
    int? EndColumn,
    string Kind,
    string Name,
    string Signature,
    string? Container,
    bool? IsBoundary = null,
    string? BoundaryReason = null,
    bool? RequiresCycleBackstop = null,
    bool? CycleTerminationProven = null,
    IReadOnlyList<string>? SubscriberSteps = null,
    string? ProducerAggregateRoot = null,
    bool? CrossesAggregateBoundary = null,
    IReadOnlyList<string>? CrossAggregateWrites = null,
    string? SiteKind = null,
    string? EntityName = null,
    string? ActionName = null,
    string? StageName = null,
    string? GuardName = null,
    string? FactName = null,
    string? ElementPath = null,
    string? ReasonKind = null,
    string? Message = null,
    string? SqlPredicate = null,
    IReadOnlyList<string>? EntryGuards = null,
    IReadOnlyList<string>? HoistedInvariants = null,
    IReadOnlyList<string>? ValidationParameters = null,
    IReadOnlyList<string>? ValidationShapes = null,
    string? ReadRoots = null,
    IReadOnlyList<string>? CrossDomainReads = null,
    IReadOnlyList<string>? Bindings = null,
    IReadOnlyList<string>? IncludePaths = null,
    IReadOnlyList<string>? RootPlans = null,
    string? Shape = null,
    string? SplitReason = null,
    string? SplitExplanation = null,
    IReadOnlyList<string>? CollectionIncludes = null,
    bool? ProjectsAggregateFacts = null,
    IReadOnlyList<string>? ProjectedFactParameters = null,
    IReadOnlyList<string>? FactDecisions = null,
    IReadOnlyList<string>? HydrationPaths = null,
    IReadOnlyList<string>? FactHydrationPaths = null,
    IReadOnlyList<string>? GuardHydrationPaths = null,
    IReadOnlyList<string>? FullHydrationPaths = null,
    IReadOnlyList<string>? NormalizedDateTimes = null,
    int? CollectionBranchCount = null,
    long? FanOut = null,
    long? EstimatedRows = null,
    bool? Lowerable = null,
    bool? IncludeRelationship = null,
    string? LoadedRowsFallback = null);

internal static class ReviewCommandSupport {
    internal const string TextFormat = "text";
    internal const string JsonFormat = "json";

    internal static string Format(System.CommandLine.ParseResult parseResult, System.CommandLine.Option<string[]> option) =>
        PolyCommand.LastValue(parseResult, option) ?? TextFormat;

    internal static int UsageError(TextWriter stderr, string message) {
        stderr.WriteLine($"poly: {message}");
        return 1;
    }

    internal static async Task<SourcePackageRequest> CSharpRequestAsync(PackageInput input, CancellationToken cancellationToken) {
        var (language, request) = await input.ToRequestAsync(cancellationToken);
        if (language != PackageInput.CSharp)
            throw new PackageInputException($"{input.Path}: this command reads C# source packages, not {language}.");
        return request;
    }

    private static readonly JsonSerializerOptions OutlineJsonOptions = new(Poly.Hosting.Analyze.AnalyzeReport.JsonOptions) {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    internal static string OutlineJson(IReadOnlyList<ReviewOutlineItem> items) {
        var json = items.Select(static item => new {
            file = item.File,
            line = item.Line,
            column = item.Column,
            endLine = item.EndLine,
            endColumn = item.EndColumn,
            kind = item.Kind,
            name = item.Name,
            signature = item.Signature,
            container = item.Container,
            commitGroup = item.Kind == "commit-group" ? item.Name : null,
            producerAggregateRoot = item.ProducerAggregateRoot,
            isBoundary = item.IsBoundary,
            boundaryReason = item.BoundaryReason,
            crossesAggregateBoundary = item.CrossesAggregateBoundary,
            crossAggregateWrites = item.CrossAggregateWrites,
            requiresCycleBackstop = item.RequiresCycleBackstop,
            cycleTerminationProven = item.CycleTerminationProven,
            subscriberSteps = item.SubscriberSteps,
            siteKind = item.SiteKind,
            entityName = item.EntityName,
            actionName = item.ActionName,
            stageName = item.StageName,
            guardName = item.GuardName,
            factName = item.FactName,
            elementPath = item.ElementPath,
            reasonKind = item.ReasonKind,
            message = item.Message,
            sqlPredicate = item.SqlPredicate,
            entryGuards = item.EntryGuards,
            hoistedInvariants = item.HoistedInvariants,
            validationParameters = item.ValidationParameters,
            validationShapes = item.ValidationShapes,
            readRoots = item.ReadRoots,
            crossDomainReads = item.CrossDomainReads,
            bindings = item.Bindings,
            includePaths = item.IncludePaths,
            rootPlans = item.RootPlans,
            shape = item.Shape,
            splitReason = item.SplitReason,
            splitExplanation = item.SplitExplanation,
            collectionIncludes = item.CollectionIncludes,
            projectsAggregateFacts = item.ProjectsAggregateFacts,
            projectedFactParameters = item.ProjectedFactParameters,
            factDecisions = item.FactDecisions,
            hydrationPaths = item.HydrationPaths,
            factHydrationPaths = item.FactHydrationPaths,
            guardHydrationPaths = item.GuardHydrationPaths,
            fullHydrationPaths = item.FullHydrationPaths,
            normalizedDateTimes = item.NormalizedDateTimes,
            collectionBranchCount = item.CollectionBranchCount,
            fanOut = item.FanOut,
            estimatedRows = item.EstimatedRows,
            lowerable = item.Lowerable,
            includeRelationship = item.IncludeRelationship,
            loadedRowsFallback = item.LoadedRowsFallback,
        });
        return JsonSerializer.Serialize(json, OutlineJsonOptions) + "\n";
    }

    internal static string OutlineText(IReadOnlyList<ReviewOutlineItem> items) {
        var text = new StringBuilder();
        foreach (var item in items) {
            var position = item.Line is { } line
                ? $"{item.File}:{line}:{item.Column ?? 1}"
                : item.File;
            text.Append(position).Append("  ").Append(item.Kind).Append("  ").Append(item.Signature).Append('\n');
        }
        return text.ToString();
    }

    internal static ReviewOutlineItem ToReviewItem(CSharpOutlineItem item) =>
        new(item.File, item.Line, item.Column, item.EndLine, item.EndColumn, item.Kind, item.Name, item.Signature, item.Container);

    internal static string PolyFileLabel(string file) => file;
}
