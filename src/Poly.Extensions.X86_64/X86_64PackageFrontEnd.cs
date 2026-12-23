using System.Reflection;
using System.Security.Cryptography;

using Poly.AbstractSyntax.Analysis;
using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.X86_64;

/// <summary>
/// Reads ELF64 little-endian x86-64 SysV executables and objects and states the width conversions in their
/// symbol-delimited executable ranges: implicit zero-extension, sign-extension, truncation, partial-register writes,
/// address-size truncation and accumulator widening. Only the fenced subset is lowered to the internal analysis-only
/// syntax tree; every other instruction or undecodable byte is a ledger entry at its byte offset.
/// </summary>
public sealed class X86_64PackageFrontEnd : ISourcePackageFrontEnd {
    /// <summary><c>true</c> to report the conversions explicit instructions write (<c>movzx</c>, <c>movsx</c>,
    /// <c>movsxd</c>, truncating <c>lea</c>) too. Default: <c>false</c>.</summary>
    public const string IncludeExplicitOption = "IncludeExplicit";

    internal const string LanguageName = "x86_64";

    private static readonly string Producer = "x86_64-poly@" + typeof(X86_64PackageFrontEnd).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    public string Language => LanguageName;

    public IngestResult Ingest(SourcePackageRequest request, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(request);
        var includeExplicit = ReadOptions(request);
        var ledger = new List<CoverageLedgerEntry>();
        var documents = new List<SourceDocument>();
        var decoded = new List<X86DecodedFunction>();
        var members = 0;

        foreach (var path in request.Documents) {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] bytes;
            try {
                bytes = File.ReadAllBytes(Path.Combine(request.Root, path));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
                ledger.Add(new(CoverageEntryKind.DocumentNotRead, X86Reason.Document,
                    exception is FileNotFoundException or DirectoryNotFoundException ? "not-found" : "unreadable", path));
                continue;
            }
            var image = Elf64Reader.Read(bytes, path, out var failure);
            if (image is null) {
                ledger.Add(new(CoverageEntryKind.DocumentNotRead, X86Reason.Document, failure!, path));
                continue;
            }
            documents.Add(new(path, Convert.ToHexStringLower(SHA256.HashData(bytes))));
            ledger.AddRange(image.Entries);

            foreach (var function in image.Functions) {
                cancellationToken.ThrowIfCancellationRequested();
                members++;
                var supported = new List<X86Instruction>();
                using var decoder = X86Backend.Shared.Open(bytes, (int)function.Offset, (int)function.Length, function.Address);
                while (decoder.Position < function.Length) {
                    var at = decoder.Position;
                    if (!decoder.TryDecode(out var instruction)) {
                        for (var offset = at; offset < function.Length; offset++) {
                            ledger.Add(new(CoverageEntryKind.ConstructNotWalked, X86Reason.Byte, X86Reason.UndecodableByte,
                                path, new SourceRange(path, function.Offset + offset, 1), function.Name));
                        }
                        break;
                    }
                    var absolute = instruction with { Offset = function.Offset + instruction.Offset };
                    if (absolute.IsSupported) {
                        supported.Add(absolute);
                    }
                    else {
                        var missesMnemonic = absolute.Unsupported == X86UnsupportedReason.UnsupportedMnemonic;
                        ledger.Add(new(CoverageEntryKind.ConstructNotWalked,
                            missesMnemonic ? absolute.RawMnemonic : absolute.RawCode,
                            missesMnemonic ? X86Reason.UnsupportedMnemonic : X86Reason.UnsupportedOpcode,
                            path, new SourceRange(path, absolute.Offset, absolute.Length), function.Name));
                    }
                }
                decoded.Add(new X86DecodedFunction(path, function, supported));
            }
        }

        var lowered = X86Lowering.Lower(decoded);
        var facts = ExecutionStack.RunOnParseStack(() => {
            var analysis = new AnalyzerBuilder().AddAnalyzer(new X86Binder(lowered.Types, lowered.Sites)).UseConversionMetadata().Build()
                .Analyze(lowered.Root, settings: AnalysisSettings.Default.With<ITypeSystem>(X86TypeSystem.Shared));
            var facts = new List<ConversionFact>();
            foreach (var conversion in analysis.GetConversions()) {
                if (conversion.Kind is ConversionKind.Identity or ConversionKind.ReferenceOrBoxing)
                    continue;
                if (conversion.IsExplicit && !includeExplicit)
                    continue;
                var site = analysis.GetMetadata<X86SiteMetadata>(conversion.Node)
                    ?? analysis.GetMetadata<X86SiteMetadata>(analysis.GetEffectiveNode(conversion.Node))
                    ?? throw new InvalidOperationException($"The conversion on node {conversion.Node.Id} has no x86_64 site.");
                facts.Add(ConversionFactAdapter.From(conversion, X86TypeSystem.Shared, LanguageName,
                    site.Span, site.Site, site.Member));
            }
            return facts;
        });
        return new(new SourcePackage(request.Id, LanguageName, request.Root, request.Revision, documents), Producer, facts,
            new CoverageLedger(ledger), members);
    }

    private static bool ReadOptions(SourcePackageRequest request) {
        var includeExplicit = false;
        foreach (var (name, value) in request.Options) {
            switch (name) {
                case IncludeExplicitOption:
                    if (!bool.TryParse(value, out includeExplicit))
                        throw new ArgumentException($"'{value}' is not a value of the option '{name}'.", nameof(request));
                    break;
                default:
                    throw new ArgumentException($"x86_64 has no option '{name}'.", nameof(request));
            }
        }
        return includeExplicit;
    }
}
