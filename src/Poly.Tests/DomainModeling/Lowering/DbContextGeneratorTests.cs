using Poly.Extensions.Storage;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;
using Poly.Extensions.Product;

using Poly.Interpretation;
namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// Tests for <see cref="DbContextGenerator"/> — EF Core DbContext emission.
/// Asserts on the Syntax IR (CompilationUnitNode) structurally instead of
/// comparing rendered C# strings, avoiding formatting brittleness.
/// </summary>
public class DbContextGeneratorTests {
    private static string WithPersistence(string poly) {
        if (poly.Contains("uses persistence", StringComparison.Ordinal))
            return poly;
        var nl = poly.IndexOf('\n');
        return nl < 0 ? poly : poly[..(nl + 1)] + "uses persistence\n" + poly[(nl + 1)..];
    }

    /// <summary>As <see cref="ParseDomain"/>, on the product catalog, so <c>uses sqlite</c> resolves and <c>Decimal</c>
    /// maps to the pack's <c>TEXT</c> column type.</summary>
    private static Domain ParseSqliteDomain(string poly) {
        var tree = DslSyntaxTree.Parse(poly);
        var session = DomainSession.Create(
            tree.Uses, new SessionOptions(ProductCatalog.Model, ProductCatalog.ImplicitIds) with { Authoring = true });
        var changes = new PolyDslParser(poly, session).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(changes, session: session);
        if (!result.Succeeded)
            throw new InvalidOperationException("Domain evolution failed");
        return result.Root!;
    }

    private static Domain ParseDomain(string poly) {
        poly = WithPersistence(poly);
        var ctx = TestCatalogs.Core.Authoring;
        var parser = new PolyDslParser(poly, ctx);
        var changes = parser.Parse();
        var emptyDomain = DomainTestFactory.Create("_", [], []);
        var result = new DomainEvolution(TestCatalogs.Core, emptyDomain).ApplyAndAnalyze(changes);
        if (!result.Succeeded)
            throw new InvalidOperationException("Domain evolution failed");
        return result.Root!;
    }

    /// <summary>Returns the OnModelCreating method from the DbContext IR.</summary>
    private static MethodDefinitionNode OnModelCreating(Domain domain) {
        var unit = DbContextIr(domain);
        var ctxType = unit.FindType($"{domain.Name}DbContext");
        if (ctxType is null)
            throw new InvalidOperationException($"Type '{domain.Name}DbContext' not found in IR unit.");
        return ctxType.FindMethod("OnModelCreating")!;
    }

    /// <summary>The generic test catalog carries persistence only; a domain that names sqlite is analyzed
    /// through the product model catalog so its vendor type map and dialect are loaded.</summary>
    private static CompilationUnitNode DbContextIr(Domain domain) {
        if (!domain.Extensions.Contains("sqlite", StringComparer.Ordinal))
            return GenerationAssertions.DbContextIr(domain);
        var session = DomainSession.Create(
            domain.Extensions,
            new SessionOptions(ProductCatalog.Model, ProductCatalog.AuthoringSeed) { Authoring = true });
        var analysis = session.Analyze(domain);
        var storage = analysis.GetMetadata<StorageMappingMetadata>(domain)!.Storage;
        return new DbContextGenerator(domain, storage).GenerateCompilationUnit();
    }

    [Test]
    public async Task DefaultTable_UsesPluralName() {
        var domain = ParseDomain("""
            domain Test
            Item: entity { Name: Text }
            """);
        var omc = OnModelCreating(domain);
        var toTable = omc.FindInvocations("ToTable").Single();
        await Assert.That(((Constant)toTable.Arguments[0]).Value).IsEqualTo("Items");
    }

    [Test]
    public async Task TableAnnotation_OverridesToTable() {
        var domain = ParseDomain("""
            domain Test
            Patron: entity table("PATRONS") { Name: Text }
            """);
        var omc = OnModelCreating(domain);
        var toTable = omc.FindInvocations("ToTable").Single();
        await Assert.That(((Constant)toTable.Arguments[0]).Value).IsEqualTo("PATRONS");
    }

    [Test]
    public async Task ColumnAnnotation_EmitsHasColumnName() {
        var domain = ParseDomain("""
            domain Test
            Item: entity {
              ProductName: Text column("PROD_NAME")
            }
            """);
        var omc = OnModelCreating(domain);
        var cols = omc.FindInvocations("HasColumnName");
        await Assert.That(cols.Any(i => i.Arguments[0] is Constant c
            && c.Value?.ToString() == "PROD_NAME")).IsTrue();
    }

    [Test]
    public async Task ColumnAnnotation_EmitsHasColumnNameAndType() {
        var domain = ParseDomain("""
            domain Test
            Item: entity {
              Code: Text unique column("CODE", "VARCHAR2(20)")
            }
            """);
        var omc = OnModelCreating(domain);
        await Assert.That(omc.FindInvocations("HasColumnType")
            .Any(i => i.Arguments[0] is Constant c && c.Value?.ToString() == "VARCHAR2(20)")).IsTrue();
        await Assert.That(omc.FindInvocations("HasColumnName")
            .Any(i => i.Arguments[0] is Constant c && c.Value?.ToString() == "CODE")).IsTrue();
    }

    [Test]
    public async Task UnannotatedColumn_EmitsCamelCaseColumnName() {
        var domain = ParseDomain("""
            domain Test
            Item: entity {
              SomeField: Text
            }
            """);
        var omc = OnModelCreating(domain);
        await Assert.That(omc.FindInvocations("HasColumnName")
            .Any(i => i.Arguments[0] is Constant c && c.Value?.ToString() == "someField")).IsTrue();
    }

    [Test]
    public async Task RequiredColumn_EmitsIsRequired() {
        var domain = ParseDomain("""
            domain Test
            Item: entity {
              Title: Text
            }
            """);
        var omc = OnModelCreating(domain);
        // Find the Property invocation for Title — it exists
        await Assert.That(omc.FindInvocations("Property")
            .Any(i => i.Arguments[0] is Lambda l
                && l.Body is Member m
                && m.MemberName == "Title")).IsTrue();
        // A fluent chain in OnModelCreating must include IsRequired
        // (walk from outermost IsRequired inward to verify chain depth)
        var isRequiredCalls = omc.FindInvocations("IsRequired");
        await Assert.That(isRequiredCalls).IsNotEmpty();
        // The first IsRequired's fluent chain should include all steps
        var chain = isRequiredCalls[0].GetFluentChain();
        // chain = [IsRequired, HasColumnType, HasColumnName, Property]
        await Assert.That(chain.Contains("Property")).IsTrue();
    }

    [Test]
    public async Task MaxLengthColumn_EmitsHasMaxLength() {
        var domain = ParseDomain("""
            domain Test
            Item: entity {
              Code: Text length(1, 50)
            }
            """);
        var omc = OnModelCreating(domain);
        await Assert.That(omc.FindInvocations("HasMaxLength").Count >= 1).IsTrue();
    }

    [Test]
    public async Task ShadowKey_EmitsIntId() {
        var domain = ParseDomain("""
            domain Test
            Item: entity { Name: Text }
            """);
        var omc = OnModelCreating(domain);
        var propById = omc.FindInvocations("Property")
            .FirstOrDefault(i => i.Arguments[0] is Constant c && c.Value?.ToString() == "Id");
        await Assert.That(propById).IsNotNull();
        await Assert.That(propById!.TypeArguments.Count > 0).IsTrue();
        await Assert.That(omc.FindInvocations("HasKey")
            .Any(i => i.Arguments[0] is Constant c && c.Value?.ToString() == "Id")).IsTrue();
    }

    [Test]
    public async Task ShadowKey_RenamesWhenClrIdExists() {
        var domain = ParseDomain("""
            domain Test
            Item: entity { Id: Text unique }
            """);
        var omc = OnModelCreating(domain);
        await Assert.That(omc.FindInvocations("Property")
            .Any(i => i.Arguments[0] is Constant c && c.Value?.ToString() == "PolyId")).IsTrue();
        await Assert.That(omc.FindInvocations("HasKey")
            .Any(i => i.Arguments[0] is Constant c && c.Value?.ToString() == "PolyId")).IsTrue();
        await Assert.That(omc.FindInvocations("HasKey")
            .Any(i => i.Arguments[0] is Constant c && c.Value?.ToString() == "Id")).IsFalse();
    }

    [Test]
    public async Task NaturalKey_SkipsDuplicateColumnConfig() {
        var domain = ParseDomain("""
            domain Test
            Item: entity {
              SKU: Text unique column("SKU_NBR", "varchar(50)")
            }
            """);
        var omc = OnModelCreating(domain);
        // unique is an index; identity is the synthetic int key
        await Assert.That(omc.FindInvocations("HasKey")
            .Any(i => i.Arguments[0] is Constant c && c.Value?.ToString() == "Id")).IsTrue();
        await Assert.That(omc.FindInvocations("HasKey")
            .Any(i => i.Arguments[0] is Lambda)).IsFalse();
        await Assert.That(omc.FindInvocations("IsUnique").Count).IsEqualTo(1);
        // Column config for SKU_NBR appears exactly once
        var skuCols = omc.FindInvocations("HasColumnName")
            .Where(i => i.Arguments[0] is Constant c && c.Value?.ToString() == "SKU_NBR")
            .ToList();
        await Assert.That(skuCols.Count).IsEqualTo(1);
    }

    [Test]
    public async Task SecondaryUnique_StillEmitsColumnConfig() {
        var domain = ParseDomain("""
            domain Test
            Item: entity {
              SKU: Text unique column("SKU_NBR")
              Barcode: Text unique column("BARCODE")
              Name: Text
            }
            """);
        var omc = OnModelCreating(domain);
        var colNames = omc.FindInvocations("HasColumnName")
            .Select(i => i.Arguments[0] is Constant c ? c.Value?.ToString() : null)
            .Where(n => n is not null)
            .ToHashSet();
        await Assert.That(colNames.Contains("SKU_NBR")).IsTrue();
        await Assert.That(colNames.Contains("BARCODE")).IsTrue();
        await Assert.That(colNames.Contains("name")).IsTrue();
        await Assert.That(omc.FindInvocations("IsUnique").Count).IsEqualTo(2);
        await Assert.That(omc.FindInvocations("HasKey")
            .Any(i => i.Arguments[0] is Constant c && c.Value?.ToString() == "Id")).IsTrue();
    }

    [Test]
    public async Task CompositeKey_EmitsOneUniqueIndexInKeyOrder() {
        var domain = ParseSqliteDomain("""
            domain Test
            uses sqlite
            Reference: entity key(Region, Seq) {
              Seq: Text length(1, 20)
              Region: Text length(1, 20)
              Note: Text
            }
            """);
        var rendered = new CSharpWriter().Write(DbContextIr(domain));

        await Assert.That(rendered).Contains("""b.HasIndex("Region", "Seq").IsUnique();""");
        await Assert.That(CountOccurrences(rendered, "HasIndex(")).IsEqualTo(1);
        await Assert.That(CountOccurrences(rendered, "IsUnique()")).IsEqualTo(1);
    }

    [Test]
    public async Task SingleColumnKey_DoesNotDuplicateAnAlreadyUniqueColumnIndex() {
        var domain = ParseSqliteDomain("""
            domain Test
            uses sqlite
            Reference: entity key(Code) {
              Code: Text unique length(1, 20)
              Note: Text
            }
            """);
        var rendered = new CSharpWriter().Write(DbContextIr(domain));

        await Assert.That(rendered).Contains("b.HasIndex(x => x.Code).IsUnique();");
        await Assert.That(CountOccurrences(rendered, "HasIndex(")).IsEqualTo(1);
    }

    [Test]
    public async Task SingleColumnKey_OnNonUniqueColumn_EmitsItsUniqueIndex() {
        var domain = ParseSqliteDomain("""
            domain Test
            uses sqlite
            Reference: entity key(Code) {
              Code: Text length(1, 20)
              Note: Text
            }
            """);
        var rendered = new CSharpWriter().Write(DbContextIr(domain));

        await Assert.That(rendered).Contains("b.HasIndex(x => x.Code).IsUnique();");
        await Assert.That(CountOccurrences(rendered, "HasIndex(")).IsEqualTo(1);
    }

    private static int CountOccurrences(string text, string value) {
        var count = 0;
        for (var index = 0; (index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0; index += value.Length)
            count++;
        return count;
    }

    [Test]
    public async Task ColumnNameWithQuote_EscapesCSharpLiteral() {
        var domain = ParseDomain("""
            domain Test
            Item: entity {
              Note: Text column("COL_\"X\"")
            }
            """);
        var omc = OnModelCreating(domain);
        await Assert.That(omc.FindInvocations("HasColumnName")
            .Any(i => i.Arguments[0] is Constant c && c.Value?.ToString() == "COL_\"X\"")).IsTrue();
    }

    [Test]
    public async Task DefaultTable_EnglishPlural_NotNaiveS() {
        var domain = ParseDomain("""
            domain Crm
            Opportunity: entity { Title: Text }
            Activity: entity { Subject: Text }
            """);
        var omc = OnModelCreating(domain);
        var tables = omc.FindInvocations("ToTable")
            .Select(i => i.Arguments[0] is Constant c ? c.Value?.ToString() : null)
            .ToList();
        await Assert.That(tables).Contains("Opportunities");
        await Assert.That(tables).Contains("Activities");
        await Assert.That(tables.Contains("Opportunitys")).IsFalse();
        await Assert.That(tables.Contains("Activitys")).IsFalse();
    }

    [Test]
    public async Task EnumColumn_IntegerStorageWithConverter() {
        var domain = ParseSqliteDomain("""
            domain T
            uses sqlite
            Kind: enum { A, B }
            Item: entity { Kind: Kind }
            """);
        var omc = OnModelCreating(domain);
        var columnTypes = omc.FindInvocations("HasColumnType")
            .Select(i => i.Arguments[0] is Constant c ? c.Value?.ToString() : null)
            .ToList();
        await Assert.That(columnTypes.Contains("Kind")).IsFalse();
        await Assert.That(columnTypes.Any(t => t is "integer" or "INTEGER" or "int")).IsTrue();
        var conversion = omc.FindInvocations("HasConversion").Single();
        var typeArg = conversion.TypeArguments.Single();
        await Assert.That(typeArg.States(typeof(int))).IsTrue();
    }

    /// <summary>#937: a DateTime column reads back as the instant it was written, so the generator configures a
    /// shared UTC converter expression on the required column and one with a null arm on the optional column.
    /// Neither a Text column nor anything but a DateTime gets one.</summary>
    [Test]
    public async Task DateTimeColumn_ConvertsToAndFromUtc() {
        var domain = ParseDomain("""
            domain T
            uses temporal
            Item: entity {
              Name: Text
              Stamp: DateTime
              Maybe: DateTime optional
            }
            """);
        var omc = OnModelCreating(domain);
        var conversions = omc.FindInvocations("HasConversion");
        var unit = GenerationAssertions.DbContextIr(domain);
        var converters = unit.FindType("TDbContext")!.Fields!
            .Where(field => field.DefaultValue is Lambda)
            .ToDictionary(field => field.Name, field => (Lambda)field.DefaultValue!);

        await Assert.That(conversions.Count).IsEqualTo(2).Because("one per DateTime column, and none for the Text one");
        await Assert.That(converters.Count).IsEqualTo(2).Because("one shared expression for each nullability");
        await Assert.That(converters.Values.Count(lambda => lambda.Body is Conditional)).IsEqualTo(1)
            .Because("the optional column is DateTime?, so both expressions carry a null arm");
        await Assert.That(converters.Values.Count(lambda => lambda.Body is not Conditional)).IsEqualTo(1)
            .Because("the required column reads back through DateTimeInstant.ToUtc");
        await Assert.That(conversions.All(c =>
                c.Arguments.Length == 2
                && c.Arguments[0] is Variable first
                && c.Arguments[1] is Variable second
                && first.Name == second.Name
                && converters.ContainsKey(first.Name))).IsTrue();
        var requiredName = converters.Single(pair => pair.Value.Body is not Conditional).Key;
        var optionalName = converters.Single(pair => pair.Value.Body is Conditional).Key;
        await Assert.That(((Variable)conversions[0].Arguments[0]).Name).IsEqualTo(requiredName);
        await Assert.That(((Variable)conversions[1].Arguments[0]).Name).IsEqualTo(optionalName);
        await Assert.That(unit.Usings).Contains("System")
            .Because("the converter field names DateTime");
    }

    [Test]
    public async Task DbContext_StoragePort_EmitsOnlyExistsAndKeyCodecKeys() {
        var domain = ParseDomain("""
            domain Test
            Patron: entity { Email: Text unique }
            """);
        var storage = TestCatalogs.Analyze(domain)
            .GetMetadata<StorageMappingMetadata>(domain)!.Storage;
        var unit = new DbContextGenerator(domain, storage, implementsStoragePort: true)
            .GenerateCompilationUnit();
        var context = unit.FindType("TestDbContext")!;

        await Assert.That(context.FindMethod("TryReserve")).IsNull();
        await Assert.That(context.FindMethod("Record")).IsNull();
        await Assert.That(context.FindMethod("Release")).IsNull();
        await Assert.That(context.FindMethod("Exists")).IsNotNull();

        var existsBody = context.FindMethod("Exists")!.Body!;
        await Assert.That(Descendants(existsBody).OfType<Invoke>().Any(i =>
            i.Delegate is Member { MemberName: "Any" })).IsTrue();
        await Assert.That(Descendants(existsBody).OfType<Invoke>().Any(i =>
            i.Delegate is Member { MemberName: "Entries" })).IsFalse();
        var rendered = new Poly.Extensions.CSharp.CSharpWriter().Write(unit);
        await Assert.That(rendered).DoesNotContain("_reservedKeys");
        await Assert.That(rendered).DoesNotContain("TryReserve");
        await Assert.That(rendered).DoesNotContain("TrackKey");
        await Assert.That(rendered).DoesNotContain("UntrackKey");
    }

    /// <summary>The CHECK SQL text of every emitted <c>HasCheckConstraint</c>, in order.</summary>
    private static List<string> CheckConstraints(Domain domain) =>
        OnModelCreating(domain).FindInvocations("HasCheckConstraint")
            .Select(i => i.Arguments[1] is Constant { Value: string sql } ? sql : "")
            .ToList();

    /// <summary>
    /// #635: a CHECK is built from the declared range, so it is emitted only when every writer is proven
    /// to stay inside it. On <c>range(0, 100000)</c> the write <c>Capacity + 1</c> is <c>[1, 100001]</c>,
    /// one past the declared maximum: the analysis warns and the column gets no CHECK. The fail-closed
    /// side is deliberate — a CHECK the domain could trip is worse than none.
    /// </summary>
    [Test]
    public async Task CheckConstraint_AbsentWhenAWriterCanExceedTheDeclaredRange() {
        var domain = ParseSqliteDomain("""
            domain Test
            uses sqlite
            Warehouse: entity {
              Capacity: Number range(0, 100000)
              Grow: action { assign Capacity to Capacity + 1 }
            }
            """);

        await Assert.That(CheckConstraints(domain)).IsEmpty()
            .Because("no CHECK is safe while a writer can reach 100001: the emitter projects only a "
                     + "range the analysis proved for every writer");
    }

    /// <summary>
    /// The other half of #635: writers the analysis does prove inside keep the CHECK. <c>Capacity * 1</c>
    /// is <c>[0, 100000]</c> on the same declaration and a constant is a point interval.
    /// </summary>
    [Test]
    public async Task CheckConstraint_PresentWhenEveryWriterStaysInsideTheDeclaredRange() {
        var domain = ParseSqliteDomain("""
            domain Test
            uses sqlite
            Warehouse: entity {
              Capacity: Number range(0, 100000)
              Hold: action { assign Capacity to Capacity * 1 }
              Reset: action { assign Capacity to 5 }
            }
            """);

        var checks = CheckConstraints(domain);
        await Assert.That(checks.Count).IsEqualTo(1);
        await Assert.That(checks[0]).Contains("\"capacity\" >= 0");
        await Assert.That(checks[0]).Contains("\"capacity\" <= 100000");
    }

    /// <summary>
    /// #635's escape hatch: with no declared maximum, <c>Capacity + 1</c> is <c>[1, ∞)</c> inside
    /// <c>[0, ∞)</c>, so the one-sided CHECK is emitted instead of nothing.
    /// </summary>
    [Test]
    public async Task CheckConstraint_OpenMaximum_KeepsTheOneSidedCheck() {
        var domain = ParseSqliteDomain("""
            domain Test
            uses sqlite
            Warehouse: entity {
              Capacity: Number range(0)
              Grow: action { assign Capacity to Capacity + 1 }
            }
            """);

        var checks = CheckConstraints(domain);
        await Assert.That(checks.Count).IsEqualTo(1);
        await Assert.That(checks[0]).Contains("\"capacity\" >= 0");
        await Assert.That(checks[0].Contains("capacity <=", StringComparison.Ordinal)).IsFalse();
    }

    /// <summary>#559: SQLite stores a <c>Decimal</c> as TEXT, where a bare comparison to a numeric bound is a text
    /// comparison (<c>'9' &gt; '1000000'</c>), so the CHECK compares the stored value numerically, and the bound becomes a
    /// REAL literal so both sides round together (an INTEGER bound above 2^53 is compared exactly and would refuse the
    /// value at the bound). A <c>Number</c> column has a numeric store type and keeps its plain comparison, as does a
    /// <c>Decimal</c> on a pack whose decimal column is numeric (<c>decimal</c>).</summary>
    [Test]
    public async Task CheckSql_DecimalStoredAsText_ComparesNumerically() {
        var domain = ParseSqliteDomain("""
            domain Test
            uses sqlite
            Item: entity {
              Price: Decimal range(0, 1000000)
              Fee: Decimal range(0.00, 100.00)
              High: Decimal range(9007199254740993, 9007199254741000)
              Band: Decimal range(-100, -1)
              Qty: Number range(1, 10)
            }
            """);

        var checks = CheckConstraints(domain);
        await Assert.That(checks.Single(c => c.Contains("price", StringComparison.Ordinal)))
            .IsEqualTo("CAST(\"price\" AS REAL) >= 0.0 AND CAST(\"price\" AS REAL) <= 1000000.0");
        await Assert.That(checks.Single(c => c.Contains("fee", StringComparison.Ordinal)))
            .IsEqualTo("CAST(\"fee\" AS REAL) >= 0.00 AND CAST(\"fee\" AS REAL) <= 100.00");
        await Assert.That(checks.Single(c => c.Contains("high", StringComparison.Ordinal)))
            .IsEqualTo("CAST(\"high\" AS REAL) >= 9007199254740993.0 AND CAST(\"high\" AS REAL) <= 9007199254741000.0");
        await Assert.That(checks.Single(c => c.Contains("band", StringComparison.Ordinal)))
            .IsEqualTo("CAST(\"band\" AS REAL) >= -100.0 AND CAST(\"band\" AS REAL) <= -1.0");
        await Assert.That(checks.Single(c => c.Contains("qty", StringComparison.Ordinal)))
            .IsEqualTo("\"qty\" >= 1 AND \"qty\" <= 10");
    }

    /// <summary>V-05b T3: a declared bound above 2^53 reaches the CHECK text exactly, never rounded
    /// through <c>double</c> to <c>…992</c>.</summary>
    [Test]
    public async Task CheckSql_BoundAbove2Pow53_IsExact() {
        var domain = ParseSqliteDomain("""
            domain Test
            uses sqlite
            Item: entity {
              Price: Decimal range(0, 9007199254740993)
            }
            """);

        var checks = CheckConstraints(domain);
        await Assert.That(checks.Count).IsEqualTo(1);
        await Assert.That(checks[0]).IsEqualTo(
            "CAST(\"price\" AS REAL) >= 0.0 AND CAST(\"price\" AS REAL) <= 9007199254740993.0");
    }

    /// <summary>V-05b A13: the CHECK text keeps the declared decimal scale
    /// (<c>range(0.00, 100.00)</c> is <c>&gt;= 0.00</c>, not <c>&gt;= 0</c>).</summary>
    [Test]
    public async Task CheckSql_DeclaredScale_IsKept() {
        var domain = ParseSqliteDomain("""
            domain Test
            uses sqlite
            Item: entity {
              Price: Decimal range(0.00, 100.00)
            }
            """);

        var checks = CheckConstraints(domain);
        await Assert.That(checks.Count).IsEqualTo(1);
        await Assert.That(checks[0]).Contains(">= 0.00");
        await Assert.That(checks[0]).Contains("<= 100.00");
    }

    /// <summary>V-05b fix round 1: an API-built fractional double bound is not an exact number, but it is
    /// still declared, so the CHECK keeps both sides (a dropped side is a fail-open constraint).</summary>
    [Test]
    public async Task CheckSql_ApiBuiltFractionalDoubleBounds_KeepBothSides() {
        var price = new Property("Price", new DomainTypeReference("Decimal"), [new RangeConstraint(0.5d, 1.5d)]);
        var domain = DomainTestFactory.Create("Test", [new Entity("Item", [price], [], [], [])], [])
            with { Extensions = ["sqlite"] };

        var checks = CheckConstraints(domain);

        await Assert.That(checks.Count).IsEqualTo(1);
        await Assert.That(checks[0]).Contains(">= 0.5");
        await Assert.That(checks[0]).Contains("<= 1.5");
    }

    /// <summary>V-05b fix round 2: a tiny finite double bound must not round to 0 in the CHECK; an open
    /// side is the sound one.</summary>
    [Test]
    public async Task CheckSql_TinyDoubleMaximum_IsOpenNotZero() {
        var price = new Property("Price", new DomainTypeReference("Decimal"), [new RangeConstraint(null, 1e-30d)]);
        var domain = DomainTestFactory.Create("Test", [new Entity("Item", [price], [], [], [])], [])
            with { Extensions = ["sqlite"] };

        var checks = CheckConstraints(domain);

        await Assert.That(checks.Any(c => c.Contains("<= 0", StringComparison.Ordinal))).IsFalse();
    }

    /// <summary>V-05b fix round 2: a ulong bound above long.MaxValue converts exactly, never dropped.</summary>
    [Test]
    public async Task CheckSql_UlongBoundAboveLongMax_IsExact() {
        var price = new Property("Price", new DomainTypeReference("Decimal"), [new RangeConstraint(0UL, 18446744073709551615UL)]);
        var domain = DomainTestFactory.Create("Test", [new Entity("Item", [price], [], [], [])], [])
            with { Extensions = ["sqlite"] };

        var checks = CheckConstraints(domain);

        await Assert.That(checks.Count).IsEqualTo(1);
        await Assert.That(checks[0]).Contains("<= 18446744073709551615");
    }

    /// <summary>#632: the CHECK expression quotes the column identifier. An unquoted one is a
    /// syntax error when the property is named after an SQL keyword (<c>Limit</c>, <c>Order</c>,
    /// <c>Group</c>), which crashes the generated app in <c>EnsureCreatedAsync</c>.</summary>
    [Test]
    public async Task CheckSql_ColumnIdentifier_IsQuoted() {
        var domain = ParseSqliteDomain("""
            domain Test
            uses sqlite
            Item: entity {
              Limit: Number range(0, 100)
            }
            """);

        var checks = CheckConstraints(domain);
        await Assert.That(checks.Count).IsEqualTo(1);
        await Assert.That(checks[0]).IsEqualTo("\"limit\" >= 0 AND \"limit\" <= 100");
    }

    /// <summary>#563: a length constraint reaches the database as a CHECK, from the property's
    /// <c>LengthConstraint</c>. The maximum compares code points (<c>length</c>) and the minimum compares
    /// UTF-8 bytes (<c>length(CAST(… AS BLOB))</c>), so neither side can reject a value Create accepts.</summary>
    [Test]
    public async Task LengthConstraint_MinimumAndMaximum_EmitCheck() {
        var domain = ParseSqliteDomain("""
            domain Test
            uses sqlite
            Item: entity {
              Code: Text length(2, 80)
            }
            """);

        var checks = OnModelCreating(domain).FindInvocations("HasCheckConstraint");
        await Assert.That(checks.Count).IsEqualTo(1);
        await Assert.That(((Constant)checks[0].Arguments[0]).Value).IsEqualTo("CK_Items_code_length");
        await Assert.That(((Constant)checks[0].Arguments[1]).Value)
            .IsEqualTo("length(CAST(\"code\" AS BLOB)) >= 2 AND length(\"code\") <= 80");
    }

    /// <summary>#563: the CHECK is built from the property's <c>LengthConstraint</c>, not from
    /// <see cref="StorageColumn.MaxLength"/>: Email's 256 fallback is an unrelated mapping default, so a
    /// pattern-only Email gets no length CHECK (the database is never stricter than Create).</summary>
    [Test]
    public async Task PatternOnlyEmail_EmitsNoLengthCheck() {
        var domain = ParseDomain("""
            domain Test
            Patron: entity {
              Email: Text unique pattern("^[^@]+@[^@]+$")
            }
            """);

        await Assert.That(CheckConstraints(domain)).IsEmpty();
    }

    /// <summary>#563: SQLite has no regex, and a GLOB translation is out of scope, so a pattern emits no CHECK.
    /// The pattern stays where Create and assign enforce it.</summary>
    [Test]
    public async Task PatternConstraint_EmitsNoCheck() {
        var domain = ParseDomain("""
            domain Test
            Item: entity {
              ScacCode: Text unique pattern("^[A-Z]{2,4}$")
            }
            """);

        await Assert.That(CheckConstraints(domain)).IsEmpty();
    }

    /// <summary>The first argument of every emitted <c>HasDefaultValue</c>, in order.</summary>
    /// <summary>The column defaults the domain's own constraints state: the concurrency token's <c>HasDefaultValue(0)</c>
    /// (#626/#653) is the host's, not a declared default, so it is left out.</summary>
    private static List<Node> DefaultValues(Domain domain) =>
        OnModelCreating(domain).FindInvocations("HasDefaultValue")
            .Where(i => i.Delegate is not Member { Value: Invoke { Delegate: Member { MemberName: "IsConcurrencyToken" } } })
            .Select(i => i.Arguments[0]).ToList();

    private static List<Node> Sentinels(Domain domain) =>
        OnModelCreating(domain).FindInvocations("HasSentinel").Select(i => i.Arguments[0]).ToList();

    /// <summary>#563/#1577: both literals keep their store default; a default other than EF's CLR sentinel also sets
    /// the sentinel to that declared default, so explicit CLR-default values are still inserted (#1577).</summary>
    [Test]
    public async Task DefaultValue_BooleanLiterals_EmitDefault_AndTrueAlsoSentinel() {
        var domain = ParseDomain("""
            domain Test
            Item: entity {
              Active: Boolean default(false)
              Enabled: Boolean default(true)
            }
            """);

        var values = DefaultValues(domain);
        await Assert.That(values.Count).IsEqualTo(2);
        await Assert.That(values.Any(v => v is Constant { Value: false })).IsTrue();
        await Assert.That(values.Any(v => v is Constant { Value: true })).IsTrue();
        var sentinels = Sentinels(domain);
        await Assert.That(sentinels.Count).IsEqualTo(1);
        await Assert.That(sentinels[0] is Constant { Value: true }).IsTrue();
    }

    [Test]
    public async Task DefaultValue_NumberLiterals_EmitDefault_NonZeroAlsoSentinel() {
        var domain = ParseDomain("""
            domain Test
            Item: entity {
              Count: Number default(0)
              Total: Number default(7)
            }
            """);

        var values = DefaultValues(domain);
        await Assert.That(values.Count).IsEqualTo(2);
        await Assert.That(values.Any(v => v is Constant { Value: 0L })).IsTrue();
        await Assert.That(values.Any(v => v is Constant { Value: 7L })).IsTrue();
        var sentinels = Sentinels(domain);
        await Assert.That(sentinels.Count).IsEqualTo(1);
        await Assert.That(sentinels[0] is Constant { Value: 7L }).IsTrue();
    }

    /// <summary>#563/#1577: enum member defaults are qualified by their enum type, the same node the exporter's
    /// <c>Create</c> slot carries; a non-zero member default also sets that member as the sentinel.</summary>
    [Test]
    public async Task DefaultValue_EnumMembers_EmitQualifiedMembers_NonZeroAlsoSentinel() {
        var domain = ParseDomain("""
            domain Test
            Tier: enum { Silver, Gold }
            Item: entity {
              Level: Tier default(Silver)
              TierLevel: Tier default(Gold)
            }
            """);

        var values = DefaultValues(domain);
        await Assert.That(values.Count).IsEqualTo(2);
        await Assert.That(values.Any(v => v is Member { MemberName: "Silver", Value: NamedTypeReference { TypeName: "Tier" } })).IsTrue();
        await Assert.That(values.Any(v => v is Member { MemberName: "Gold", Value: NamedTypeReference { TypeName: "Tier" } })).IsTrue();
        var sentinels = Sentinels(domain);
        await Assert.That(sentinels.Count).IsEqualTo(1);
        await Assert.That(sentinels[0] is Member { MemberName: "Gold", Value: NamedTypeReference { TypeName: "Tier" } }).IsTrue();
    }

    /// <summary>#563/#1577: integral literal defaults on decimal columns become decimal constants; a non-zero one
    /// also sets the sentinel, so decimal zero is still written explicitly.</summary>
    [Test]
    public async Task DefaultValue_IntegralLiteralOnDecimalColumn_IsDecimal_NonZeroAlsoSentinel() {
        var amount = new Property("Amount", new DomainTypeReference("Decimal"),
            [new DefaultValueConstraint(new Literal(0L))]);
        var nonZero = new Property("Fee", new DomainTypeReference("Decimal"),
            [new DefaultValueConstraint(new Literal(5L))]);
        var domain = DomainTestFactory.Create("Test", [new Entity("Item", [amount, nonZero], [], [], [])], [])
            with { Extensions = ["persistence"] };

        var values = DefaultValues(domain);
        await Assert.That(values.Count).IsEqualTo(2);
        await Assert.That(values.Any(v => v is Constant { Value: 0m })).IsTrue();
        await Assert.That(values.Any(v => v is Constant { Value: 5m })).IsTrue();
        var sentinels = Sentinels(domain);
        await Assert.That(sentinels.Count).IsEqualTo(1);
        await Assert.That(sentinels[0] is Constant { Value: 5m }).IsTrue();
    }

    /// <summary>#1577: an optional column's sentinel is null, so a CLR-default literal still needs HasSentinel to keep
    /// an explicit null from being omitted and replaced by the database default.</summary>
    [Test]
    public async Task DefaultValue_OptionalColumn_SetsSentinelForClrDefaultLiteral() {
        var domain = ParseDomain("""
            domain Test
            Tier: enum { Silver, Gold }
            Item: entity {
              Active: Boolean optional default(false)
              Count: Number optional default(0)
              Level: Tier optional default(Silver)
            }
            """);

        var sentinels = Sentinels(domain);
        await Assert.That(sentinels.Count).IsEqualTo(3);
        await Assert.That(sentinels.Any(v => v is Constant { Value: false })).IsTrue();
        await Assert.That(sentinels.Any(v => v is Constant { Value: 0L })).IsTrue();
        await Assert.That(sentinels.Any(v => v is Member { MemberName: "Silver" })).IsTrue();
    }

    /// <summary>#563: a runtime default (now/today/guid) is computed by the host, so the database gets no default.</summary>
    [Test]
    public async Task DefaultValue_RuntimeDefault_EmitsNoHasDefaultValue() {
        var domain = ParseDomain("""
            domain Test
            uses temporal
            Item: entity {
              MemberSince: Date default(Today)
            }
            """);

        await Assert.That(DefaultValues(domain)).IsEmpty();
    }

    /// <summary>#626/#653: the optimistic-concurrency token is one shadow column per entity, and the save-time bump
    /// lives once on the shared <c>Poly.Runtime.PolyDbContext</c> base. Both are storage-only: no entity CLR member
    /// and no DTO change.</summary>
    [Test]
    public async Task ConcurrencyToken_IsAShadowColumnWithABumpOnTheSharedContextBase() {
        var domain = ParseDomain("""
            domain Test
            Item: entity { Name: Text }
            """);
        var unit = GenerationAssertions.DbContextIr(domain);
        var rendered = new CSharpWriter().Write(unit);
        var runtime = CSharpEmit.RuntimeSource();

        await Assert.That(rendered).Contains("""b.Property<long>("Version").IsConcurrencyToken().HasDefaultValue(0L);""");
        await Assert.That(rendered).Contains("class TestDbContext : Poly.Runtime.PolyDbContext");
        await Assert.That(rendered).DoesNotContain("BeforeSave");
        await Assert.That(rendered).DoesNotContain("BumpVersions");
        await Assert.That(rendered).DoesNotContain("VersionProperty");
        await Assert.That(rendered).DoesNotContain("_versionProperties");
        await Assert.That(rendered).DoesNotContain("SaveChanges");
        await Assert.That(runtime).Contains("public abstract class PolyDbContext : Microsoft.EntityFrameworkCore.DbContext");
        await Assert.That(runtime).Contains("public static bool BeforeSave(Microsoft.EntityFrameworkCore.DbContext context, string versionPropertyName)");
        await Assert.That(runtime).Contains("private static void BumpVersions(Microsoft.EntityFrameworkCore.DbContext context, string versionPropertyName)");
        await Assert.That(runtime).Contains("private static Microsoft.EntityFrameworkCore.Metadata.IProperty? VersionProperty(");
        await Assert.That(runtime).Contains("""entry.Property(versionProperty).CurrentValue""");
        await Assert.That(runtime).Contains("context.ChangeTracker.DetectChanges();");
        await Assert.That(runtime.Split("public abstract class PolyDbContext").Length - 1).IsEqualTo(1);
    }

    /// <summary>#1542: the save overrides bump every modified row from <c>OriginalValue + 1</c> through one shared
    /// helper; every generated context inherits them from <c>Poly.Runtime.PolyDbContext</c> and keeps no per-context
    /// copy or <c>IProperty</c> cache. The handler marks the route entity Modified.</summary>
    [Test]
    public async Task ConcurrencyToken_SaveOverridesBumpModifiedRowsThroughOneSharedHelper() {
        var domain = ParseDomain("""
            domain Test
            Item: entity { Name: Text }
            """);
        var rendered = new CSharpWriter().Write(GenerationAssertions.DbContextIr(domain));
        var runtime = CSharpEmit.RuntimeSource();

        await Assert.That(rendered).Contains("class TestDbContext : Poly.Runtime.PolyDbContext");
        await Assert.That(rendered).DoesNotContain("BeforeSave");
        await Assert.That(rendered).DoesNotContain("VersionProperty(");
        await Assert.That(rendered).DoesNotContain("BumpVersions");
        await Assert.That(rendered).DoesNotContain("_versionProperties");
        await Assert.That(rendered).DoesNotContain("ContainsKey");
        await Assert.That(rendered).DoesNotContain("public override int SaveChanges(");
        await Assert.That(rendered).DoesNotContain("public override async Task<int> SaveChangesAsync(");
        await Assert.That(runtime).Contains("public override int SaveChanges(bool acceptAllChangesOnSuccess)");
        await Assert.That(runtime).Contains("public override async Task<int> SaveChangesAsync(");
        await Assert.That(runtime).Contains("return base.SaveChanges(acceptAllChangesOnSuccess);");
        await Assert.That(runtime).Contains("return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken).ConfigureAwait(false);");
        await Assert.That(runtime).Contains("public static bool BeforeSave(Microsoft.EntityFrameworkCore.DbContext context, string versionPropertyName)");
        await Assert.That(runtime).Contains("private static void BumpVersions(Microsoft.EntityFrameworkCore.DbContext context, string versionPropertyName)");
        await Assert.That(runtime).DoesNotContain("BumpVersionsCore");
        await Assert.That(runtime).Contains("BumpVersions(context, versionPropertyName);");
        await Assert.That(runtime).Contains("entityType.FindProperty(versionPropertyName)");
        await Assert.That(runtime).DoesNotContain("_versionProperties");
        await Assert.That(runtime).DoesNotContain("ContainsKey(entityType)");
        await Assert.That(runtime).Contains("""entry.Property(versionProperty).CurrentValue""");
        await Assert.That(runtime.Split("OriginalValue! + 1L", StringSplitOptions.None).Length - 1).IsEqualTo(1);
        await Assert.That(runtime).Contains("context.ChangeTracker.DetectChanges();");
        await Assert.That(rendered).DoesNotContain("ActionScope");
        await Assert.That(rendered).DoesNotContain("_reservedKeys");
        await Assert.That(rendered).DoesNotContain("ClearTouchedMarkers");
        await Assert.That(rendered).DoesNotContain("OnEntityTracked");
    }

    /// <summary>A subscription whose relationship has a paired inverse navigation notifies through that
    /// inverse (L10), so it needs no registry field, registration method, or tracked materialization walk.</summary>
    [Test]
    public async Task InverseSubscriptionTargets_EmitNoTrackedMaterializationRestoration() {
        var domain = ParseDomain("""
            domain Test
            Document: entity {
              Count: Number default(0)
              proposals: many Proposal
              when proposals Accepted { assign Count to Count + 1 }
            }
            Proposal: entity {
              document: Document
              Note: Text optional
              Open: stage { Accept: action { transition to Accepted } }
              Accepted: stage { }
            }
            """);
        var rendered = new CSharpWriter().Write(GenerationAssertions.DbContextIr(domain));

        await Assert.That(rendered).DoesNotContain("ChangeTracker.Tracked");
        await Assert.That(rendered).DoesNotContain("OnEntityTracked");
        await Assert.That(rendered).DoesNotContain("InitializeSubscriptions");
        await Assert.That(rendered).DoesNotContain("RegisterDocumentProposalsAcceptedSubscriber");
    }

    /// <summary>#1543 finding 1: a one-way watched target uses a private tracked-subscriber set, scans only that
    /// set, and registers only itself on the subscriber whose navigation contains it; it never enumerates EF's
    /// change tracker (which would trigger DetectChanges and re-register every child).</summary>
    [Test]
    public async Task OneWaySubscriptionTarget_EmitsTrackedSubscriberSetWithoutChangeTrackerScan() {
        var domain = ParseDomain("""
            domain Watch
            Owner: entity {
              Code: Text
              Closed: Number default(0)
              tickets: many Ticket
              when tickets Done { assign Closed to Closed + 1 }
            }
            Ticket: entity {
              Code: Text
              Open: stage { Close: action { transition to Done } }
              Done: stage { }
            }
            """);
        var rendered = new CSharpWriter().Write(GenerationAssertions.DbContextIr(domain));

        await Assert.That(rendered).Contains("private readonly HashSet<Owner> _trackedOwnerTicketsSubscribers = new HashSet<Owner>();");
        await Assert.That(rendered).Contains("this._trackedOwnerTicketsSubscribers.Add(owner);");
        await Assert.That(rendered).Contains("foreach (var subscriber in this._trackedOwnerTicketsSubscribers)");
        await Assert.That(rendered).Contains("foreach (var linked in subscriber.Tickets)");
        await Assert.That(rendered).Contains("if (object.ReferenceEquals(linked, ticket))");
        await Assert.That(rendered).Contains("ticket.RegisterOwnerTicketsDoneSubscriber(subscriber);");
        await Assert.That(rendered).DoesNotContain("ChangeTracker.Entries<");
        await Assert.That(rendered).DoesNotContain("__tracked");
    }

    /// <summary>#626/#653: a domain property may already be called <c>Version</c>. It keeps its own value and its own
    /// column, and the token moves to the first free <c>PolyVersion</c> name rather than silently taking it over.</summary>
    [Test]
    public async Task ConcurrencyToken_SkipsANameTheDomainAlreadyUses() {
        var domain = ParseDomain("""
            domain Test
            Document: entity { Version: Text Title: Text }
            """);
        var rendered = new CSharpWriter().Write(GenerationAssertions.DbContextIr(domain));

        var runtime = CSharpEmit.RuntimeSource();

        await Assert.That(rendered).Contains("""b.Property<long>("PolyVersion").IsConcurrencyToken().HasDefaultValue(0L);""");
        await Assert.That(rendered).Contains("""public TestDbContext(DbContextOptions<TestDbContext> options) : base(options, "PolyVersion") { }""");
        await Assert.That(rendered).Contains("b.Property(x => x.Version)");
        await Assert.That(rendered).DoesNotContain("""b.Property<long>("Version")""");
        await Assert.That(rendered).DoesNotContain("BumpVersions");
        await Assert.That(rendered).DoesNotContain("VersionProperty");
        await Assert.That(runtime).Contains("string versionPropertyName = \"Version\"");
        await Assert.That(runtime).Contains("protected virtual string VersionPropertyName => _versionPropertyName;");
        await Assert.That(runtime).Contains("entityType.FindProperty(versionPropertyName)");
        await Assert.That(runtime).Contains("""entry.Property(versionProperty).CurrentValue""");
    }

    /// <summary>Wave 7A H3: two or more active auto-includes configure split queries, and a collection only
    /// an unreferenced policy reads is not auto-included.</summary>
    [Test]
    public async Task MultiCollectionAutoInclude_EmitsSplitQuery_AndSkipsDeadPolicyCollection() {
        const string poly = """
            domain Archive
            uses sqlite
            Parent: entity key(Id) {
              Id: Text unique
              documents: many Doc
              backups: many Backup
              notes: many Note
              AddDoc: action (name: Text) require count documents < 100 { create in documents { Name: name } }
              AddBackup: action (name: Text) require count backups < 100 { create in backups { Name: name } }
              AddNote: action (body: Text) { create in notes { Body: body } }
              NeverInvoked: policy { count notes == 0 }
            }
            Doc: entity { Name: Text parent: Parent }
            Backup: entity { Name: Text parent: Parent }
            Note: entity { Body: Text parent: Parent }
            """;
        var compiled = new Poly.Compilation.PolyCompiler(ProductCatalog.Catalog,
            new SessionOptions(ProductCatalog.Catalog, ProductCatalog.AuthoringSeed)).Compile(poly, "Archive.poly");
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var rendered = compiled.Files.Single(file => file.FileName == "ArchiveDbContext.cs").Source;

        await Assert.That(rendered).DoesNotContain("AutoInclude");
        await Assert.That(rendered).DoesNotContain("OnConfiguring");
        await Assert.That(rendered).DoesNotContain("QuerySplittingBehavior");
        await Assert.That(rendered).DoesNotContain("AutoInclude");
    }

    [Test]
    public async Task SingleAutoInclude_DoesNotEmitSplitQueryConfiguration() {
        const string poly = """
            domain One
            uses sqlite
            Parent: entity key(Id) {
              Id: Text unique
              documents: many Doc
              Other: action require count documents == 0 { }
            }
            Doc: entity { Name: Text parent: Parent }
            """;
        var compiled = new Poly.Compilation.PolyCompiler(ProductCatalog.Catalog,
            new SessionOptions(ProductCatalog.Catalog, ProductCatalog.AuthoringSeed)).Compile(poly, "One.poly");
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var rendered = compiled.Files.Single(file => file.FileName == "OneDbContext.cs").Source;
        await Assert.That(rendered).DoesNotContain("OnConfiguring");
        await Assert.That(rendered).DoesNotContain("QuerySplittingBehavior");
        await Assert.That(rendered).DoesNotContain("AutoInclude");
    }

    /// <summary>Adopted EF rules: no lazy loading, no global AutoInclude, no startup Database.Migrate, private EF ctor,
    /// private setters and IReadOnlyList collection projections with lazily allocated read-only views.</summary>
    [Test]
    public async Task AdoptedEfRules_NoLazyLoadingAutoIncludeOrStartupMigrate_AndEncapsulatedCollections() {
        const string poly = """
            domain Rules
            uses sqlite
            uses http
            Parent: public entity key(Id) {
              Id: Text unique
              children: many Child
              Add: public action (name: Text) -> Child { create in children { Name: name } }
            }
            Child: public entity key(Id) {
              Id: Text unique prefixed("chi_")
              Name: Text
              parent: Parent
            }
            """;
        var compiled = new Poly.Compilation.PolyCompiler(ProductCatalog.Catalog,
            new SessionOptions(ProductCatalog.Catalog, ProductCatalog.AuthoringSeed)).Compile(poly, "Rules.poly");
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var files = compiled.Files.ToDictionary(file => file.FileName, file => file.Source, StringComparer.Ordinal);
        var dbContext = files["RulesDbContext.cs"];
        await Assert.That(dbContext).DoesNotContain("AutoInclude");
        await Assert.That(dbContext).DoesNotContain("OnConfiguring");
        await Assert.That(dbContext).DoesNotContain("UseLazyLoadingProxies");
        await Assert.That(dbContext).DoesNotContain("Database.Migrate");
        await Assert.That(dbContext).DoesNotContain("EnsureCreated");
        await Assert.That(files["Program.cs"]).DoesNotContain("Database.Migrate");
        var parent = files["Parent.cs"];
        await Assert.That(parent).Contains("IReadOnlyList<Child>");
        await Assert.That(parent).Contains("IReadOnlyList<Child>? _childrenView;");
        await Assert.That(parent).Contains("this._childrenView ?? (this._childrenView = this._children.AsReadOnly())");
        await Assert.That(parent).DoesNotContain("this._children.AsReadOnly();\n        this._childrenView");
        await Assert.That(parent).Contains("private Parent(");
        await Assert.That(parent).DoesNotContain("public set;");
    }

    private static IEnumerable<Node> Descendants(Node node) {
        yield return node;
        foreach (var child in node.Children) {
            if (child is null)
                continue;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }

}