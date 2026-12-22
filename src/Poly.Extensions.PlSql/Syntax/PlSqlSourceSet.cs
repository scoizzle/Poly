using System.Collections.Immutable;

using Poly.AbstractSyntax.Analysis;
using Poly.Extensions.Ingestion;

namespace Poly.Extensions.PlSql.Syntax;

/// <summary>A subprogram's declaration and the document that holds it.</summary>
internal sealed record PlSqlMemberDeclaration(PlSqlDocument Document, PlSqlSubprogram Subprogram);

/// <summary>
/// A subprogram of the source set: its declaration in the package specification, its body, or both. All names are folded;
/// <paramref name="Name"/> of a nested subprogram is <c>OUTER.INNER</c>.
/// </summary>
/// <param name="Package">The package with its schema when the source states one, or null for a standalone subprogram.</param>
/// <param name="IsPublic">True when code outside the package can call it: the specification declares it, or it stands alone.</param>
/// <param name="LocalTo">The body whose code alone can see it; null when it is not nested. Two bodies may each have one of the same name.</param>
internal sealed record PlSqlMember(
    string? Package, string Name, bool IsPublic, PlSqlMemberDeclaration? Specification, PlSqlMemberDeclaration? Body, PlSqlBody? LocalTo) {
    /// <summary>The header callers compile against. The specification's, because it holds the defaults.</summary>
    public PlSqlSubprogramHeader Header => (Specification ?? Body ?? throw new UnreachableException("A member without a declaration.")).Subprogram.Header;
}

/// <summary>A package's specification, its body, or both, each with the document that holds it.</summary>
internal sealed record PlSqlPackageUnits(PlSqlDocument? SpecificationDocument, PlSqlPackage? Specification, PlSqlDocument? BodyDocument, PlSqlPackage? Body);

/// <summary>
/// Documents read together. Specifications and bodies are joined by name and parameters after every document is read, so
/// neither the order of the documents nor how the source is split between them matters.
/// </summary>
internal sealed class PlSqlSourceSet {
    private PlSqlSourceSet(
        ImmutableArray<PlSqlDocument> documents, ImmutableArray<PlSqlPackageUnits> packages, ImmutableArray<PlSqlMember> members, CoverageLedger coverage) {
        Documents = documents;
        Packages = packages;
        Members = members;
        Coverage = coverage;
    }

    /// <summary>In path order.</summary>
    public ImmutableArray<PlSqlDocument> Documents { get; }
    public ImmutableArray<PlSqlPackageUnits> Packages { get; }
    public ImmutableArray<PlSqlMember> Members { get; }
    public CoverageLedger Coverage { get; }

    public static PlSqlSourceSet Read(IEnumerable<(string Path, string Text)> documents) {
        ArgumentNullException.ThrowIfNull(documents);
        return ExecutionStack.RunOnParseStack(() =>
            Join([.. documents.OrderBy(static document => document.Path, StringComparer.Ordinal)
                .Select(static document => PlSqlReader.Read(document.Path, document.Text))]));
    }

    private sealed record Site(PlSqlDocument Document, PlSqlSubprogramSite Found) {
        public PlSqlMemberDeclaration Declaration => new(Document, Found.Subprogram);
        public bool HasBody => Found.Subprogram.Body is not null;
    }

    private static PlSqlSourceSet Join(ImmutableArray<PlSqlDocument> documents) {
        var members = ImmutableArray.CreateBuilder<PlSqlMember>();
        var entries = documents.SelectMany(static document => document.Entries).ToList();

        var packages = new List<(PlSqlDocument Document, PlSqlPackage Package)>();
        foreach (var document in documents) {
            foreach (var unit in document.Units) {
                if (unit is PlSqlPackage package)
                    packages.Add((document, package));
            }
            var loose = SitesOf(document, null);
            foreach (var site in loose.Where(static site => !site.Found.IsNested))
                AddOwn(null, site);
            AddDefined(null, [.. loose.Where(static site => site.Found.IsNested)]);
        }

        var joined = ImmutableArray.CreateBuilder<PlSqlPackageUnits>();
        var bodies = packages.Where(static found => found.Package.IsBody).ToList();
        foreach (var (document, specification) in packages.Where(static found => !found.Package.IsBody)) {
            // A body without a specification is no entry: every member in it is still read, so nothing is left out.
            var at = bodies.FindIndex(body => IsSamePackage(specification, body.Package));
            JoinPackage(document, specification, at < 0 ? null : bodies[at].Document, at < 0 ? null : bodies[at].Package);
            if (at >= 0)
                bodies.RemoveAt(at);
        }
        foreach (var (document, body) in bodies)
            JoinPackage(null, null, document, body);
        return new(documents, joined.ToImmutable(), members.ToImmutable(), new CoverageLedger(entries));

        void JoinPackage(PlSqlDocument? specificationDocument, PlSqlPackage? specification, PlSqlDocument? bodyDocument, PlSqlPackage? body) {
            joined.Add(new(specificationDocument, specification, bodyDocument, body));
            var package = specification?.Name is { } stated && (body?.Name is not { } other || stated.Parts.Length >= other.Parts.Length)
                ? stated.Folded : body?.Name?.Folded;
            var declared = specification is null ? [] : SitesOf(specificationDocument!, specification);
            var defined = body is null ? [] : SitesOf(bodyDocument!, body);
            var bodies = defined.Where(static site => site.HasBody).ToList();

            // Exact pairs first, so a header that was not read cannot take another overload's body.
            var pairs = new Dictionary<Site, Site>(ReferenceEqualityComparer.Instance);
            foreach (var exactly in new[] { true, false }) {
                foreach (var site in declared.Where(site => !site.HasBody && !pairs.ContainsKey(site))) {
                    var at = bodies.FindIndex(candidate => IsSameMember(site, candidate, exactly));
                    if (at >= 0) {
                        pairs.Add(site, bodies[at]);
                        bodies.RemoveAt(at);
                    }
                }
            }
            foreach (var site in declared) {
                members.Add(new(package, site.Found.Name, IsPublic: !site.Found.IsNested, site.Declaration,
                    pairs.TryGetValue(site, out var pair) ? pair.Declaration : null, site.Found.LocalTo));
                if (pair is null && !site.HasBody && body is not null && !body.Body.Declarations.Any(declaration => MayDeclare(declaration, site.Found.Name)))
                    AddMissingBody(package, site);
            }
            var paired = pairs.Values.ToHashSet(ReferenceEqualityComparer.Instance);
            AddDefined(package, defined, paired);
        }

        // Subprograms outside a specification. A forward declaration is the same member as its definition.
        void AddDefined(string? package, List<Site> defined, HashSet<object?>? paired = null) {
            var bodies = defined.Where(static site => site.HasBody).ToLookup(static site => site.Found.Name);
            foreach (var site in defined) {
                if (site.HasBody ? paired?.Contains(site) != true : !bodies[site.Found.Name].Any(body => IsSameMember(site, body, exactly: true) || IsSameMember(site, body, exactly: false)))
                    AddOwn(package, site);
            }
        }

        void AddOwn(string? package, Site site) {
            members.Add(new(package, site.Found.Name, IsPublic: package is null && !site.Found.IsNested, null, site.Declaration, site.Found.LocalTo));
            if (!site.HasBody)
                AddMissingBody(package, site);
        }

        void AddMissingBody(string? package, Site site) {
            // A header that was not read has its own entry, and whether it had a body is part of what that one covers.
            if (site.Found.Subprogram.Header.IsRead)
                entries.Add(new(PlSqlReason.MissingBody.Kind, PlSqlReason.MissingBody.Construct, PlSqlReason.MissingBody.Code, site.Document.Path,
                    site.Document.SpanOf(site.Found.Subprogram.Range), package is null ? site.Found.Name : $"{package}.{site.Found.Name}"));
        }
    }

    /// <summary>Whether an unread part of a package body, which has its own entry, may be the declaration of a member.</summary>
    private static bool MayDeclare(PlSqlDeclaration declaration, string member) => declaration switch {
        PlSqlUnreadDeclaration unread => unread.Name?.Folded == member,
        PlSqlSubprogram { Header.IsRead: false } subprogram => subprogram.Header.Name is not { } name || name.Folded == member,
        _ => false,
    };

    /// <summary>One side may leave the schema out.</summary>
    private static bool IsSamePackage(PlSqlPackage specification, PlSqlPackage body) =>
        specification.Name is { } left && body.Name is { } right && left.Parts[^1].Folded == right.Parts[^1].Folded
        && (left.Parts.Length == 1 || right.Parts.Length == 1 || left.Folded == right.Folded);

    private static List<Site> SitesOf(PlSqlDocument document, PlSqlPackage? package) =>
        [.. document.Subprograms.Where(site => ReferenceEquals(site.Package, package)).Select(site => new Site(document, site))];

    /// <summary>The same name and the same written parameters; when not <paramref name="exactly"/>, one header may be unread.</summary>
    private static bool IsSameMember(Site left, Site right, bool exactly) {
        var (a, b) = (left.Found.Subprogram.Header, right.Found.Subprogram.Header);
        if (left.Found.Name != right.Found.Name || a.IsFunction != b.IsFunction || !ReferenceEquals(left.Found.LocalTo, right.Found.LocalTo))
            return false;
        if (!a.IsRead || !b.IsRead)
            return !exactly;
        return exactly && a.Parameters.Length == b.Parameters.Length
            && a.Parameters.Zip(b.Parameters).All(pair => pair.First.Name.Folded == pair.Second.Name.Folded && pair.First.Mode == pair.Second.Mode
                && HasSameTokens(left.Document, pair.First.Type.Range, right.Document, pair.Second.Type.Range));
    }

    internal static bool HasSameTokens(PlSqlDocument left, TokenRange a, PlSqlDocument right, TokenRange b) {
        if (a.Length != b.Length)
            return false;
        for (var i = 0; i < a.Length; i++) {
            var (first, second) = (left.Tokens[a.Start + i], right.Tokens[b.Start + i]);
            var isName = first.IsName && second.IsName;
            if (isName ? first.Folded() != second.Folded() : first.Kind != second.Kind || !first.Text.Equals(second.Text, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }
}
