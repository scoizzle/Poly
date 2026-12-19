// C# emit path: module printing and contributed artifacts (moved out of DomainModeling).

using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Runtime.Support;

namespace Poly.Extensions.CSharp;

/// <summary>The single-unit C# source, or the VM's refusal messages.</summary>
public union SingleUnitResult(GeneratedSource, EmitRefusal);

/// <summary>The one compilation unit a domain lowers and prints to.</summary>
public sealed record GeneratedSource(string Source);

/// <summary>The VM analysis error messages that refused an emit.</summary>
public sealed record EmitRefusal(IReadOnlyList<string> Errors);

/// <summary>C# naming rules the emission path and generated host files share.</summary>
public static class CSharpEmit {
    /// <summary>The domain's C# namespace: its name, when every dot-separated segment is an ASCII
    /// identifier that is not a C# keyword and the first is not <c>Poly</c> or <c>System</c>. Anything
    /// else fails closed: keyword and non-ASCII names are rejected until E-10 (@-escaping).</summary>
    public static string CSharpNamespace(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        var name = domain.Name;
        var segments = name.Split('.');
        foreach (var segment in segments) {
            if (!CSharpWriter.IsIdentifierSegment(segment))
                throw RefusedNamespace(name, $"segment '{segment}' is not an ASCII C# identifier");
            if (CSharpWriter.IsKeyword(segment))
                throw RefusedNamespace(name, $"segment '{segment}' is a C# keyword");
        }
        if (segments[0] is "Poly" or "System")
            throw RefusedNamespace(name, $"'{segments[0]}' is reserved for the generated runtime namespaces");
        return name;
    }

    private static InvalidOperationException RefusedNamespace(string name, string reason) =>
        new($"Domain '{name}' cannot name a C# namespace: {reason}. Keyword and non-ASCII names are rejected until E-10 escapes them.");

    /// <summary>A host file (global scope, <c>using &lt;ns&gt;;</c>) sees the global <c>Program</c>, the domain's
    /// own root namespace and every type its other usings import (an entity named <c>Task</c> is ambiguous with
    /// <c>System.Threading.Tasks.Task</c>) ahead of or beside a using-imported domain type, so a generated domain type is
    /// spelled <c>&lt;ns&gt;.&lt;name&gt;</c> there, with a keyword name escaped (<c>&lt;ns&gt;.@event</c>). Any other
    /// name stays bare: a CLR type, and a library primitive such as the temporal <c>DateTime</c>, which is no generated type.</summary>
    public static string QualifyForHost(Domain domain, string typeName) =>
        domain.Types.Any(t => t is not Poly.DomainModeling.Ontology.PrimitiveType && t.Name == typeName)
            ? CSharpNamespace(domain) + "." + (CSharpWriter.IsKeyword(typeName) ? "@" + typeName : typeName)
            : typeName;
}

/// <summary>C# emission extensions on the platform-neutral session.</summary>
public static class DomainSessionEmitExtensions {
    private const string VmAnalysisReportType = "vm-analysis-report";
    private const string EmitProducer = "Emit";
    private const string EntityType = "entity";
    private const string ScaffoldingType = "scaffolding";

    /// <summary>
    /// Entity-module C# files from the lowered module, then each new
    /// <see cref="ContributedFile"/> from <see cref="DomainSession.Artifacts"/>. The writer consumes
    /// the <see cref="CompiledDomain"/> from <see cref="DomainSession.Compile"/>. VM analysis of the
    /// module runs once for a domain, its domain analysis, and that module reference
    /// on this session. Contributors run once per call, against that call's catalog,
    /// so a second Emit of the same compilation lists each host file once.
    /// </summary>
    public static IReadOnlyList<(string FileName, string Source)> Emit(
        this DomainSession session, Domain domain, CleanAnalysis analysis) {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        session.RequireCoreLoaded();
        var ns = CSharpEmit.CSharpNamespace(domain);
        var files = new List<(string FileName, string Source)>();
        var (writer, catalog) = LowerAndPrint(session, domain, analysis);
        // Files come in registration order: entities in domain order, then the scaffolding.
        // Snapshot first: registering a file appends to the catalog being enumerated.
        var entityTrees = catalog.Artifacts.Where(a => a.Descriptor.Id.Type == EntityType).ToList();
        foreach (var tree in entityTrees) {
            var entityName = tree.Descriptor.Id.Segments[^1];
            // Host top-level statements are global Program, so an entity of that name keeps its
            // class name but lands in Program.Entity.cs: the file name is deduped against the host Program.cs.
            AddPrintedFile(
                catalog,
                domain,
                files,
                entityName == "Program" ? "Program.Entity.cs" : $"{entityName}.cs",
                writer.Write(Unit(ns, TypesOf(tree))),
                tree);
        }
        var scaffolding = catalog.Find(ArtifactId.Create([domain.Name], ScaffoldingType))!;
        var scaffoldingTypes = TypesOf(scaffolding);
        // An empty types file is the nullable header alone (R-03 / O-R2(a)): no banner, no namespace.
        var scaffoldingSource = scaffoldingTypes.Count == 0
            ? writer.Write(scaffoldingTypes)
            : writer.Write(Unit(ns, scaffoldingTypes));
        AddPrintedFile(catalog, domain, files, "Poly.Types.cs", scaffoldingSource, scaffolding);
        var runtimeUnit = Unit("Poly.Runtime", RuntimeSupport.Types, SupportUsings);
        var runtimeTree = GeneratedTree.Create(domain, "Poly.Runtime.cs", runtimeUnit, EmitProducer);
        catalog.Register(runtimeTree);
        var runtimeSource = writer.Write(runtimeUnit);
        files.Add(("Poly.Runtime.cs", runtimeSource));
        catalog.Register(ContributedFile.Create(
            domain, "Poly.Runtime.cs", runtimeSource, EmitProducer, [runtimeTree.Descriptor.Id]));
        RegisterContributedArtifacts(session, domain, analysis.Result, catalog, files);
        DomainSession.RegisterCatalogReferenceReport(catalog, domain, EmitProducer);
        return files;
    }

    /// <summary>
    /// The whole module as <b>one</b> compilation unit: one banner, one <c>#nullable enable</c>, the merged
    /// using set, one file-scoped namespace, then every entity and the scaffolding types in emission order.
    /// It is the single-file form of <see cref="Emit"/>'s per-entity units, for a consumer that saves the
    /// C# export as one <c>.cs</c> file (#489): a <c>using</c> after a type, or a second file-scoped
    /// namespace, is CS1529/CS8954.
    /// </summary>
    public static string EmitSingleUnit(this DomainSession session, Domain domain, CleanAnalysis analysis) {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        session.RequireCoreLoaded();
        var ns = CSharpEmit.CSharpNamespace(domain);
        var (writer, catalog) = LowerAndPrint(session, domain, analysis);
        var types = catalog.Artifacts
            .Where(static a => a.Descriptor.Id.Type is EntityType or ScaffoldingType)
            .SelectMany(TypesOf)
            .ToList();
        var source = WriteBlockUnit(writer, [(ns, types), ("Poly.Runtime", RuntimeSupport.Types)], SupportUsings);
        DomainSession.RegisterCatalogReferenceReport(catalog, domain, EmitProducer);
        return source;
    }

    /// <summary>
    /// <see cref="EmitSingleUnit"/> as a result: the refusal case when the VM refuses the lowered module,
    /// carrying every error message. The catalog and the VM report stay on the session for inspection, as
    /// the throwing form leaves them.
    /// </summary>
    public static SingleUnitResult TryEmitSingleUnit(this DomainSession session, Domain domain, CleanAnalysis analysis) {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        session.RequireCoreLoaded();
        // A domain name that is not a C# namespace is the domain's own refusal, not the VM's: it still throws.
        var ns = CSharpEmit.CSharpNamespace(domain);
        switch (TryLowerAndPrint(session, domain, analysis)) {
            case EmitRefusal refusal:
                return refusal;
            case LoweredPrint printed:
                var types = printed.Catalog.Artifacts
                    .Where(static a => a.Descriptor.Id.Type is EntityType or ScaffoldingType)
                    .SelectMany(TypesOf)
                    .ToList();
                var source = WriteBlockUnit(printed.Writer, [(ns, types), ("Poly.Runtime", RuntimeSupport.Types)], SupportUsings);
                DomainSession.RegisterCatalogReferenceReport(printed.Catalog, domain, EmitProducer);
                return new GeneratedSource(source);
        }
        throw new UnreachableException("Unreachable lower/print outcome.");
    }

    /// <summary>A lowered-and-printed module, or the VM refusal that stopped it.</summary>
    private union LoweredPrintResult(LoweredPrint, EmitRefusal);

    private sealed record LoweredPrint(CSharpWriter Writer, ArtifactCatalog Catalog);

    /// <summary>
    /// The preamble both printing paths share: lower to this call's own catalog, compile, register the VM
    /// analysis report, and refuse a module the VM rejects (leaving the reference report registered, as
    /// before). Returns the writer bound to that analysis and the catalog it printed from.
    /// </summary>
    private static (CSharpWriter Writer, ArtifactCatalog Catalog) LowerAndPrint(
        DomainSession session, Domain domain, CleanAnalysis analysis) =>
        TryLowerAndPrint(session, domain, analysis) switch {
            LoweredPrint printed => (printed.Writer, printed.Catalog),
            EmitRefusal refusal => throw new InvalidOperationException(
                refusal.Errors.Count > 0 ? refusal.Errors[0] : "VM analysis reported errors."),
        };

    /// <summary>
    /// The shared body of <see cref="LowerAndPrint"/>: a refused module is a refusal case with the VM's
    /// error messages, after the refusal report is registered on this call's catalog.
    /// </summary>
    private static LoweredPrintResult TryLowerAndPrint(
        DomainSession session, Domain domain, CleanAnalysis analysis) {
        var (_, lowered) = session.LowerToCatalog(domain, analysis);
        session.ArtifactCatalog = lowered;
        var compiled = session.Compile(domain, analysis);
        RegisterVmAnalysisReport(lowered, domain, compiled.VmAnalysis);
        var errors = new List<string>(compiled.VmAnalysis.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.Message));
        if (errors.Count > 0) {
            // A refused Emit leaves the new catalog on the session (and the VM report
            // above) so the failure is inspectable; the reference report is normally
            // registered after printing.
            DomainSession.RegisterCatalogReferenceReport(lowered, domain, EmitProducer);
            return new EmitRefusal(errors);
        }
        return new LoweredPrint(new CSharpWriter(compiled.VmAnalysis), lowered);
    }

    /// <summary>
    /// Runs each <see cref="DomainSession.Artifacts"/> contributor once and registers what it
    /// returns. A contributed text file whose name is not already in
    /// <paramref name="files"/> is appended. The artifact is stored as returned.
    /// </summary>
    private static void RegisterContributedArtifacts(
        DomainSession session,
        Domain domain,
        AnalysisResult analysis,
        ArtifactCatalog catalog,
        List<(string FileName, string Source)> files) {
        var seen = new HashSet<string>(files.Select(f => f.FileName), StringComparer.Ordinal);
        foreach (var contributor in session.Artifacts) {
            foreach (var artifact in contributor.Contribute(domain, analysis, catalog)) {
                catalog.Register(artifact);
                if (artifact.Descriptor.Id.Type != ContributedFile.Type)
                    continue;
                var name = ContributedFile.FileName(artifact);
                if (!seen.Add(name))
                    continue;
                files.Add((name, ContributedFile.Text(artifact)));
            }
        }
    }

    /// <summary>
    /// One <c>vm-analysis-report</c> per domain, from interpretation analysis of the
    /// whole lowered module. Always registered on Emit (empty when the analyzer
    /// reported nothing).
    /// </summary>
    private static void RegisterVmAnalysisReport(ArtifactCatalog catalog, Domain domain, AnalysisResult analysis) {
        catalog.DeclareType(VmAnalysisReportType, mayPointAt: []);
        var findings = analysis.Diagnostics
            .Select(d => new AnalysisFinding(
                d.Code,
                d.Severity,
                d.Message,
                DomainElementPath.Resolve(domain, d.Node)))
            .ToArray();
        catalog.Register(new Artifact(
            new ArtifactDescriptor(ArtifactId.Create([domain.Name], VmAnalysisReportType), EmitProducer),
            Payload: new AnalysisReport(findings)));
    }

    private static void AddPrintedFile(
        ArtifactCatalog catalog,
        Domain domain,
        List<(string FileName, string Source)> files,
        string fileName,
        string source,
        Artifact tree) {
        files.Add((fileName, source));
        catalog.Register(ContributedFile.Create(domain, fileName, source, EmitProducer, [tree.Descriptor.Id]));
    }

    private static readonly string[] SupportUsings = ["System.Diagnostics.CodeAnalysis"];

    private static CompilationUnitNode Unit(
        string ns, IReadOnlyList<TypeDefinitionNode> types, IReadOnlyList<string>? usings = null) =>
        new(usings ?? [], ns, types, null);

    private static string WriteBlockUnit(
        CSharpWriter writer,
        IReadOnlyList<(string Namespace, IReadOnlyList<TypeDefinitionNode> Types)> blocks,
        IReadOnlyList<string> usings) {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(usings);
        var printed = new List<(string Namespace, string Body)>();
        foreach (var (ns, types) in blocks) {
            if (types.Count == 0)
                continue;
            var unit = writer.Write(new CompilationUnitNode(usings, ns, types, null));
            var marker = $"\nnamespace {ns};\n\n";
            var at = unit.IndexOf(marker, StringComparison.Ordinal);
            if (at < 0)
                throw new InvalidOperationException($"The printed unit has no file-scoped namespace '{ns}'.");
            printed.Add((ns, Indent(unit[(at + marker.Length)..])));
        }
        var headerUnit = writer.Write(new CompilationUnitNode(
            usings, "Poly.BlockHeader", blocks.SelectMany(static block => block.Types).ToList(), null));
        const string headerMarker = "\nnamespace Poly.BlockHeader;\n\n";
        var headerAt = headerUnit.IndexOf(headerMarker, StringComparison.Ordinal);
        if (headerAt < 0)
            throw new InvalidOperationException("The printed unit has no block header namespace.");
        var header = headerUnit[..(headerAt + 1)];
        if (printed.Count == 0)
            return header.TrimEnd();
        var body = new StringBuilder();
        foreach (var (ns, blockBody) in printed) {
            body.Append("namespace ").Append(ns).Append('\n').Append("{\n");
            body.Append(blockBody);
            body.Append("\n\n}\n\n");
        }
        return (header + body.ToString().TrimEnd()).TrimEnd();
    }

    private static string Indent(string text) =>
        text.Length == 0
            ? text
            : string.Join("\n", text.Split('\n').Select(static line => line.Length == 0 ? line : "    " + line));

    private static IReadOnlyList<TypeDefinitionNode> TypesOf(Artifact tree) =>
        (IReadOnlyList<TypeDefinitionNode>)tree.Payload!;
}
