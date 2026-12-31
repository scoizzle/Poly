using System.Text.RegularExpressions;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// P-11b (#687, row P-11, the required-link half): the create request carries each Required link as the linked entity's route
/// key (owner ruling 2026-11-14); #1662 resolves the key inside the handler's DbContext as a tracked target (MissingTarget /
/// Required typed failures), loads what the create reads on it and hands the domain Create the tracked entity.
/// </summary>
public partial class MinimalApiGeneratorTests {
    private static string RenderHost(string poly) => string.Join("\n", HostGenerator(CompileForHost(poly)).GenerateHostFiles("Ctx"));

    private const string SectionPoly = """
        domain Uni
        Course: public entity { Code: Text unique  Title: Text }
        Section: public entity { Cap: Number  Code: Text unique  course: Course }
        """;

    [Test]
    public async Task CreateRoute_RequiredLinkToANaturalKeyTarget_CarriesTheKeyAndHandlerResolvesIt() {
        var host = RenderHost(SectionPoly);

        await Assert.That(host).Contains("""app.MapPost("/api/sections", async (SectionDto dto, Ctx db, SectionActions actions) => {""");
        await Assert.That(host).Contains("public string? CourseId { get; init; }");
        await Assert.That(host).Contains("if (dto.Cap == null)");
        await Assert.That(host).Contains("await actions.CreateAsync(dto.Cap.Value, dto.Code!, dto.CourseId)");
        await Assert.That(host).Contains("if (sectionResult.Error!.Kind == DomainFailureKind.MissingTarget)");
        await Assert.That(host).Contains("return StatusProblem(404, \"Not Found\", sectionResult.Error!.Message, sectionResult.Error!.Code);");
        await Assert.That(HandlerOf(host, "MapPost", "/api/sections")).DoesNotContain("db.Courses");
        var handlers = HostGenerator(CompileForHost(SectionPoly)).RenderHandlers("Ctx");
        await Assert.That(handlers).Contains("CreateAsync(long cap, string code, string? courseId, CancellationToken ct = default)");
        await Assert.That(handlers).Contains("if (courseId == null)");
        await Assert.That(handlers).Contains("DomainFailure.Required(\"'course' is required.\", \"Section.course\", null, \"Uni.Section.course.Required\")");
        await Assert.That(handlers).Contains("var course = await _db.Courses.SingleOrDefaultAsync(x => x.Code == courseId, ct).ConfigureAwait(false);");
        await Assert.That(handlers).Contains("DomainFailure.MissingTarget(\"Course not found.\", \"Course.code\", null, \"Uni.Course.code.MissingTarget\")");
        await Assert.That(handlers).Contains("Section.Create(cap, code!, course)");
        // Not seeded: the seed passes no link, so the section's create would only fail. Program calls the
        // handler and the handler owns the single Create call.
        await Assert.That(Regex.Matches(host, @"Section\.Create\(").Count).IsEqualTo(0);
        await Assert.That(Regex.Matches(handlers, @"Section\.Create\(").Count).IsEqualTo(1);
    }

    [Test]
    public async Task CreateRoute_TwoLinksToOneEntityType_GetTwoMembersAndResolveEachKeyInHandler() {
        var host = RenderHost("""
            domain Flights
            Airport: public entity { Code: Text unique  Capacity: Number }
            Route: public entity {
              Code: Text unique
              origin: Airport
              destination: Airport
            }
            """);

        await Assert.That(host).Contains("public string? OriginId { get; init; }");
        await Assert.That(host).Contains("public string? DestinationId { get; init; }");
        await Assert.That(host).Contains("await actions.CreateAsync(dto.Code!, dto.OriginId, dto.DestinationId)");
        await Assert.That(HandlerOf(host, "MapPost", "/api/routes")).DoesNotContain("db.Airports");
        var handlers = HostGenerator(CompileForHost("""
            domain Flights
            Airport: public entity { Code: Text unique  Capacity: Number }
            Route: public entity {
              Code: Text unique
              origin: Airport
              destination: Airport
            }
            """)).RenderHandlers("Ctx");
        await Assert.That(handlers).Contains("CreateAsync(string code, string? originId, string? destinationId, CancellationToken ct = default)");
        await Assert.That(handlers).Contains("var origin = await _db.Airports.SingleOrDefaultAsync(x => x.Code == originId, ct).ConfigureAwait(false);");
        await Assert.That(handlers).Contains("var destination = await _db.Airports.SingleOrDefaultAsync(x => x.Code == destinationId, ct).ConfigureAwait(false);");
        await Assert.That(handlers).Contains("Route.Create(code!, origin, destination)");
    }

    [Test]
    public async Task CreateRoute_ALinkTargetWithANonStringKey_TypesTheMemberAndHandlerKeyAsTheKey() {
        const string poly = """
            domain Shelves
            Shelf: public entity { Slot: Number unique }
            Book: public entity { Title: Text  shelf: Shelf }
            """;
        var host = RenderHost(poly);

        await Assert.That(host).Contains("public long? ShelfId { get; init; }");
        await Assert.That(host).Contains("await actions.CreateAsync(dto.Title!, dto.ShelfId)");
        await Assert.That(HandlerOf(host, "MapPost", "/api/books")).DoesNotContain("db.Shelfs");
        var handlers = HostGenerator(CompileForHost(poly)).RenderHandlers("Ctx");
        await Assert.That(handlers).Contains("CreateAsync(string title, long? shelfId, CancellationToken ct = default)");
        await Assert.That(handlers).Contains("var shelf = await _db.Shelfs.SingleOrDefaultAsync(x => x.Slot == shelfId, ct).ConfigureAwait(false);");
    }

    [Test]
    public async Task CreateRoute_ALinkTargetWithAShadowKey_StillHasNoPostRoute() {
        var host = RenderHost("""
            domain Shop
            Customer: public entity { Name: Text }
            Order: public entity { Number: Text  customer: Customer }
            """);

        await Assert.That(host).Contains("MapPost(\"/api/customers\"");
        await Assert.That(host).Contains("MapGet(\"/api/orders\"");
        await Assert.That(host).DoesNotContain("MapPost(\"/api/orders\"");
        await Assert.That(host).DoesNotContain("OrderDto");
    }

    [Test]
    public async Task CreateRoute_ALinkMemberThatWouldShareANameWithAScalar_HasNoPostRoute() {
        var host = RenderHost("""
            domain Clash
            Course: public entity { Code: Text unique }
            Section: public entity { Code: Text unique  CourseId: Text  course: Course }
            """);

        await Assert.That(host).DoesNotContain("MapPost(\"/api/sections\"");
        await Assert.That(host).DoesNotContain("SectionDto");
    }

    [Test]
    public async Task CreateRoute_ReadingTheLinkAtCreate_LoadsWhatTheCreateReadsThroughTheLinkInHandler() {
        const string poly = """
            domain Chain
            Region: public entity { Code: Text unique  Name: Text }
            Course: public entity {
              Code: Text unique
              region: owned Region optional
              MakeRegion: public action -> Region { create in region { Code: "r1"  Name: "North" } }
            }
            Section: public entity {
              Code: Text unique
              Label: Text optional
              course: Course
              Open: stage { entry { assign Label to course region Name } }
            }
            """;
        var host = RenderHost(poly);
        var create = HandlerOf(host, "MapPost", "/api/sections");
        await Assert.That(create).DoesNotContain("db.Entry(course)");
        await Assert.That(create).DoesNotContain("db.Courses");
        var handlers = HostGenerator(CompileForHost(poly)).RenderHandlers("Ctx");
        await Assert.That(handlers).Contains("var course = await _db.Courses.Include(x => x.Region).SingleOrDefaultAsync(x => x.Code == courseId, ct).ConfigureAwait(false);");
        await Assert.That(handlers.IndexOf("Include(x => x.Region)", StringComparison.Ordinal))
            .IsLessThan(handlers.IndexOf("Section.Create(", StringComparison.Ordinal));
    }

    [Test]
    public async Task CreateRoute_UnreferencedLinkTargetNavigations_GenerateNoInclude() {
        const string poly = """
            domain ChainNarrow
            Region: public entity { Code: Text unique  courses: many Course }
            Note: public entity { Text: Text }
            Course: public entity {
              Code: Text unique
              Count: Number default(0)
              region: Region
              notes: many Note
              CountNotes: public action { assign Count to count notes }
            }
            Section: public entity { Code: Text unique  course: Course }
            """;
        var handlers = HostGenerator(CompileForHost(poly)).RenderHandlers("Ctx");
        await Assert.That(handlers).Contains(
            "var course = await _db.Courses.SingleOrDefaultAsync(x => x.Code == courseId, ct).ConfigureAwait(false);");
        await Assert.That(handlers).DoesNotContain(".Include(");
    }

    /// <summary>#592: the '/' guard reads a create DTO member, and an optional unique key is not one. Emitting
    /// <c>dto.Tag</c> for it would not compile.</summary>
    [Test]
    public async Task CreateRoute_OptionalUniqueTextKey_HasNoSlashGuardMember() {
        var host = RenderHost("""
            domain Lab
            Slot: public entity { Name: Text  Tag: Text unique optional }
            """);

        await Assert.That(host).Contains("app.MapPost(\"/api/slots\"");
        await Assert.That(host).DoesNotContain("dto.Tag.Contains(\"/\")");
    }

    /// <summary>#592: a required unique Text key is a DTO member, so its create refuses a '/' before the save.</summary>
    [Test]
    public async Task CreateRoute_RequiredUniqueTextKey_RefusesSlashBeforeTheSave() {
        var host = RenderHost("""
            domain Lab
            Slot: public entity { Name: Text  Tag: Text unique }
            """);

        await Assert.That(host).Contains("if (dto.Tag != null && dto.Tag.Contains(\"/\"))");
        await Assert.That(host.IndexOf("dto.Tag.Contains(\"/\")", StringComparison.Ordinal))
            .IsLessThan(host.IndexOf("Lab.Slot.Create(", StringComparison.Ordinal));
    }
}