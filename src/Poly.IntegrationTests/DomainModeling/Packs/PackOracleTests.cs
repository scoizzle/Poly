using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Poly.Extensions.Storage;

namespace Poly.IntegrationTests.DomainModeling.Packs;

/// <summary>
/// The PackOracle harness (theme #687, slice P-01): a fixture compiled exactly as poly does,
/// Roslyn-emitted, booted as a bounded child process on file SQLite. Boot tests carry
/// <c>OracleSubset</c> (the two PR-tier domains, OQ-10) or <c>OracleFull</c>. The harness's own
/// mechanics (cache, timeout, orphan hook, sweep) carry no oracle category.
/// </summary>
[NotInParallel("ChildProcessSlots")]
public class PackOracleTests {
    public static IEnumerable<Func<PackOracleDomain>> SubsetFixtures() =>
        PackOracleDomains.Subset.Select<PackOracleDomain, Func<PackOracleDomain>>(d => () => d);

    [After(Class)]
    public static async Task NoRecordedChildSurvivesTheClass() {
        // Every child this class ever booted, checked by pid (kill -0 semantics), not by a machine-wide pgrep.
        var alive = PackOracle.RecordedChildPids.Where(PackOracle.IsRecordedChildAlive).ToArray();
        await Assert.That(alive).IsEmpty();
    }


    private async Task PublicEntityWithInternalManyNav_BootsAndPersistsLines() {
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.PublicOrderInternalLine604);

        using var created = await oracle.Client.PostAsync(
            "/api/orders", new StringContent("""{"Code":"ORD1"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201);

        using var added = await oracle.Client.PostAsync(
            "/api/orders/ORD1/addline", new StringContent("""{"Qty":5}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)added.StatusCode).IsEqualTo(204);

        // OrderLine is a root here (no inverse), so it is listed at the top level rather than under the order.
        // The generated seed row (#595) is also listed, so assert the created line is present, not the count.
        using var lines = await oracle.Client.GetAsync("/api/orderlines");
        await Assert.That(lines.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var linesJson = JsonDocument.Parse(await lines.Content.ReadAsStringAsync());
        await Assert.That(linesJson.RootElement.EnumerateArray().Any(l => l.GetProperty("qty").GetInt32() == 5)).IsTrue();

        // F3 pin: the entity's JSON omits the non-public navigation; the nested route above reads it.
        using var order = await oracle.Client.GetAsync("/api/orders/ORD1");
        await Assert.That(order.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var orderJson = JsonDocument.Parse(await order.Content.ReadAsStringAsync());
        await Assert.That(orderJson.RootElement.TryGetProperty("lines", out _)).IsTrue();
    }

    private async Task PublicEntityWithInternalOwnedManyNav_ReadsLinesBackThroughNestedRoute() {
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.PublicOrderOwnedInternalLine604);

        using var created = await oracle.Client.PostAsync(
            "/api/orders", new StringContent("""{"Code":"ORD1"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201);

        using var added = await oracle.Client.PostAsync(
            "/api/orders/ORD1/addline", new StringContent("""{"Qty":5}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)added.StatusCode).IsEqualTo(204);

        using var lines = await oracle.Client.GetAsync("/api/orders/ORD1/lines");
        await Assert.That(lines.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var linesJson = JsonDocument.Parse(await lines.Content.ReadAsStringAsync());
        await Assert.That(linesJson.RootElement.GetArrayLength()).IsEqualTo(1);
        await Assert.That(linesJson.RootElement[0].GetProperty("qty").GetInt32()).IsEqualTo(5);
    }

    private async Task PublicEntityWithInternalUnidirectionalToOneNav_PersistsTheReceipt_DatabaseDoesNotEnforceOneToOne() {
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.PublicOrderInternalReceipt604);

        using var created = await oracle.Client.PostAsync(
            "/api/orders", new StringContent("""{"Code":"ORD1"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201);

        using var issued = await oracle.Client.PostAsync(
            "/api/orders/ORD1/issue", new StringContent("""{"Note":"paid"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)issued.StatusCode).IsEqualTo(204);

        // A unidirectional to-one target is a root, so it is listed at the top level (with the seed row, #595).
        using var receipts = await oracle.Client.GetAsync("/api/receipts");
        await Assert.That(receipts.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var receiptsJson = JsonDocument.Parse(await receipts.Content.ReadAsStringAsync());
        await Assert.That(receiptsJson.RootElement.EnumerateArray().Any(r => r.GetProperty("note").GetString() == "paid")).IsTrue();

        using var order = await oracle.Client.GetAsync("/api/orders/ORD1");
        using var orderJson = JsonDocument.Parse(await order.Content.ReadAsStringAsync());
        await Assert.That(orderJson.RootElement.TryGetProperty("receipt", out _)).IsTrue();
    }

    private async Task PublicChildWithInternalParentNav_BootsAndReadsLinesThroughNestedRoute() {
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.PublicLineInternalOrder604);

        using var created = await oracle.Client.PostAsync(
            "/api/orders", new StringContent("""{"Code":"ORD1"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201);

        using var added = await oracle.Client.PostAsync(
            "/api/orders/ORD1/addline", new StringContent("""{"Qty":5}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)added.StatusCode).IsEqualTo(204);

        // No 500 from a serialisation cycle: the line's internal Order navigation is omitted from its JSON.
        using var lines = await oracle.Client.GetAsync("/api/orders/ORD1/lines");
        await Assert.That(lines.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var linesJson = JsonDocument.Parse(await lines.Content.ReadAsStringAsync());
        await Assert.That(linesJson.RootElement.GetArrayLength()).IsEqualTo(1);
        await Assert.That(linesJson.RootElement[0].GetProperty("qty").GetInt32()).IsEqualTo(5);
        await Assert.That(linesJson.RootElement[0].TryGetProperty("order", out _)).IsTrue();
    }

    // F3: two orders keep their own lines apart after reload (a fresh request per read). The no-inverse one-to-many and the
    // unidirectional to-one have no route that loads the navigation (a root target has no nested route), so this pin runs
    // on the aggregate-child shape, where the nested route observes Lines through the generated Collection(...).LoadAsync().
    private async Task PublicEntityWithInternalOwnedManyNav_KeepsTwoOrdersLinesSeparate() {
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.PublicOrderOwnedInternalLine604);

        foreach (var code in new[] { "ORD1", "ORD2" }) {
            using var created = await oracle.Client.PostAsync(
                "/api/orders", new StringContent($$"""{"Code":"{{code}}"}""", Encoding.UTF8, "application/json"));
            await Assert.That((int)created.StatusCode).IsEqualTo(201);
        }
        foreach (var (code, qty) in new[] { ("ORD1", 5), ("ORD1", 6), ("ORD2", 7) }) {
            using var added = await oracle.Client.PostAsync(
                $"/api/orders/{code}/addline", new StringContent($$"""{"Qty":{{qty}}}""", Encoding.UTF8, "application/json"));
            await Assert.That((int)added.StatusCode).IsEqualTo(204);
        }

        async Task<int[]> QtysAsync(string code) {
            using var lines = await oracle.Client.GetAsync($"/api/orders/{code}/lines");
            using var json = JsonDocument.Parse(await lines.Content.ReadAsStringAsync());
            return json.RootElement.EnumerateArray().Select(l => l.GetProperty("qty").GetInt32()).Order().ToArray();
        }

        await Assert.That(await QtysAsync("ORD1")).IsEquivalentTo(new[] { 5, 6 });
        await Assert.That(await QtysAsync("ORD2")).IsEquivalentTo(new[] { 7 });
    }

    /// <summary>#791: EF could not determine the dependent side of a one-to-one pair and the host exited at boot. L-15b declares
    /// it (the required side, else the part of an owned pair, else the first declared), so the pair boots.</summary>
    private async Task PublicEntityWithBidirectionalInternalOneToOne_Boots_Issue791() {
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.PublicOrderInternalReceiptBidirectional604);

        using var list = await oracle.Client.GetAsync("/api/orders");
        await Assert.That(list.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    /// <summary>L-15b: the one-to-one write path through the host. <c>Issue</c> creates the owned part with its owner as the
    /// back-reference, so the part's NOT NULL unique key is set; the row is read back from the database by value.</summary>
    private async Task PublicEntityWithBidirectionalInternalOneToOne_IssueWritesThePart_ReadBackByValue() {
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.PublicOrderInternalReceiptBidirectional604);

        using var created = await oracle.Client.PostAsync(
            "/api/orders", new StringContent("""{"Code":"ORD1"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201);

        using var issued = await oracle.Client.PostAsync(
            "/api/orders/ORD1/issue", new StringContent("""{"Note":"paid"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)issued.StatusCode).IsEqualTo(204);

        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={oracle.DatabasePath};Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT r.note, o.code FROM Receipts r JOIN Orders o ON o.Id = r.OrderId";
        using var reader = command.ExecuteReader();
        var rows = new List<(string Note, string Code)>();
        while (reader.Read())
            rows.Add((reader.GetString(0), reader.GetString(1)));
        await Assert.That(rows).IsEquivalentTo(new[] { ("paid", "ORD1") });
    }

    /// <summary>#905: a <c>Binary</c> member is <c>byte[]</c> on the generated host (the property carries its
    /// materialization initializer, the seed passes a <c>byte[]</c>) and base64 over JSON, System.Text.Json's own
    /// encoding: a POST of <c>"AAE="</c> creates the row and a GET returns the same <c>"data":"AAE="</c>.</summary>
    private async Task BinaryProperty_CreatesAndReadsBackAsBase64() {
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.Binary905);

        // An absent required Binary member is the module's Required failure (400), not a null stored in the column.
        using var missing = await oracle.Client.PostAsync(
            "/api/blobs", new StringContent("""{"Code":"BL0"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)missing.StatusCode).IsEqualTo(400);

        using var created = await oracle.Client.PostAsync(
            "/api/blobs", new StringContent("""{"Code":"BL1","Data":"AAE="}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201);

        using var fetched = await oracle.Client.GetAsync("/api/blobs/BL1");
        await Assert.That(fetched.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await fetched.Content.ReadAsStringAsync());
        await Assert.That(json.RootElement.GetProperty("data").GetString()).IsEqualTo("AAE=");
    }

    /// <summary>#563: the generated schema mirrors the length and default constraints <c>Create</c> enforces, so a
    /// row written outside the domain is held to the same rule: a too-short value is refused by the length CHECK,
    /// and a column left out takes the declared default.</summary>
    private async Task GeneratedSchema_RefusesTooShortText_AndAppliesTheDeclaredDefault_Issue563() {
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.Constraints563);
        var databasePath = oracle.DatabasePath
            ?? throw new InvalidOperationException("the host created no database file");

        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={databasePath};Mode=ReadWrite");
        connection.Open();

        using (var tooShort = connection.CreateCommand()) {
            tooShort.CommandText = "INSERT INTO Carriers (Name) VALUES ('x')";
            var failure = await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(
                () => tooShort.ExecuteNonQueryAsync());
            await Assert.That(failure!.Message).Contains("CHECK constraint failed");
        }

        using (var accepted = connection.CreateCommand()) {
            accepted.CommandText = "INSERT INTO Carriers (Name) VALUES ('AB')";
            await Assert.That(await accepted.ExecuteNonQueryAsync()).IsEqualTo(1);
        }

        using var readBack = connection.CreateCommand();
        readBack.CommandText = "SELECT Active FROM Carriers WHERE Name = 'AB'";
        await Assert.That(Convert.ToInt64(await readBack.ExecuteScalarAsync(),
            System.Globalization.CultureInfo.InvariantCulture)).IsEqualTo(1L);
    }

    private async Task PublicEntityWithTwoWayNonOwnedInternalOneToOne_Boots_Issue791() {
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.PublicOrderInternalReceiptTwoWay604);

        using var list = await oracle.Client.GetAsync("/api/orders");
        await Assert.That(list.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    /// <summary>
    /// #560: a subscription is a function of persisted state. A restart (new process, new DbContext scope, the same SQLite
    /// file) must restore the parent's subscription registry, so clearing a stored hold runs the parent's <c>when</c>
    /// handler. Before the fix the registry was populated only by <c>Create</c>, so the handler never ran.
    /// </summary>
    private async Task StoredSubscription_IsRestoredAfterReload_SoTheParentHandlerRuns_Issue560(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await WithRunDirectory(async directory => {
            var options = new PackOracleBootOptions { RunDirectory = directory };
            string database;
            await using (var first = await PackOracle.BootAsync(PackOracleDomains.Shipment560, options: options)) {
                using var created = await first.Client.PostAsync(
                    "/api/shipments", new StringContent("""{"Reference":"S1"}""", Encoding.UTF8, "application/json"));
                await Assert.That((int)created.StatusCode).IsEqualTo(201);
                using var held = await first.Client.PostAsync(
                    "/api/shipments/S1/hold", new StringContent("""{"Reason":"docs"}""", Encoding.UTF8, "application/json"));
                await Assert.That((int)held.StatusCode).IsEqualTo(204);
                database = first.DatabasePath!;
            }

            int holdId;
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={database};Pooling=False")) {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT Id FROM CustomsHolds";
                holdId = Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            }

            // A restart: a new child process, a new DbContext scope, the same database file.
            await using var second = await PackOracle.BootAsync(PackOracleDomains.Shipment560, options: options);
            using var cleared = await second.Client.PostAsync(
                $"/api/shipments/S1/holds/{holdId}/clear",
                new StringContent("{}", Encoding.UTF8, "application/json"));
            await Assert.That((int)cleared.StatusCode).IsEqualTo(204);

            using var holds = JsonDocument.Parse(await second.Client.GetStringAsync("/api/shipments/S1/holds"));
            await Assert.That(holds.RootElement[0].GetProperty("cleared").GetBoolean()).IsTrue();

            using var shipment = JsonDocument.Parse(await second.Client.GetStringAsync("/api/shipments/S1"));
            await Assert.That(shipment.RootElement.GetProperty("note").GetString()).IsEqualTo("hold cleared");
        });
    }

    /// <summary>#594: a <c>GET</c> of an entity returns its declared collections and single links loaded, as the
    /// simulator's <c>get</c> shows them. A child reached through its parent's action is in the parent's JSON on the
    /// detail route, on the list route and on the nested collection route; the child's link back to its owner is the
    /// cycle the host's <c>ReferenceHandler.IgnoreCycles</c> breaks, so it reads back null instead of looping.</summary>
    private async Task GeneratedHost_GetLoadsNavigations_Issue594() {
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.Navigations594);

        using var created = await oracle.Client.PostAsync(
            "/api/orders", new StringContent("""{"Code":"ORD1"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201);

        using var added = await oracle.Client.PostAsync(
            "/api/orders/ORD1/addline", new StringContent("""{"Qty":5}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)added.StatusCode).IsEqualTo(204);

        using var tagged = await oracle.Client.PostAsync(
            "/api/orders/ORD1/tagit", new StringContent("""{"Label":"t1"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)tagged.StatusCode).IsEqualTo(204);

        // Detail: the collection and the single link both arrive loaded.
        using var detail = await oracle.Client.GetAsync("/api/orders/ORD1");
        await Assert.That(detail.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var detailJson = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        var lines = detailJson.RootElement.GetProperty("lines");
        await Assert.That(lines.GetArrayLength()).IsEqualTo(1);
        await Assert.That(lines[0].GetProperty("qty").GetInt32()).IsEqualTo(5);
        await Assert.That(detailJson.RootElement.GetProperty("tag").GetProperty("label").GetString()).IsEqualTo("t1");

        // List: each row is loaded the same way. The seed row (#595) is present too, so find ORD1 by its key.
        using var list = await oracle.Client.GetAsync("/api/orders");
        await Assert.That(list.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var listJson = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var row = listJson.RootElement.EnumerateArray().Single(o => o.GetProperty("code").GetString() == "ORD1");
        await Assert.That(row.GetProperty("lines").GetArrayLength()).IsEqualTo(1);
        await Assert.That(row.GetProperty("tag").GetProperty("label").GetString()).IsEqualTo("t1");

        // The nested collection route loads each item's own navigations; the item's link to its owner is the cycle
        // ReferenceHandler.IgnoreCycles breaks, so the body ends there instead of looping.
        using var children = await oracle.Client.GetAsync("/api/orders/ORD1/lines");
        await Assert.That(children.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var childrenJson = JsonDocument.Parse(await children.Content.ReadAsStringAsync());
        await Assert.That(childrenJson.RootElement.GetArrayLength()).IsEqualTo(1);
        var child = childrenJson.RootElement[0];
        await Assert.That(child.GetProperty("qty").GetInt32()).IsEqualTo(5);
        await Assert.That(child.GetProperty("order").GetProperty("code").GetString()).IsEqualTo("ORD1");
        // The owner's collection is loaded too, so the cycle shows where IgnoreCycles cut it: the child itself is null.
        var ownerLines = child.GetProperty("order").GetProperty("lines");
        await Assert.That(ownerLines.ValueKind).IsEqualTo(JsonValueKind.Array);
        await Assert.That(ownerLines.GetArrayLength()).IsEqualTo(1);
        await Assert.That(ownerLines[0].ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    private async Task GeneratedPublicEntityWithPublicNav_BootsAndServesOrderList() {
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.PublicOrderPublicLine604);

        using var list = await oracle.Client.GetAsync("/api/orders");
        await Assert.That(list.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        await Assert.That(json.RootElement.ValueKind).IsEqualTo(JsonValueKind.Array);
    }

    /// <summary>#595: the seed is opt-in. A default boot writes nothing, so a generated host cannot pollute the
    /// database it points at or reserve unique values; <c>--SeedDemoData true</c> still writes one row per entity.</summary>
    private async Task GeneratedInventoryApp_Seed_IsOptIn_Issue595() {
        await using (var plain = await PackOracle.BootAsync(PackOracleDomains.Inventory588)) {
            using var list = await plain.Client.GetAsync("/api/orders");
            using var json = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
            await Assert.That(json.RootElement.GetArrayLength()).IsEqualTo(0);
        }

        await using var seeded = await PackOracle.BootAsync(
            PackOracleDomains.Inventory588, options: new PackOracleBootOptions { SeedDemoData = true });
        using var seededList = await seeded.Client.GetAsync("/api/orders");
        using var seededJson = JsonDocument.Parse(await seededList.Content.ReadAsStringAsync());
        await Assert.That(seededJson.RootElement.GetArrayLength()).IsEqualTo(1);
    }

    /// <summary>#589: an entity without a natural key has a shadow <c>Id</c> no JSON body carries. Its create
    /// answers 201 with a <c>Location</c> naming the row EF just inserted, so the per-id routes the same host
    /// maps are reachable from the response a client already holds.</summary>
    private async Task Create_ShadowKeyEntity_AnswersCreatedWithAGettableLocation_Issue589(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var boot = await TestBootAsync(PackOracleDomains.Inventory588, share: true);
        var oracle = boot.Oracle;

        using var post = await oracle.Client.PostAsync("/api/orders",
            new StringContent("""{"Qty":2,"Total":5}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)post.StatusCode).IsEqualTo(201);

        var location = post.Headers.Location;
        await Assert.That(location).IsNotNull();
        await Assert.That(location!.OriginalString).StartsWith("/api/orders/");

        using var get = await oracle.Client.GetAsync(location);
        await Assert.That((int)get.StatusCode).IsEqualTo(200);
        using var json = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
        await Assert.That(json.RootElement.GetProperty("qty").GetInt64()).IsEqualTo(2);
    }


    private const string CounterTally = """
        Tally: public entity {
          Name: Text unique length(1, 20)
          N: Number default(0) range(0, 1000000)
          Bump: public action { assign N to N + 1 }
        }
        """;

    private static PackOracleDomain Counter(string name, string body) =>
        new(name, "domain Counter\nuses http\nuses sqlite\n" + body, "/api/tallies");

    private static async Task<string> WithRunDirectory(Func<string, Task> body) {
        var directory = Path.Combine(Path.GetTempPath(), "poly-schema-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try {
            await body(directory);
        }
        finally {
            Directory.Delete(directory, recursive: true);
        }
        return directory;
    }

    private static int ReadUserVersion(string database) {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={database};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task PostTally(PackOracle oracle, string json) {
        using var post = await oracle.Client.PostAsync("/api/tallies", new StringContent(json, Encoding.UTF8, "application/json"));
        await Assert.That((int)post.StatusCode).IsEqualTo(201);
    }

    private static async Task AssertRefusedAtStartup(string directory, PackOracleDomain model, params string[] expected) {
        PackOracleBootException? failure = null;
        try {
            await using var unexpected = await PackOracle.BootAsync(model, options: new PackOracleBootOptions { RunDirectory = directory });
        }
        catch (PackOracleBootException refused) {
            failure = refused;
        }
        await Assert.That(failure).IsNotNull().Because("the app must exit at startup, not listen");
        await Assert.That(failure!.ExitCode).IsNotNull();
        await Assert.That(failure.ExitCode).IsNotEqualTo(0);
        foreach (var text in expected)
            await Assert.That(failure.ErrorTail).Contains(text);
        await Assert.That(failure.ErrorTail.Split('\n').Count(l => l.Contains("counter.db", StringComparison.Ordinal))).IsEqualTo(1);
    }

    /// <summary>S-decl: a database made by a different schema fails at startup, not on the first request.
    /// Each change here makes the old file unusable (a column, a rename, a table).</summary>
    private async Task Boot_OldSchemaDatabase_ExitsWithClearMessage(string change, string changedBody, CancellationToken cancellationToken) {
        _ = cancellationToken;
        await WithRunDirectory(async directory => {
            await using (var first = await PackOracle.BootAsync(
                Counter("SchemaA", CounterTally), options: new PackOracleBootOptions { RunDirectory = directory })) {
                await PostTally(first, """{"Name":"t1"}""");
            }
            var database = Path.Combine(directory, "counter.db");
            var before = ReadUserVersion(database);

            await AssertRefusedAtStartup(
                directory, Counter("SchemaB", changedBody),
                "different version of the model", "counter.db");

            await Assert.That(before).IsNotEqualTo(0);
            await Assert.That(ReadUserVersion(database)).IsEqualTo(before);
            _ = change;
        });
    }


    private async Task Boot_SameSchema_Twice_Serves(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await WithRunDirectory(async directory => {
            var options = new PackOracleBootOptions { RunDirectory = directory };
            await using (var first = await PackOracle.BootAsync(Counter("SchemaA", CounterTally), options: options))
                await PostTally(first, """{"Name":"t1"}""");

            await using var second = await PackOracle.BootAsync(Counter("SchemaA", CounterTally), options: options);
            using var seen = JsonDocument.Parse(await second.Client.GetStringAsync("/api/tallies"));
            await Assert.That(NamesOf(seen)).Contains("t1");
            await PostTally(second, """{"Name":"t2"}""");
        });
    }


    /// <summary>A file with tables and <c>user_version = 0</c> (made before this slice, or by another tool) cannot be
    /// vouched for, so it is a different schema: fail closed.</summary>
    [Test]
    public async Task Boot_DatabaseWithTablesAndNoSchemaId_IsRefused(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await WithRunDirectory(async directory => {
            var database = Path.Combine(directory, "counter.db");
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={database};Pooling=False")) {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE Tallies (Id INTEGER PRIMARY KEY, name TEXT, n INTEGER)";
                command.ExecuteNonQuery();
            }

            await AssertRefusedAtStartup(directory, Counter("SchemaA", CounterTally), "no schema id", "different version of the model", "counter.db");
        });
    }

    private static List<string> NamesOf(JsonDocument array) =>
        array.RootElement.EnumerateArray()
            .Select(e => e.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "")
            .ToList();

    private async Task Boot_SubsetDomain_ServesJsonList(PackOracleDomain fixture) {
        await AssertServesJsonList(fixture);
    }


    private static async Task AssertServesJsonList(PackOracleDomain fixture) {
        await using var oracle = await PackOracle.BootAsync(fixture);
        using var response = await oracle.Client.GetAsync(fixture.ListPath);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(json.RootElement.ValueKind).IsEqualTo(JsonValueKind.Array);
    }

















    /// <summary>P-14a: a failure's status comes from its typed kind and every failure body is ProblemDetails.
    /// Every case parses the body and checks status, title (the kind), detail, and the path and guard the kind carries.</summary>
    private async Task Failure_KindDrivesStatus_AndBodyIsProblemDetails(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(
            PackOracleDomains.Failures687, options: new PackOracleBootOptions { SeedDemoData = true });

        static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

        static async Task ExpectProblem(HttpResponseMessage response, int status, string title,
            string? detail, string? elementPath, string? guard, string expectedCode) {
            await Assert.That((int)response.StatusCode).IsEqualTo(status);
            await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/problem+json");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = json.RootElement;
            string? Text(string name) => root.TryGetProperty(name, out var v) ? v.GetString() : null;
            await Assert.That(root.GetProperty("status").GetInt32()).IsEqualTo(status);
            await Assert.That(root.GetProperty("title").GetString()).IsEqualTo(title);
            await Assert.That(Text("detail")).IsEqualTo(detail);
            await Assert.That(Text("elementPath")).IsEqualTo(elementPath);
            await Assert.That(Text("guard")).IsEqualTo(guard);
            await Assert.That(Text("code")).IsEqualTo(expectedCode);
            await Assert.That(root.TryGetProperty("kind", out _)).IsFalse();
        }

        // Range: 400.
        using var range = await oracle.Client.PostAsync("/api/children", Json("""{"Code":"A1","Qty":500}"""));
        await ExpectProblem(range, 400, "Range", "'Qty' must be <= 100.", "Child.Qty", null,
            "Failures.Child.Qty.Range");

        // Unique: 409.
        using var first = await oracle.Client.PostAsync("/api/children", Json("""{"Code":"A1","Qty":5}"""));
        await Assert.That((int)first.StatusCode).IsEqualTo(201);
        using var duplicate = await oracle.Client.PostAsync("/api/children", Json("""{"Code":"A1","Qty":5}"""));
        await ExpectProblem(duplicate, 409, "Unique",
            "Unique constraint violated: 'Code' value is already used on another 'Child'.", "Child.Code", null,
            "Failures.Child.Code.Unique");

        // Link: the action's second create into the now-occupied to-one is 409. Node has no natural
        // key, so its opt-in seed row (#595) is routed by the shadow id.
        using var relinked = await oracle.Client.PostAsync("/api/nodes/1/extend", Json("{}"));
        await ExpectProblem(relinked, 409, "Link",
            "Cannot add a second link on 'next': the source already has a target.", "Node.next", null,
            "Failures.Node.next.Link");

        // Stage: an action the current stage does not offer is 409 and names the stage.
        using var ticket = await oracle.Client.PostAsync("/api/tickets", Json("""{"Code":"T1","Ok":false}"""));
        await Assert.That((int)ticket.StatusCode).IsEqualTo(201);
        using var cancelled = await oracle.Client.PostAsync("/api/tickets/T1/cancel", Json("{}"));
        await Assert.That((int)cancelled.StatusCode).IsEqualTo(204);
        using var cancelledAgain = await oracle.Client.PostAsync("/api/tickets/T1/cancel", Json("{}"));
        await ExpectProblem(cancelledAgain, 409, "Stage",
            "'Cancel' requires stage 'Draft' on entity 'Ticket'.", "Ticket.Cancel", "Draft",
            "Failures.Ticket.Cancel.Stage.Draft");

        // Policy: a require guard that does not hold is 422 and names the policy.
        using var open = await oracle.Client.PostAsync("/api/tickets", Json("""{"Code":"T2","Ok":false}"""));
        await Assert.That((int)open.StatusCode).IsEqualTo(201);
        using var blocked = await oracle.Client.PostAsync("/api/tickets/T2/go", Json("{}"));
        await ExpectProblem(blocked, 422, "Policy", "'Go' blocked by policy 'IsOk'.", "Ticket.Go", "IsOk",
            "Failures.Ticket.Go.IsOk");

        // Unknown id: 404, no detail.
        using var missing = await oracle.Client.GetAsync("/api/children/ZZZ");
        await ExpectProblem(missing, 404, "Not Found", null, null, null, "failures.child_not_found");
    }

    /// <summary>
    /// #562: the unique check in <c>Create</c> is check-then-act, so concurrent creates of one key both pass
    /// it. The database's unique index is the authority; the request that loses must answer the same 409
    /// ProblemDetails the pre-check gives, never a 500, and one row must exist. Twelve requests are fired
    /// together because the pre-check window is one round trip wide.
    /// </summary>
    private async Task Create_ConcurrentSameUniqueKey_OneCreatedRestUniqueConflict_Issue562(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.Failures687);

        static StringContent Json() => new("""{"Code":"RACE","Qty":5}""", Encoding.UTF8, "application/json");

        var responses = await Task.WhenAll(Enumerable.Range(0, 12)
            .Select(_ => oracle.Client.PostAsync("/api/children", Json())));
        try {
            var statuses = responses.Select(r => (int)r.StatusCode).ToArray();
            await Assert.That(statuses.Count(s => s == 201)).IsEqualTo(1)
                .Because("exactly one create may win the unique key; got " + string.Join(",", statuses));

            foreach (var loser in responses.Where(r => (int)r.StatusCode != 201)) {
                await Assert.That((int)loser.StatusCode).IsEqualTo(409)
                    .Because("a duplicate unique key is a conflict, never a server error");
                await Assert.That(loser.Content.Headers.ContentType?.MediaType).IsEqualTo("application/problem+json");
                using var problem = JsonDocument.Parse(await loser.Content.ReadAsStringAsync());
                await Assert.That(problem.RootElement.GetProperty("status").GetInt32()).IsEqualTo(409);
                await Assert.That(problem.RootElement.GetProperty("title").GetString()).IsEqualTo("Unique");
                await Assert.That(problem.RootElement.GetProperty("detail").GetString())
                    .IsEqualTo("Unique constraint violated: 'Code' value is already used on another 'Child'.");
                await Assert.That(problem.RootElement.GetProperty("elementPath").GetString()).IsEqualTo("Child.Code");
            }

            using var list = JsonDocument.Parse(await oracle.Client.GetStringAsync("/api/children"));
            var rows = list.RootElement.EnumerateArray()
                .Count(row => row.EnumerateObject()
                    .Any(property => string.Equals(property.Name, "code", StringComparison.OrdinalIgnoreCase)
                        && property.Value.GetString() == "RACE"));
            await Assert.That(rows).IsEqualTo(1);
        }
        finally {
            foreach (var response in responses)
                response.Dispose();
        }
    }

    /// <summary>P-13a (#912): the host hands the module the stored link. The first create into an empty <c>next</c>
    /// lands; every later one is the module's own 409 Link and creates no second row. <c>/api/nodes/1</c> is the
    /// opt-in seed row (#595, #589), so the count is measured against the count before the first call.</summary>
    private async Task Action_CreateIntoOccupiedToOne_IsLinkConflict_AndCreatesNoSecondRow_Issue912(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(
            PackOracleDomains.NodeLink912, options: new PackOracleBootOptions { SeedDemoData = true });

        async Task<int> CountAsync() {
            using var list = JsonDocument.Parse(await oracle.Client.GetStringAsync("/api/nodes"));
            return list.RootElement.GetArrayLength();
        }

        async Task<HttpResponseMessage> ExtendAsync() =>
            await oracle.Client.PostAsync("/api/nodes/1/extend", new StringContent("{}", Encoding.UTF8, "application/json"));

        var seed = await CountAsync();

        using var first = await ExtendAsync();
        await Assert.That((int)first.StatusCode).IsEqualTo(204);
        await Assert.That(await CountAsync()).IsEqualTo(seed + 1);

        foreach (var attempt in new[] { "second", "third" }) {
            using var again = await ExtendAsync();
            await Assert.That((int)again.StatusCode).IsEqualTo(409).Because(attempt);
            await Assert.That(again.Content.Headers.ContentType?.MediaType).IsEqualTo("application/problem+json");
            using var problem = JsonDocument.Parse(await again.Content.ReadAsStringAsync());
            await Assert.That(problem.RootElement.GetProperty("title").GetString()).IsEqualTo("Link");
            await Assert.That(await CountAsync()).IsEqualTo(seed + 1).Because(attempt);
        }
    }

    /// <summary>P-13a (#658, action half): <c>Triage</c> requires <c>Assigned</c> (<c>assignee exists</c>). The task is
    /// filed in one request and triaged in the next, so the assignee is only known from the stored link.</summary>
    private async Task Action_GuardOverStoredToOne_SeesTheAssignee_Issue658(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.Desk658);

        static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

        using var user = await oracle.Client.PostAsync("/api/users", Json("""{"Email":"a@x.io"}"""));
        await Assert.That((int)user.StatusCode).IsEqualTo(201);
        using var project = await oracle.Client.PostAsync("/api/projects", Json("""{"Key":"P1"}"""));
        await Assert.That((int)project.StatusCode).IsEqualTo(201);

        using var filed = await oracle.Client.PostAsync("/api/projects/P1/filetask", Json("""{"WhoId":"a@x.io"}"""));
        await Assert.That((int)filed.StatusCode).IsEqualTo(204);

        using var triaged = await oracle.Client.PostAsync("/api/projects/P1/tasks/1/triage", Json("{}"));
        await Assert.That((int)triaged.StatusCode).IsEqualTo(204).Because(await triaged.Content.ReadAsStringAsync());

        using var tasks = JsonDocument.Parse(await oracle.Client.GetStringAsync("/api/projects/P1/tasks"));
        await Assert.That(tasks.RootElement.GetArrayLength()).IsEqualTo(1);
        await Assert.That(tasks.RootElement[0].GetProperty("currentStage").GetString()).IsEqualTo("Done");
    }

    /// <summary>P-13a (#658): a guard through a to-one of a ROOT entity (the shape of crm's Lead.Convert; the guard
    /// reads <c>account</c>, which is not the route parent) answers as the simulator does for the same document
    /// and steps: the status says what the simulator's <c>Invoke</c> outcome says, and a refusal names the same
    /// guard as <c>PolySurfaceHarness.Invoke(...).Result.FailedGuards</c>.</summary>
    private async Task Action_GuardThroughToOneOfRoot_AnswersAsTheSimulatorDoes_Issue658(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var fixture = PackOracleDomains.LeadConvert658;

        var harness = PolySurfaceHarness.New();
        var workspace = harness.Open("leads");
        await Assert.That(harness.Define(workspace, fixture.Poly).Success).IsTrue();
        var lead = harness.Create(workspace, "Lead", """{"Name":"L1"}""").InstanceId;
        var steps = new[] { "Convert", "Attach", "Convert" };
        var simulated = steps.Select(action => harness.Invoke(workspace, lead, action).Result).ToArray();
        await Assert.That(simulated.Select(r => r.Succeeded).ToArray()).IsEquivalentTo(new[] { false, true, true });
        await Assert.That(simulated[0].FailedGuards.Single()).IsEqualTo("HasAccount");

        await using var oracle = await PackOracle.BootAsync(fixture);
        using var created = await oracle.Client.PostAsync(
            "/api/leads", new StringContent("""{"Name":"L1"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201);

        for (var i = 0; i < steps.Length; i++) {
            using var response = await oracle.Client.PostAsync(
                $"/api/leads/L1/{steps[i].ToLowerInvariant()}", new StringContent("{}", Encoding.UTF8, "application/json"));
            var body = await response.Content.ReadAsStringAsync();
            await Assert.That(response.IsSuccessStatusCode).IsEqualTo(simulated[i].Succeeded).Because($"step {i} {steps[i]}: {body}");
            if (!simulated[i].Succeeded) {
                using var problem = JsonDocument.Parse(body);
                await Assert.That(problem.RootElement.GetProperty("guard").GetString()).IsEqualTo(simulated[i].FailedGuards.Single());
            }
        }
    }

    /// <summary>#658, the refusal half of the issue's own child route: a task filed with no assignee. The guard reads a
    /// to-one that is genuinely absent, so the policy is false in both hosts; HTTP answers the simulator's own guard
    /// name with the policy status, and the stage does not move.</summary>
    private async Task Action_GuardOverAbsentToOne_RefusesAsTheSimulatorDoes_Issue658(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var fixture = PackOracleDomains.DeskUnassigned658;

        var harness = PolySurfaceHarness.New();
        var workspace = harness.Open("desk");
        var defined = harness.Define(workspace, fixture.Poly);
        await Assert.That(defined.Success).IsTrue().Because(defined.Summary);
        var project = harness.Create(workspace, "Project", """{"Key":"P2"}""").InstanceId;
        var filed = harness.Invoke(workspace, project, "FileUnassigned").Result;
        await Assert.That(filed.Succeeded).IsTrue().Because($"simulator FileUnassigned: {filed.ErrorMessage}");
        var listed = harness.List(workspace, "Task").Data;
        var task = ((listed?["instances"] as System.Text.Json.Nodes.JsonArray)?
            .Select(i => i?["instanceId"]?.GetValue<string>()).OfType<string>() ?? []).Single();
        var refused = harness.Invoke(workspace, task, "Triage").Result;
        await Assert.That(refused.Succeeded).IsFalse();
        await Assert.That(refused.FailedGuards.Single()).IsEqualTo("Assigned");

        await using var oracle = await PackOracle.BootAsync(fixture);
        static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

        using var created = await oracle.Client.PostAsync("/api/projects", Json("""{"Key":"P2"}"""));
        await Assert.That((int)created.StatusCode).IsEqualTo(201);

        // The task is the only row in Tasks: a task is not a root and is never seeded (#595).
        using var filedOverHttp = await oracle.Client.PostAsync("/api/projects/P2/fileunassigned", Json("{}"));
        await Assert.That((int)filedOverHttp.StatusCode).IsEqualTo(204).Because(await filedOverHttp.Content.ReadAsStringAsync());

        using var refusedOverHttp = await oracle.Client.PostAsync("/api/projects/P2/tasks/1/triage", Json("{}"));
        var body = await refusedOverHttp.Content.ReadAsStringAsync();
        await Assert.That((int)refusedOverHttp.StatusCode).IsEqualTo(422).Because(body);
        await Assert.That(refusedOverHttp.Content.Headers.ContentType?.MediaType).IsEqualTo("application/problem+json");
        using (var problem = JsonDocument.Parse(body)) {
            await Assert.That(problem.RootElement.GetProperty("title").GetString()).IsEqualTo("Policy");
            await Assert.That(problem.RootElement.GetProperty("guard").GetString()).IsEqualTo(refused.FailedGuards.Single());
        }

        using var row = JsonDocument.Parse(await oracle.Client.GetStringAsync("/api/projects/P2/tasks/1"));
        await Assert.That(row.RootElement.GetProperty("currentStage").GetString()).IsEqualTo("Todo");
    }

    /// <summary>#559: a <c>Decimal</c> with a <c>range</c> is stored as TEXT on SQLite, so a CHECK that compares it as
    /// text refuses valid values (<c>"9" &gt; "1000000"</c>) and the create answers 500. Every value inside the
    /// declared range must save and read back exactly; an out-of-range value is refused by <c>Create</c> as
    /// <c>400 Range</c>, not by the database.</summary>
    private async Task DecimalRange_EveryValidValueSaves_AndOutOfRangeIsCreateRange_Issue559(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.Shipment559);
        static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

        // The issue's table (9, 99, 2000, 500000, 1000000 and 10, which used to pass by luck), plus both bounds and
        // fractional values, which a numeric comparison must also keep.
        var valid = new[] { ("REF-1", 9m), ("REF-2", 99m), ("REF-3", 2000m), ("REF-4", 500000m), ("REF-5", 1000000m),
            ("REF-6", 10m), ("REF-7", 0m), ("REF-8", 0.01m), ("REF-9", 999999.99m),
            ("REF-10", 1000000.00m), ("REF-11", 0.00m) };
        foreach (var (reference, declared) in valid) {
            using var created = await oracle.Client.PostAsync(
                "/api/shipments", Json($$"""{"Reference":"{{reference}}","WeightKg":500,"Declared":{{declared.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}"""));
            await Assert.That((int)created.StatusCode).IsEqualTo(201)
                .Because($"{declared}: {await created.Content.ReadAsStringAsync()}");

            using var row = JsonDocument.Parse(await oracle.Client.GetStringAsync($"/api/shipments/{reference}"));
            await Assert.That(row.RootElement.GetProperty("declared").GetDecimal()).IsEqualTo(declared);
        }

        foreach (var (reference, declared) in new[] { ("REF-HI", "1000001"), ("REF-LO", "-1") }) {
            using var refused = await oracle.Client.PostAsync(
                "/api/shipments", Json($$"""{"Reference":"{{reference}}","WeightKg":500,"Declared":{{declared}}}"""));
            var body = await refused.Content.ReadAsStringAsync();
            await Assert.That((int)refused.StatusCode).IsEqualTo(400).Because($"{declared}: {body}");
            using var problem = JsonDocument.Parse(body);
            await Assert.That(problem.RootElement.GetProperty("title").GetString()).IsEqualTo("Range").Because(declared);
        }

        using var all = JsonDocument.Parse(await oracle.Client.GetStringAsync("/api/shipments"));
        var references = all.RootElement.EnumerateArray().Select(s => s.GetProperty("reference").GetString()).ToArray();
        await Assert.That(references.Count(r => r is "REF-HI" or "REF-LO")).IsEqualTo(0);

        // Whole-number bounds above 2^53 are not doubles: 9007199254740993 is 9007199254740992.0 as a REAL. The CHECK
        // must round the bound and the stored value the same way, or the value at the bound is refused.
        foreach (var (code, amount) in new[] { ("VLT-1", 9007199254740993m), ("VLT-2", 9007199254740995m), ("VLT-3", 9007199254741000m) }) {
            using var created = await oracle.Client.PostAsync(
                "/api/vaults", Json($$"""{"Code":"{{code}}","Amount":{{amount.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}"""));
            await Assert.That((int)created.StatusCode).IsEqualTo(201)
                .Because($"{amount}: {await created.Content.ReadAsStringAsync()}");
            using var row = JsonDocument.Parse(await oracle.Client.GetStringAsync($"/api/vaults/{code}"));
            await Assert.That(row.RootElement.GetProperty("amount").GetDecimal()).IsEqualTo(amount);
        }

        foreach (var (code, amount) in new[] { ("VLT-LO", "9007199254740992"), ("VLT-HI", "9007199254741001") }) {
            using var refusedBound = await oracle.Client.PostAsync(
                "/api/vaults", Json($$"""{"Code":"{{code}}","Amount":{{amount}}}"""));
            await Assert.That((int)refusedBound.StatusCode).IsEqualTo(400).Because($"{amount}: {await refusedBound.Content.ReadAsStringAsync()}");
        }
    }

    /// <summary>#620 (slice P-03): an action that applies an effect and then fails must persist nothing.
    /// The rejected request has already bumped Capacity in memory; a save on the failure branch commits it.
    /// The second call is A3's pin on D2: a failed request must leave no pending change for the next
    /// request's save to flush, so the successful call must see the capacity the failure never saved.</summary>
    private async Task ActionFailure_DoesNotPersistPartialWrites(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.Warehouse620);

        using var created = await oracle.Client.PostAsync(
            "/api/warehouses",
            new StringContent("""{"Code":"WH2","Capacity":100}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201);

        // Used range(0, 100000) rejects 999999 after Capacity has already been incremented.
        using var rejected = await oracle.Client.PostAsync(
            "/api/warehouses/WH2/bad",
            new StringContent("""{"Units":999999}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)rejected.StatusCode).IsEqualTo(400);

        using var snapshot = JsonDocument.Parse(await oracle.Client.GetStringAsync("/api/warehouses/WH2"));
        await Assert.That(snapshot.RootElement.GetProperty("capacity").GetInt64()).IsEqualTo(100);
        await Assert.That(snapshot.RootElement.GetProperty("used").GetInt64()).IsEqualTo(0);

        using var accepted = await oracle.Client.PostAsync(
            "/api/warehouses/WH2/bad",
            new StringContent("""{"Units":100000}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)accepted.StatusCode).IsEqualTo(204);

        using var after = JsonDocument.Parse(await oracle.Client.GetStringAsync("/api/warehouses/WH2"));
        await Assert.That(after.RootElement.GetProperty("capacity").GetInt64()).IsEqualTo(101);
        await Assert.That(after.RootElement.GetProperty("used").GetInt64()).IsEqualTo(100000);
    }

    /// <summary>L-24b: a value type's properties are init-only; an action's value-typed parameter still binds from the
    /// JSON body over HTTP (System.Text.Json writes an init accessor), so the action sees a non-null value.</summary>
    private async Task ValueTypePayload_BindsOverHttp_WithInitOnlyProperties(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var fixture = new PackOracleDomain(
            "ValueBinding24b",
            """
            domain Billing24b
            uses http
            uses sqlite

            Cost24b: public value {
              Amount: Number
              Currency: Text
            }

            Invoice24b: public entity {
              Code: Text unique length(3, 8)
              Hits: Number default(0)
              Charge: public action (cost: Cost24b) { if (cost != null) { assign Hits to 7 } }
            }
            """,
            "/api/invoice24bs");
        await using var oracle = await PackOracle.BootAsync(fixture);

        using var created = await oracle.Client.PostAsync(
            "/api/invoice24bs",
            new StringContent("""{"Code":"INV1"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201);

        using var charged = await oracle.Client.PostAsync(
            "/api/invoice24bs/INV1/charge",
            new StringContent("""{"Cost":{"Amount":5,"Currency":"USD"}}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)charged.StatusCode).IsEqualTo(204);

        using var after = JsonDocument.Parse(await oracle.Client.GetStringAsync("/api/invoice24bs/INV1"));
        await Assert.That(after.RootElement.GetProperty("hits").GetInt64()).IsEqualTo(7);
    }

    /// <summary>#653 (slice P-03) success-path pin: the save must still run when the action succeeds.
    /// Green on master by construction — it fails only under the over-correction (a handler that never
    /// saves), which the row's red test cannot catch.</summary>
    private async Task ActionSuccess_PersistsEffects(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.Tally653);

        using var created = await oracle.Client.PostAsync(
            "/api/tallies",
            new StringContent("""{"Name":"t1"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201);

        using var bumped = await oracle.Client.PostAsync(
            "/api/tallies/t1/bump",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        await Assert.That((int)bumped.StatusCode).IsEqualTo(204);

        using var snapshot = JsonDocument.Parse(await oracle.Client.GetStringAsync("/api/tallies/t1"));
        await Assert.That(snapshot.RootElement.GetProperty("n").GetInt64()).IsEqualTo(1);
    }

    /// <summary>#626: a stage-guarded action is a read-modify-write of one aggregate, and eight requests fired
    /// together all read the pre-transition stage. The host's save is the arbiter: exactly one <c>Ship</c> commits,
    /// every other request is a 409 — the host's <c>Conflict</c>, or the module's <c>Stage</c> once the winner's row is
    /// what the loser read — never a second transition and never a 500. The seeded order is row 1 (#595); the entity
    /// has no natural key, so the route key is the shadow id.</summary>
    private async Task Ship_ConcurrentStageGuardedAction_OneTransitionRestConflict_Issue626(CancellationToken cancellationToken) {
        _ = cancellationToken;
        // The order under race is the host's seeded row 1, and seeding is opt-in (#595).
        await using var oracle = await PackOracle.BootAsync(
            PackOracleDomains.Inventory626, options: new PackOracleBootOptions { SeedDemoData = true });

        static StringContent Empty() => new("{}", Encoding.UTF8, "application/json");

        using (var submitted = await oracle.Client.PostAsync("/api/orders/1/submit", Empty()))
            await Assert.That((int)submitted.StatusCode).IsEqualTo(204);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => oracle.Client.PostAsync("/api/orders/1/ship", Empty())));
        try {
            var statuses = responses.Select(r => (int)r.StatusCode).ToArray();
            await Assert.That(statuses.Count(s => s == 204)).IsEqualTo(1)
                .Because("exactly one save may win the transition; got " + string.Join(",", statuses));

            foreach (var loser in responses.Where(r => (int)r.StatusCode != 204)) {
                await Assert.That((int)loser.StatusCode).IsEqualTo(409)
                    .Because("a save that lost the race is a conflict, never a second transition and never a server error");
                await Assert.That(loser.Content.Headers.ContentType?.MediaType).IsEqualTo("application/problem+json");
                using var problem = JsonDocument.Parse(await loser.Content.ReadAsStringAsync());
                await Assert.That(problem.RootElement.GetProperty("status").GetInt32()).IsEqualTo(409);
                // Either the module's Stage guard read the committed Shipped row, or the host's token lost the race:
                // both are 409, and #653 pins the token's own title because there is no guard in the way.
                await Assert.That(problem.RootElement.GetProperty("title").GetString() is "Stage" or "Conflict").IsTrue()
                    .Because("a lost save is the host's Conflict, and a guard that read the committed row is Stage");
            }
        }
        finally {
            foreach (var response in responses)
                response.Dispose();
        }

        using var after = JsonDocument.Parse(await oracle.Client.GetStringAsync("/api/orders/1"));
        await Assert.That(after.RootElement.GetProperty("currentStage").GetString()).IsEqualTo("Shipped");
    }

    /// <summary>#653: 30 concurrent <c>assign N to N + 1</c> calls are 30 read-modify-writes of one row, so the
    /// host's save is the arbiter. Every success applied exactly one increment to the value it read, so the number
    /// of 200s equals the stored <c>N</c>; every other request is the 409 Conflict, and none is a 500.</summary>
    private async Task Bump_ConcurrentIncrements_SuccessesEqualFinalValue_Issue653(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.Tally653);

        using (var created = await oracle.Client.PostAsync(
            "/api/tallies", new StringContent("""{"Name":"t1"}""", Encoding.UTF8, "application/json")))
            await Assert.That((int)created.StatusCode).IsEqualTo(201);

        var responses = await Task.WhenAll(Enumerable.Range(0, 30)
            .Select(_ => oracle.Client.PostAsync(
                "/api/tallies/t1/bump", new StringContent("{}", Encoding.UTF8, "application/json"))));
        try {
            var statuses = responses.Select(r => (int)r.StatusCode).ToArray();
            var successes = statuses.Count(s => s == 204);
            await Assert.That(successes).IsGreaterThanOrEqualTo(1);
            await Assert.That(statuses.Count(s => s is not (204 or 409))).IsEqualTo(0)
                .Because("a lost update is a conflict, never a server error; got " + string.Join(",", statuses));

            foreach (var loser in responses.Where(r => (int)r.StatusCode == 409)) {
                await Assert.That(loser.Content.Headers.ContentType?.MediaType).IsEqualTo("application/problem+json");
                using var problem = JsonDocument.Parse(await loser.Content.ReadAsStringAsync());
                await Assert.That(problem.RootElement.GetProperty("title").GetString()).IsEqualTo("Conflict");
                await Assert.That(problem.RootElement.GetProperty("detail").GetString())
                    .Contains("'Tally'").And.Contains("'t1'");
            }

            using var snapshot = JsonDocument.Parse(await oracle.Client.GetStringAsync("/api/tallies/t1"));
            await Assert.That(snapshot.RootElement.GetProperty("n").GetInt64()).IsEqualTo(successes)
                .Because("each 200 applied exactly one increment to the value it read, and no increment is lost");
        }
        finally {
            foreach (var response in responses)
                response.Dispose();
        }
    }

    /// <summary>#675 (Q13 ruling, 2026-11-12): a designated <c>initial(Open)</c> is honoured on the HTTP
    /// create leg. <c>Draft</c> is declared first, so a row in <c>Draft</c> is the old implicit rule. The
    /// unique <c>Code</c> gives the POST a Location and the created row its own route, so #589's missing
    /// synthetic id and the #595 seed row cannot be mistaken for the row this test made.</summary>
    private async Task Create_DesignatedInitialStage_HonouredOverHttp(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.Fulfillment675);

        using var created = await oracle.Client.PostAsync(
            "/api/orders",
            new StringContent("""{"Code":"JS-1"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201);

        using var read = await oracle.Client.GetAsync("/api/orders/JS-1");
        await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var row = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        await Assert.That(row.RootElement.GetProperty("currentStage").GetString()).IsEqualTo("Open");
    }

    /// <summary>L-08b half 2 (#683 row L-08): an omitted required value over HTTP is the module's own 400 Required, not
    /// an invented zero. The row's own name: Product.Price is a required Number.</summary>
    private async Task PostProduct_OmittedRequiredPrice_Returns400Required(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var boot = await TestBootAsync(PackOracleDomains.Inventory588, share: true);
        var oracle = boot.Oracle;

        using var omitted = await oracle.Client.PostAsync(
            "/api/products", new StringContent("""{"Sku":"AB1","Name":"Hammer"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)omitted.StatusCode).IsEqualTo(400);
        await Assert.That(omitted.Content.Headers.ContentType?.MediaType).IsEqualTo("application/problem+json");
        using var problem = JsonDocument.Parse(await omitted.Content.ReadAsStringAsync());
        await Assert.That(problem.RootElement.GetProperty("title").GetString()).IsEqualTo("Required");
        await Assert.That(problem.RootElement.GetProperty("elementPath").GetString()).IsEqualTo("Product.Price");

        using var absentTwin = await oracle.Client.PostAsync(
            "/api/products", new StringContent("""{"Sku":"AB1","Name":"Hammer","Price":null}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)absentTwin.StatusCode).IsEqualTo(400);

        using var supplied = await oracle.Client.PostAsync(
            "/api/products", new StringContent("""{"Sku":"AB1","Name":"Hammer","Price":0}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)supplied.StatusCode).IsEqualTo(201);
    }

    private static DepthStep Row(string entity, string key, string path, string http, string? sim = null) =>
        new(entity, key, null, path, http, sim ?? http);

    /// <summary>P-11b (#687; owner ruling 2026-11-14, "the create request carries the link"): a section created over HTTP
    /// carries its course as the course's key. The university flow (course, section, student, enroll, close) answers what
    /// the simulator answers, step by step and by value, and the policy that reads through the link agrees on both sides.</summary>
    private async Task PostSection_CarryingItsCourseKey_RunsTheUniversityFlowLikeTheSimulator(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.CreateLink11b, [
            Row("Course", "CS101", "/api/courses", """{"Code":"CS101","Credits":4}"""),
            Row("Course", "CS102", "/api/courses", """{"Code":"CS102","Credits":1}"""),
            Row("Section", "S1", "/api/sections", """{"Code":"S1","Cap":10,"CourseId":"@Course:CS101"}""", """{"Code":"S1","Cap":10,"course":"@Course:CS101"}"""),
            Row("Section", "S2", "/api/sections", """{"Code":"S2","Cap":10,"CourseId":"@Course:CS102"}""", """{"Code":"S2","Cap":10,"course":"@Course:CS102"}"""),
            Row("Student", "ann", "/api/students", """{"Email":"ann@x.io"}"""),
            Act("Student", "ann", "Enroll", "/api/students/ann@x.io/enroll", http: """{"OfferingId":"@Section:S1"}""", sim: """{"offering":"@Section:S1"}"""),
            Act("Section", "S1", "Close", "/api/sections/S1/close"),
            Act("Section", "S2", "Close", "/api/sections/S2/close"),
        ], [
            new DepthRead("Student", "ann", "/api/students/ann@x.io", "OpenCredits", "3"),
            new DepthRead("Section", "S1", "/api/sections/S1", "Cap", "10"),
        ]);
    }

    /// <summary>P-11b: two required links to targets of one type are two DTO members and two locals. A swapped pair would
    /// be a different answer to a policy that reads through each link, on the simulator and over HTTP alike.</summary>
    private async Task PostRoute_TwoLinksToOneEntityType_AreNotSwapped(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.TwoLinks11b, [
            Row("Airport", "SFO", "/api/airports", """{"Code":"SFO","Capacity":200}"""),
            Row("Airport", "JFK", "/api/airports", """{"Code":"JFK","Capacity":50}"""),
            Row("Route", "R1", "/api/routes", """{"Code":"R1","OriginId":"@Airport:SFO","DestinationId":"@Airport:JFK"}""", """{"Code":"R1","origin":"@Airport:SFO","destination":"@Airport:JFK"}"""),
            Row("Route", "R2", "/api/routes", """{"Code":"R2","OriginId":"@Airport:JFK","DestinationId":"@Airport:SFO"}""", """{"Code":"R2","origin":"@Airport:JFK","destination":"@Airport:SFO"}"""),
            Act("Route", "R1", "FromBig", "/api/routes/R1/frombig"),
            Act("Route", "R1", "ToBig", "/api/routes/R1/tobig"),
            Act("Route", "R2", "FromBig", "/api/routes/R2/frombig"),
            Act("Route", "R2", "ToBig", "/api/routes/R2/tobig"),
        ], [
            new DepthRead("Route", "R1", "/api/routes/R1", "Hits", "1"),
            new DepthRead("Route", "R2", "/api/routes/R2", "Hits", "1"),
        ]);
    }

    /// <summary>P-11b: the create route loads what the lowered create reads through the link (the section's initial entry reads
    /// <c>course region Name</c>), from the same read tree an action route loads: the label is the region's name, the same
    /// on the simulator and over HTTP, and persisted. A course with no region leaves it unset on both.</summary>
    private async Task PostSection_WhoseEntryReadsThroughTheCourse_LoadsTheRegionFirst(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.CreateLinkReads11b, [
            Row("Course", "C1", "/api/courses", """{"Code":"C1"}"""),
            Act("Course", "C1", "MakeRegion", "/api/courses/C1/makeregion", makes: "Region:r1"),
            Row("Section", "S1", "/api/sections", """{"Code":"S1","CourseId":"@Course:C1"}""", """{"Code":"S1","course":"@Course:C1"}"""),
        ], [
            new DepthRead("Section", "S1", "/api/sections/S1", "Label", "North"),
        ]);
    }

    /// <summary>P-11b: a key that names no course is the same 404 an action's entity argument gets, naming the course, and
    /// creates nothing; the same body with the course made is a 201 with the section's own <c>Location</c>.</summary>
    private async Task PostSection_UnknownCourseKey_Returns404NamingTheCourse(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var boot = await TestBootAsync(PackOracleDomains.CreateLink11b, share: true);
        var oracle = boot.Oracle;

        using var unknown = await oracle.Client.PostAsync(
            "/api/sections", new StringContent("""{"Code":"S9","Cap":5,"CourseId":"NOPE"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)unknown.StatusCode).IsEqualTo(404);
        await Assert.That(unknown.Content.Headers.ContentType?.MediaType).IsEqualTo("application/problem+json");
        using var problem = JsonDocument.Parse(await unknown.Content.ReadAsStringAsync());
        await Assert.That(problem.RootElement.GetProperty("title").GetString()).IsEqualTo("Not Found");
        await Assert.That(problem.RootElement.GetProperty("detail").GetString()).IsEqualTo("Course not found.");
        using var absent = await oracle.Client.GetAsync("/api/sections/S9");
        await Assert.That((int)absent.StatusCode).IsEqualTo(404);

        using var course = await oracle.Client.PostAsync(
            "/api/courses", new StringContent("""{"Code":"NOPE","Credits":3}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)course.StatusCode).IsEqualTo(201);
        using var created = await oracle.Client.PostAsync(
            "/api/sections", new StringContent("""{"Code":"S9","Cap":5,"CourseId":"NOPE"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201).Because(await created.Content.ReadAsStringAsync());
        await Assert.That(created.Headers.Location?.ToString()).IsEqualTo("/api/sections/S9");
        using var got = await oracle.Client.GetAsync("/api/sections/S9");
        await Assert.That((int)got.StatusCode).IsEqualTo(200);
    }

    /// <summary>P-11b: a link left out of the body, or sent as JSON <c>null</c>, reaches the generated Create handler as a
    /// null key and answers what the simulator answers for the same create: Required at <c>Section.course</c>, the same
    /// message. The host adds no separate check of its own.</summary>
    private async Task PostSection_OmittedOrNullCourse_AnswersWhatTheSimulatorAnswers(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var harness = PolySurfaceHarness.New();
        var workspace = harness.Open();
        var defined = harness.Define(workspace, PackOracleDomains.WithoutHostLibraries(PackOracleDomains.CreateLink11b));
        await Assert.That(defined.Success).IsTrue().Because(defined.Summary);
        await using var boot = await TestBootAsync(PackOracleDomains.CreateLink11b, share: true);
        var oracle = boot.Oracle;

        foreach (var (name, http, sim) in new[] {
            ("omitted", """{"Code":"S9","Cap":5}""", """{"Code":"S9","Cap":5}"""),
            ("null", """{"Code":"S9","Cap":5,"CourseId":null}""", """{"Code":"S9","Cap":5,"course":null}"""),
        }) {
            var expected = harness.Create(workspace, "Section", sim);
            await Assert.That(expected.Ok).IsFalse().Because($"{name}: the simulator's answer");
            var kind = expected.Data?["failure"]?["kind"]?.GetValue<string>();
            var elementPath = expected.Data?["failure"]?["elementPath"]?.GetValue<string>();
            var message = expected.Data?["failure"]?["message"]?.GetValue<string>();
            await Assert.That(kind).IsEqualTo("Required").Because(name);
            await Assert.That(elementPath).IsEqualTo("Section.course").Because(name);

            using var response = await oracle.Client.PostAsync("/api/sections", new StringContent(http, Encoding.UTF8, "application/json"));
            await Assert.That((int)response.StatusCode).IsEqualTo(400).Because(name);
            await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/problem+json").Because(name);
            using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            await Assert.That(problem.RootElement.GetProperty("title").GetString()).IsEqualTo(kind).Because(name);
            await Assert.That(problem.RootElement.GetProperty("elementPath").GetString()).IsEqualTo(elementPath).Because(name);
            await Assert.That(problem.RootElement.GetProperty("detail").GetString()).IsEqualTo(message).Because(name);
        }
    }

    /// <summary>L-15a (#683), P-11b: a root whose required link has a target with no natural key has no POST route (the path
    /// answers 405, as for any method the route does not map), not a route whose every request answers 400 Required: there is
    /// no value a body could carry for the link.</summary>
    private async Task PostOrder_RootWithARequiredLink_HasNoPostRoute(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.RequiredLink683);

        using var list = await oracle.Client.GetAsync("/api/orders");
        await Assert.That((int)list.StatusCode).IsEqualTo(200);
        using var customer = await oracle.Client.PostAsync(
            "/api/customers", new StringContent("""{"Name":"Ada"}""", Encoding.UTF8, "application/json"));
        // A shadow-key create answers 201 with its id's route (#589); this test's subject is the order's 405.
        await Assert.That((int)customer.StatusCode).IsEqualTo(201);
        using var order = await oracle.Client.PostAsync(
            "/api/orders", new StringContent("""{"Number":"A1"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)order.StatusCode).IsEqualTo(405).Because(await order.Content.ReadAsStringAsync());
    }

    /// <summary>E-10a (#923): the generated <c>.http</c> sample for an entity with a required DateTime, Time and Duration
    /// is a body the host binds: sent as it stands, it creates the row.</summary>
    private async Task PostThing_TemporalHttpSampleBody_Returns201(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var compiled = new Poly.Compilation.PolyCompiler(
                global::Poly.Extensions.Product.ProductCatalog.Catalog,
                new Poly.DomainModeling.Compile.SessionOptions(
                    global::Poly.Extensions.Product.ProductCatalog.Catalog, global::Poly.Extensions.Product.ProductCatalog.AuthoringSeed))
            .Compile(PackOracleDomains.Temporal923.Poly, "Temporal923.poly", CancellationToken.None);
        await Assert.That(compiled.Succeeded).IsTrue();
        var http = compiled.Files.Single(f => f.FileName == "demo.http").Source;
        var match = System.Text.RegularExpressions.Regex.Match(
            http, @"POST [^\r\n]*/api/things\r?\nContent-Type: application/json\r?\n\r?\n(\{.*?\r?\n\})", System.Text.RegularExpressions.RegexOptions.Singleline);
        await Assert.That(match.Success).IsTrue().Because(http);

        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.Temporal923);
        using var created = await oracle.Client.PostAsync(
            "/api/things", new StringContent(match.Groups[1].Value, Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201).Because(match.Groups[1].Value + " -> " + await created.Content.ReadAsStringAsync());
    }

    /// <summary>#937: a DateTime stored with its UTC marker reads back with it. The POST echo and a later GET of the
    /// same row carry the same instant in the same text, for the required and the optional column.</summary>
    private async Task StoredDateTime_GetCarriesTheUtcMarkerThePostEchoed(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var boot = await TestBootAsync(PackOracleDomains.UtcRoundtrip937, share: true);
        var oracle = boot.Oracle;

        const string dt = "2026-01-01T10:00:00Z";
        const string maybe = "2026-02-02T05:30:00Z";
        using var created = await oracle.Client.PostAsync(
            "/api/things", new StringContent(
                $$"""{"Name":"t1","Dt":"{{dt}}"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201).Because(await created.Content.ReadAsStringAsync());
        using var createdBody = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        await Assert.That(createdBody.RootElement.GetProperty("dt").GetString()).IsEqualTo(dt).Because("the POST echo");

        using var set = await oracle.Client.PostAsync(
            "/api/things/t1/set", new StringContent(
                $$"""{"At":"{{maybe}}"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)set.StatusCode).IsEqualTo(204).Because(await set.Content.ReadAsStringAsync());

        using var read = await oracle.Client.GetAsync("/api/things/t1");
        await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        var bodyText = body.RootElement.GetRawText();
        await Assert.That(body.RootElement.GetProperty("dt").GetString()).IsEqualTo(dt)
            .Because("the stored instant keeps its Z: " + bodyText);
        await Assert.That(body.RootElement.GetProperty("maybe").GetString()).IsEqualTo(maybe)
            .Because("the optional column is DateTime? and keeps its Z too: " + bodyText);

        // An optional DateTime the client never wrote is still null: the null arm of the DateTime? converter is not a value.
        using var unset = await oracle.Client.PostAsync(
            "/api/things", new StringContent(
                """{"Name":"t2","Dt":"2026-01-01T10:00:00Z"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)unset.StatusCode).IsEqualTo(201).Because(await unset.Content.ReadAsStringAsync());
        using var unsetRead = await oracle.Client.GetAsync("/api/things/t2");
        await Assert.That(unsetRead.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var unsetBody = JsonDocument.Parse(await unsetRead.Content.ReadAsStringAsync());
        await Assert.That(unsetBody.RootElement.GetProperty("maybe").ValueKind).IsEqualTo(JsonValueKind.Null)
            .Because(unsetBody.RootElement.GetRawText());
    }

    /// <summary>#937: a client may send an offset. What is stored is the instant, so the GET answers that instant in
    /// UTC with its marker — the same moment, in the one clock the DSL's <c>Now</c> names.</summary>
    private async Task StoredDateTime_WithAnOffset_ReadsBackAsTheSameInstantInUtc(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var boot = await TestBootAsync(PackOracleDomains.UtcRoundtrip937, share: true);
        var oracle = boot.Oracle;

        using var created = await oracle.Client.PostAsync(
            "/api/things", new StringContent(
                """{"Name":"t3","Dt":"2026-01-01T10:00:00+02:00"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201).Because(await created.Content.ReadAsStringAsync());

        using var read = await oracle.Client.GetAsync("/api/things/t3");
        await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        await Assert.That(body.RootElement.GetProperty("dt").GetString()).IsEqualTo("2026-01-01T08:00:00Z")
            .Because("10:00+02:00 is the same instant as 08:00Z: " + body.RootElement.GetRawText());
    }

    /// <summary>#654: a DateTime plus a Duration value in an action body compiles on the generated HTTP host and the
    /// stored end time is the sum (the duration library's <c>DateTime.Add(TimeSpan)</c>, not <c>AddDays</c>).</summary>
    private async Task DateTimePlusDurationValue_ActionRunsOnTheHttpHost(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.Slots654);

        using var created = await oracle.Client.PostAsync(
            "/api/slots",
            new StringContent("""{"Name":"a","Start":"2031-01-01T10:00:00","Len":"01:30:00"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201).Because(await created.Content.ReadAsStringAsync());

        using var extended = await oracle.Client.PostAsync(
            "/api/slots/a/extend", new StringContent("{}", Encoding.UTF8, "application/json"));
        await Assert.That((int)extended.StatusCode).IsEqualTo(204).Because(await extended.Content.ReadAsStringAsync());

        using var read = await oracle.Client.GetAsync("/api/slots/a");
        await Assert.That((int)read.StatusCode).IsEqualTo(200);
        using var json = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        var stop = json.RootElement.GetProperty("stop").GetString();
        // The GET carries its UTC marker (#937), so the text is read as the UTC instant, not converted to local time.
        await Assert.That(DateTime.Parse(stop!, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind))
            .IsEqualTo(new DateTime(2031, 1, 1, 11, 30, 0, DateTimeKind.Utc));
    }

    /// <summary>#940: an action's entity argument is the target's route-key CLR type, so a Number (<c>long</c>) key is a
    /// JSON number the lookup compares with the column. The action resolves the row it names — the assign reads the
    /// target through the argument — and an unknown, absent or null key is the host's 404, never a 500.</summary>
    private async Task ActionEntityArgument_WithANumericNaturalKey_ResolvesTheTargetItNames(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.ActionKeyArgument940);

        using var course = await oracle.Client.PostAsync(
            "/api/courses", new StringContent("""{"Seq":42,"Name":"Math"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)course.StatusCode).IsEqualTo(201).Because(await course.Content.ReadAsStringAsync());
        using var student = await oracle.Client.PostAsync(
            "/api/students", new StringContent("""{"Email":"a@b"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)student.StatusCode).IsEqualTo(201).Because(await student.Content.ReadAsStringAsync());

        using var joined = await oracle.Client.PostAsync(
            "/api/students/a@b/join", new StringContent("""{"CourseId":42}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)joined.StatusCode).IsEqualTo(204).Because(await joined.Content.ReadAsStringAsync());

        using var read = await oracle.Client.GetAsync("/api/students/a@b");
        await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        await Assert.That(body.RootElement.GetProperty("joined").GetString()).IsEqualTo("Math")
            .Because("the action read the course the argument named: " + body.RootElement.GetRawText());

        foreach (var (label, bodyJson) in new[] {
            ("unknown key", """{"CourseId":43}"""),
            ("absent key", "{}"),
            ("null key", """{"CourseId":null}"""),
        }) {
            using var missing = await oracle.Client.PostAsync(
                "/api/students/a@b/join", new StringContent(bodyJson, Encoding.UTF8, "application/json"));
            await Assert.That((int)missing.StatusCode).IsEqualTo(404).Because(label + ": " + await missing.Content.ReadAsStringAsync());
        }

        // A JSON value that is not a number is the binder's 400: the member is a number, not a string (#940's cause).
        using var wrongKind = await oracle.Client.PostAsync(
            "/api/students/a@b/join", new StringContent("""{"CourseId":"abc"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)wrongKind.StatusCode).IsEqualTo(400).Because(await wrongKind.Content.ReadAsStringAsync());

        // A Date (<c>DateOnly</c>) key takes the reader's own JSON form, and the host compiles with the member a
        // DateOnly?: the route key the create answered and the action argument are one spelling.
        using var day = await oracle.Client.PostAsync(
            "/api/days", new StringContent("""{"On":"2026-01-05","Label":"Mon"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)day.StatusCode).IsEqualTo(201).Because(await day.Content.ReadAsStringAsync());
        using var attended = await oracle.Client.PostAsync(
            "/api/students/a@b/attend", new StringContent("""{"DayId":"2026-01-05"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)attended.StatusCode).IsEqualTo(204).Because(await attended.Content.ReadAsStringAsync());
        using var absentDay = await oracle.Client.PostAsync(
            "/api/students/a@b/attend", new StringContent("{}", Encoding.UTF8, "application/json"));
        await Assert.That((int)absentDay.StatusCode).IsEqualTo(404).Because(await absentDay.Content.ReadAsStringAsync());
    }

    /// <summary>#940: an entity argument whose target has a shadow (int) key used to reach <c>FindAsync</c> with a string
    /// and answer 500 for every id. The member is now the key's <c>int?</c>, so an unknown, absent or null key is the
    /// action's 404. The 200 is not reachable over HTTP: no client can learn a shadow id (P-12, #589).</summary>
    private async Task ActionEntityArgument_WithAShadowKey_Answers404NotA500(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.ActionShadowKeyArgument940);

        using var member = await oracle.Client.PostAsync(
            "/api/members", new StringContent("""{"Label":"m"}""", Encoding.UTF8, "application/json"));
        // A shadow-key create answers 201 with its id's Location (#589).
        await Assert.That((int)member.StatusCode).IsEqualTo(201).Because(await member.Content.ReadAsStringAsync());
        using var student = await oracle.Client.PostAsync(
            "/api/students", new StringContent("""{"Email":"a@b"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)student.StatusCode).IsEqualTo(201).Because(await student.Content.ReadAsStringAsync());

        // A string id is what a client sends to a member typed `string`, and it reached FindAsync as one (500).
        foreach (var (label, bodyJson) in new[] {
            ("string id", """{"MemberId":"999999"}"""),
            ("number id", """{"MemberId":999999}"""),
            ("absent id", "{}"),
            ("null id", """{"MemberId":null}"""),
        }) {
            using var response = await oracle.Client.PostAsync(
                "/api/students/a@b/pass", new StringContent(bodyJson, Encoding.UTF8, "application/json"));
            await Assert.That((int)response.StatusCode).IsEqualTo(404).Because(label + ": " + await response.Content.ReadAsStringAsync());
        }
    }

    /// <summary>E-10a (#924): an enum and an entity named like C# keywords boot, answer a POST with 201 and list the row.</summary>
    private async Task KeywordNamedEntityAndEnum_PostCreatesAndGetReturnsTheRow(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.KeywordNames924);

        using var thing = await oracle.Client.PostAsync(
            "/api/things", new StringContent("""{"Name":"a","Kind":"A"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)thing.StatusCode).IsEqualTo(201).Because(await thing.Content.ReadAsStringAsync());
        using var klass = await oracle.Client.PostAsync(
            "/api/classes", new StringContent("""{"Name":"b"}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)klass.StatusCode).IsEqualTo(201).Because(await klass.Content.ReadAsStringAsync());

        using var list = await oracle.Client.GetAsync("/api/classes");
        await Assert.That(await list.Content.ReadAsStringAsync()).Contains("\"b\"");
        using var things = await oracle.Client.GetAsync("/api/things");
        await Assert.That(await things.Content.ReadAsStringAsync()).Contains("\"a\"");
    }

    /// <summary>L-08b half 2: for a required Number, Text, Boolean, Date, DateTime, Time, Duration and enum, an absent member and a JSON
    /// <c>null</c> answer exactly what the simulator answers for the same create (Required, the same path and
    /// message); an empty string for the Text is a value on both.</summary>
    private async Task PostGizmo_OmittedOrNullRequiredValue_AnswersWhatTheSimulatorAnswers(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.RequiredOmitted683);
        var scenario = ParityScenario.FromDsl(PackOracleDomains.RequiredOmittedSimulatorDsl, "PostGizmoSimulatorSide");

        var json = new Dictionary<string, JsonNode?> {
            ["Label"] = "a",
            ["Qty"] = 5,
            ["Active"] = true,
            ["Born"] = "2026-01-01",
            ["Tier"] = "Low",
            ["Price"] = 1.5,
            ["Stamp"] = "2026-01-01T10:00:00Z",
            ["Clock"] = "10:30:00",
            ["Span"] = "01:30:00",
        };
        var sim = new Dictionary<string, object?> {
            ["Label"] = "a",
            ["Qty"] = 5L,
            ["Active"] = true,
            ["Born"] = new DateOnly(2026, 1, 1),
            ["Tier"] = "Low",
            ["Price"] = 1.5m,
            ["Stamp"] = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc),
            ["Clock"] = new TimeOnly(10, 30),
            ["Span"] = new TimeSpan(1, 30, 0),
        };

        async Task CompareAsync(string name, Func<Dictionary<string, JsonNode?>, Dictionary<string, JsonNode?>> shapeJson,
            Func<Dictionary<string, object?>, Dictionary<string, object?>> shapeSim, bool succeeds) {
            var body = new JsonObject(shapeJson(new(json)).Select(kv => KeyValuePair.Create(kv.Key, kv.Value?.DeepClone())));
            using var response = await oracle.Client.PostAsync(
                "/api/gizmos", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
            var (simulated, _) = scenario.Run(side => side.Create("Gizmo", [.. shapeSim(new(sim)).Select(kv => (kv.Key, kv.Value))]));
            var expected = simulated[0];

            await Assert.That(expected.Success).IsEqualTo(succeeds).Because($"{name}: the simulator's answer");
            if (succeeds) {
                await Assert.That(response.IsSuccessStatusCode).IsTrue().Because($"{name}: {response.StatusCode}");
                return;
            }
            await Assert.That((int)response.StatusCode).IsEqualTo(400).Because(name);
            await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/problem+json").Because(name);
            using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            await Assert.That(problem.RootElement.GetProperty("title").GetString()).IsEqualTo(expected.FailureKind).Because(name);
            await Assert.That(problem.RootElement.GetProperty("elementPath").GetString()).IsEqualTo(expected.FailurePath).Because(name);
            await Assert.That(problem.RootElement.GetProperty("detail").GetString()).IsEqualTo(expected.Message).Because(name);
        }

        foreach (var member in json.Keys) {
            await CompareAsync($"{member} absent",
                j => { j.Remove(member); return j; }, s => { s.Remove(member); return s; }, succeeds: false);
            await CompareAsync($"{member} null",
                j => { j[member] = null; return j; }, s => { s[member] = null; return s; }, succeeds: false);
        }

        await CompareAsync("Label empty",
            j => { j["Label"] = ""; return j; }, s => { s["Label"] = ""; return s; }, succeeds: true);
    }

    // ── P-13b (ii) (#912): the host loads what an action reads, at any depth ──

    /// <summary>One step of a row, run on the simulator and over HTTP. <c>@Entity:key</c> in either argument string is the
    /// instance id (simulator) or the key (HTTP) of an entity an earlier step made.</summary>
    private sealed record DepthStep(string Entity, string Key, string? Action, string Path, string HttpBody, string? SimArgs, string? Makes = null, string? MakesKey = null);

    private static DepthStep Make(string entity, string key, string path, string properties = "") =>
        new(entity, key, null, path, $$"""{"Code":"{{key}}"{{properties}}}""", $$"""{"Code":"{{key}}"{{properties}}}""");

    /// <summary>An action on a stored instance. <paramref name="makes"/> is the <c>Entity:key</c> of the instance it returns.</summary>
    private static DepthStep Act(string entity, string key, string action, string path, string? makes = null, string http = "{}", string sim = "{}") =>
        new(entity, key, action, path, http, sim, makes?.Split(':')[0], makes?.Split(':')[1]);

    private sealed record DepthRead(string Entity, string Key, string Path, string Property, string? Expected);

    /// <summary>Runs <paramref name="steps"/> on the simulator, then over HTTP, and compares each step's outcome (success, and the
    /// failed guard) and every read back by value. The simulator is the authority; <c>Expected</c> pins it, so a row cannot pass
    /// by both sides being wrong in the same way.</summary>
    private static async Task RunDepthRowAsync(PackOracleDomain fixture, IReadOnlyList<DepthStep> steps, IReadOnlyList<DepthRead> reads) {
        var harness = PolySurfaceHarness.New();
        var workspace = harness.Open("depth");
        var defined = harness.Define(workspace, fixture.Poly);
        await Assert.That(defined.Success).IsTrue().Because(defined.Summary + string.Join("; ", defined.Findings.Select(f => f.ToString())));
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        string Sim(string text) => System.Text.RegularExpressions.Regex.Replace(text, "@(\\w+:\\w+)", m => ids[m.Groups[1].Value]);
        string Http(string text) => System.Text.RegularExpressions.Regex.Replace(text, "@\\w+:(\\w+)", "$1");

        var simulated = new List<InvokeOutcome?>();
        foreach (var step in steps) {
            if (step.Action is null) {
                var made = harness.Create(workspace, step.Entity, Sim(step.SimArgs!));
                await Assert.That(made.Ok).IsTrue().Because($"simulator create {step.Entity}:{step.Key}: {made.Summary}");
                ids[$"{step.Entity}:{step.Key}"] = made.InstanceId;
                simulated.Add(null);
                continue;
            }
            var outcome = harness.Invoke(workspace, ids[$"{step.Entity}:{step.Key}"], step.Action, Sim(step.SimArgs!)).Result;
            simulated.Add(outcome);
            if (step.Makes is not null && outcome.Succeeded)
                ids[$"{step.Makes}:{step.MakesKey}"] = outcome.ReturnInstanceId!;
        }

        var simulatedReads = new List<string?>();
        foreach (var read in reads) {
            if (!ids.ContainsKey($"{read.Entity}:{read.Key}")) {
                var listed = harness.List(workspace, read.Entity).Data;
                var candidates = (listed?["instances"] as System.Text.Json.Nodes.JsonArray)?.Select(i => i?["instanceId"]?.GetValue<string>()).OfType<string>() ?? [];
                ids[$"{read.Entity}:{read.Key}"] = candidates.FirstOrDefault(id =>
                        (harness.Get(workspace, id).Data?["instance"]?["properties"] as System.Text.Json.Nodes.JsonArray)?
                            .Any(p => p?["name"]?.GetValue<string>() == "Code" && p["value"]?.GetValue<string>() == read.Key) == true)
                    ?? throw new InvalidOperationException($"No simulated {read.Entity} with Code {read.Key}: {listed?.ToJsonString()}");
            }
            var snapshot = harness.Get(workspace, ids[$"{read.Entity}:{read.Key}"]);
            var value = (snapshot.Data?["instance"]?["properties"] as System.Text.Json.Nodes.JsonArray)?
                .FirstOrDefault(p => p?["name"]?.GetValue<string>() == read.Property)?["value"]?.GetValue<string>();
            if (value == "(null)")
                value = null;
            simulatedReads.Add(value);
            await Assert.That(value?.ToLowerInvariant()).IsEqualTo(read.Expected?.ToLowerInvariant())
                .Because($"simulator {read.Entity}:{read.Key}.{read.Property}");
        }

        await using var boot = await TestBootAsync(fixture, share: fixture.Name == nameof(PackOracleDomains.CreateLink11b));
        var oracle = boot.Oracle;
        for (var i = 0; i < steps.Count; i++) {
            var step = steps[i];
            using var response = await oracle.Client.PostAsync(step.Path, new StringContent(Http(step.HttpBody), Encoding.UTF8, "application/json"));
            var body = await response.Content.ReadAsStringAsync();
            var label = $"step {i} {step.Entity}:{step.Key} {step.Action ?? "create"} -> {(int)response.StatusCode} {body}";
            if (step.Action is null) {
                await Assert.That((int)response.StatusCode).IsEqualTo(201).Because(label);
                continue;
            }
            await Assert.That(response.IsSuccessStatusCode).IsEqualTo(simulated[i]!.Succeeded).Because(label);
            if (!simulated[i]!.Succeeded && simulated[i]!.FailedGuards.Count > 0) {
                using var problem = JsonDocument.Parse(body);
                await Assert.That(problem.RootElement.TryGetProperty("guard", out var guard) ? guard.GetString() : null).IsEqualTo(simulated[i]!.FailedGuards.Single()).Because(label);
            }
        }

        for (var i = 0; i < reads.Count; i++) {
            var read = reads[i];
            using var row = JsonDocument.Parse(await oracle.Client.GetStringAsync(read.Path));
            var property = char.ToLowerInvariant(read.Property[0]) + read.Property[1..];
            var value = row.RootElement.TryGetProperty(property, out var element) && element.ValueKind != JsonValueKind.Null ? element.ToString() : null;
            await Assert.That(value?.ToLowerInvariant()).IsEqualTo(simulatedReads[i]?.ToLowerInvariant())
                .Because($"HTTP {read.Entity}:{read.Key}.{read.Property}");
        }
    }

    private static readonly DepthStep[] DepthSetup = [
        Make("Order", "o1", "/api/orders"),
        Act("Order", "o1", "MakeCustomer", "/api/orders/o1/makecustomer", makes: "Customer:c1"),
        Act("Customer", "c1", "MakeRegion", "/api/orders/o1/customer/makeregion", makes: "Region:r1"),
    ];

    private static readonly DepthStep[] DepthSetupWithZone = [.. DepthSetup,
        Act("Region", "r1", "MakeZone", "/api/customers/c1/region/makezone", makes: "Zone:z1"),
    ];

    private static IEnumerable<DepthStep> Then(DepthStep[] setup, params DepthStep[] steps) => setup.Concat(steps);

    private async Task Action_GuardAndReadThroughTwoLinks_AnswersAsTheSimulatorDoes_Issue912(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.ReadDepth912,
            [.. Then(DepthSetup, Act("Order", "o1", "TwoHop", "/api/orders/o1/twohop"))],
            [new DepthRead("Order", "o1", "/api/orders/o1", "Note", "n0")]);
    }

    private async Task Action_ReadThroughThreeLinks_AnswersAsTheSimulatorDoes_Issue912(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.ReadDepth912,
            [.. Then(DepthSetupWithZone, Act("Order", "o1", "ThreeHop", "/api/orders/o1/threehop"))],
            [new DepthRead("Order", "o1", "/api/orders/o1", "Note", "zl")]);
    }

    /// <summary>The region is linked and its zone is not: an unlinked link in the middle of a three-link path. Whatever the simulator
    /// answers (success or a failed guard), and whatever it leaves in <c>Note</c>, the host answers by value; no exception escapes.</summary>
    private async Task Action_ReadThroughAnUnlinkedLinkMidPath_AnswersAsTheSimulatorDoes_Issue912(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.ReadDepth912,
            [.. Then(DepthSetup, Act("Order", "o1", "ThreeHop", "/api/orders/o1/threehop"))],
            [new DepthRead("Order", "o1", "/api/orders/o1", "Note", null)]);
    }

    /// <summary>L-15a (#683): the customer is linked and its OPTIONAL region is not, so the three-link read stops at a non-leaf link
    /// two hops before the leaf. The host answers by value as the simulator does; no exception escapes.</summary>
    private async Task Action_ReadThroughAnUnlinkedOptionalNonLeafLink_AnswersAsTheSimulatorDoes_Issue912(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.ReadDepth912,
            [Make("Order", "o1", "/api/orders"),
                Act("Order", "o1", "MakeCustomer", "/api/orders/o1/makecustomer", makes: "Customer:c1"),
                Act("Order", "o1", "ThreeHop", "/api/orders/o1/threehop")],
            [new DepthRead("Order", "o1", "/api/orders/o1", "Note", null)]);
    }

    private static DepthStep Product(string key, string name) =>
        Make("Product", key, "/api/products", $",\"Name\":\"{name}\"");

    private static DepthStep AddLine(string line, string product) =>
        Act("Order", "o1", "AddLine", "/api/orders/o1/addline", makes: $"Line:{line}",
            http: $$"""{"C":"{{line}}","PId":"@Product:{{product}}"}""", sim: $$"""{"c":"{{line}}","p":"@Product:{{product}}"}""");

    /// <summary>Two items, the matching product on the SECOND: a loader that loads only the first item's link answers wrong (or 500).
    /// <c>all</c> is the negative direction: the first item does not match, so it is false.</summary>
    private async Task Action_QuantifierBodyReadingEachItemsLink_AnswersAsTheSimulatorDoes_Issue912(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.ReadDepth912,
            [Make("Order", "o1", "/api/orders"), Product("p1", "pn"), Product("p2", "pm"),
             AddLine("l1", "p2"), AddLine("l2", "p1"),
             Act("Order", "o1", "AnyNamed", "/api/orders/o1/anynamed"),
             Act("Order", "o1", "AllNamed", "/api/orders/o1/allnamed")],
            [new DepthRead("Order", "o1", "/api/orders/o1", "Flag", "true"),
             new DepthRead("Order", "o1", "/api/orders/o1", "Every", "false")]);
    }

    /// <summary>Two items, each linked to its own product: each item's own value, not the first item's.</summary>
    private async Task Action_FanOutIntoItemsThatReadTheirOwnLink_AnswersAsTheSimulatorDoes_Issue912(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.ReadDepth912,
            [Make("Order", "o1", "/api/orders"), Product("p1", "pn"), Product("p2", "pm"),
             AddLine("l1", "p1"), AddLine("l2", "p2"),
             Act("Order", "o1", "FanOut", "/api/orders/o1/fanout")],
            [new DepthRead("Line", "l1", "/api/orders/o1/lines/l1", "Seen", "pn"),
             new DepthRead("Line", "l2", "/api/orders/o1/lines/l2", "Seen", "pm")]);
    }

    /// <summary>A nested route (<c>/orders/{code}/lines/{lineCode}/showcustomer</c>) whose body reads through the PARENT:
    /// <c>order customer region Name</c>. The subtree below the parent's own link loads on the route parent.</summary>
    private async Task Action_NestedRouteReadingThroughItsParentsLink_AnswersAsTheSimulatorDoes_Issue912(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.ReadDepth912,
            [Make("Order", "o1", "/api/orders"), Product("p1", "pn"),
             Act("Order", "o1", "MakeCustomer", "/api/orders/o1/makecustomer", makes: "Customer:c1"),
             Act("Customer", "c1", "MakeRegion", "/api/orders/o1/customer/makeregion", makes: "Region:r1"),
             AddLine("l1", "p1"),
             Act("Line", "l1", "ShowCustomer", "/api/orders/o1/lines/l1/showcustomer")],
            [new DepthRead("Line", "l1", "/api/orders/o1/lines/l1", "Seen", "n0")]);
    }

    /// <summary>A collection UNDER a to-one (<c>invoke customer.NoteNamed</c>, which iterates the customer's notes), the matching product on the second note.</summary>
    private async Task Action_CollectionUnderAToOne_AnswersAsTheSimulatorDoes_Issue912(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.ReadDepth912,
            [Make("Order", "o1", "/api/orders"), Product("p1", "pn"), Product("p2", "pm"),
             Act("Order", "o1", "MakeCustomer", "/api/orders/o1/makecustomer", makes: "Customer:c1"),
             Act("Customer", "c1", "AddNote", "/api/orders/o1/customer/addnote", makes: "Note:n1",
                 http: """{"C":"n1","PId":"@Product:p2"}""", sim: """{"c":"n1","p":"@Product:p2"}"""),
             Act("Customer", "c1", "AddNote", "/api/orders/o1/customer/addnote", makes: "Note:n2",
                 http: """{"C":"n2","PId":"@Product:p1"}""", sim: """{"c":"n2","p":"@Product:p1"}"""),
             Act("Order", "o1", "NoteNamed", "/api/orders/o1/notenamed")],
            [new DepthRead("Customer", "c1", "/api/orders/o1/customer", "Flag", "true")]);
    }

    /// <summary>Two different navigation paths whose concatenated local names are equal (<c>Customer</c> + <c>Region</c> and
    /// <c>CustomerRegion</c>): the generated host must compile, and the action answers as the simulator does.</summary>
    private async Task Action_NavigationPathsWhoseLocalNamesCollide_CompileAndAnswerAsTheSimulatorDoes_Issue912(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.Names912,
            [Make("Order", "o1", "/api/orders"),
             Act("Order", "o1", "MakeCustomer", "/api/orders/o1/makecustomer", makes: "Customer:c1"),
             Act("Customer", "c1", "MakeRegion", "/api/orders/o1/customer/makeregion", makes: "Region:r1"),
             Act("Region", "r1", "MakeZone", "/api/customers/c1/region/makezone", makes: "Zone:z1"),
             Act("Order", "o1", "MakeOther", "/api/orders/o1/makeother", makes: "Other:x1"),
             Act("Other", "x1", "MakeZone", "/api/orders/o1/customerregion/makezone", makes: "Zone:z2"),
             Act("Order", "o1", "Both", "/api/orders/o1/both")],
            [new DepthRead("Order", "o1", "/api/orders/o1", "Note", "first"),
             new DepthRead("Order", "o1", "/api/orders/o1", "Second", "second")]);
    }

    private static DepthStep AddTag(string line, string tag, string product) =>
        Act("Line", line, "AddTag", $"/api/orders/o1/lines/{line}/addtag", makes: $"Tag:{tag}",
            http: $$"""{"C":"{{tag}}","PId":"@Product:{{product}}"}""", sim: $$"""{"c":"{{tag}}","p":"@Product:{{product}}"}""");

    /// <summary>A collection IN a collection: two lines, two tags each. Line 1 has a matching tag only second, line 2 has none.</summary>
    private async Task Action_CollectionInACollection_AnswersAsTheSimulatorDoes_Issue912(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.ReadDepth912,
            [Make("Order", "o1", "/api/orders"), Product("p1", "pn"), Product("p2", "pm"),
             AddLine("l1", "p1"), AddLine("l2", "p1"),
             AddTag("l1", "t1", "p2"), AddTag("l1", "t2", "p1"), AddTag("l2", "t3", "p2"), AddTag("l2", "t4", "p2"),
             Act("Order", "o1", "FanTags", "/api/orders/o1/fantags")],
            [new DepthRead("Line", "l1", "/api/orders/o1/lines/l1", "Flag", "true"),
             new DepthRead("Line", "l2", "/api/orders/o1/lines/l2", "Flag", "false")]);
    }

    /// <summary>The handler of a subscriber registered in the same request reads through a link: the add answered 500.</summary>
    private async Task Action_WhenHandlerRegisteredInTheSameRequest_ReadsThroughALink_AnswersAsTheSimulatorDoes_Issue912(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.Watch912,
            [Make("Watcher", "w1", "/api/watchers"),
             Act("Watcher", "w1", "MakeRegion", "/api/watchers/w1/makeregion", makes: "Region:r1"),
             Act("Region", "r1", "MakeZone", "/api/watchers/w1/region/makezone", makes: "Zone:z1"),
             Act("Watcher", "w1", "AddItem", "/api/watchers/w1/additem")],
            [new DepthRead("Region", "r1", "/api/watchers/w1/region", "Name", "zl")]);
    }

    /// <summary>Fix round 2's case: the client passes the order's own product as <c>p</c>, so the line's handler (registered on
    /// <c>p</c>, fired through <c>this.Product</c>) reads one row through two paths.</summary>
    private async Task Action_ParameterThatIsTheSameRowAsALink_AnswersAsTheSimulatorDoes_Issue912(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.SameRow912,
            [Make("Order", "o1", "/api/orders"),
             Act("Order", "o1", "MakeProduct", "/api/orders/o1/makeproduct", makes: "Product:p1"),
             Act("Product", "p1", "MakeZone", "/api/orders/o1/product/makezone", makes: "Zone:z1", http: """{"Code":"zl"}""", sim: """{"code":"zl"}"""),
             Act("Order", "o1", "Go", "/api/orders/o1/go", http: """{"PId":"@Product:p1"}""", sim: """{"p":"@Product:p1"}""")],
            [new DepthRead("Product", "p1", "/api/orders/o1/product", "Name", "zl")]);
    }

    /// <summary>Two parameters of one entity type: each is looked up and loaded under its own name.</summary>
    private async Task Action_TwoParametersOfOneEntityType_AnswerAsTheSimulatorDoes_Issue912(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.TwoParams912,
            [Make("Order", "o1", "/api/orders"),
             Make("Product", "p1", "/api/products", ",\"Name\":\"n1\""),
             Make("Product", "p2", "/api/products", ",\"Name\":\"n2\""),
             Act("Order", "o1", "Both", "/api/orders/o1/both",
                 http: """{"AId":"@Product:p1","BId":"@Product:p2"}""", sim: """{"a":"@Product:p1","b":"@Product:p2"}""")],
            [new DepthRead("Line", "l1", "/api/orders/o1/lines/l1", "Seen", "n1"),
             new DepthRead("Line", "l2", "/api/orders/o1/lines/l2", "Seen", "n2")]);
    }

    // ── #560: a `when` handler fires on every route that can transition what it watches ──

    private static DepthStep Coded(string entity, string key, string action, string path, string makes, string extraHttp = "", string extraSim = "") =>
        Act(entity, key, action, path, makes: makes,
            http: $$"""{"Code":"{{makes.Split(':')[1]}}"{{extraHttp}}}""", sim: $$"""{"code":"{{makes.Split(':')[1]}}"{{extraSim}}}""");

    private static DepthStep Hold560(string shipment, string hold, int qty) =>
        Coded("Shipment", shipment, "Hold", $"/api/shipments/{shipment}/hold", $"CustomsHold:{hold}", $",\"Qty\":{qty}", $",\"qty\":{qty}");

    private static DepthStep Audit560(string audit, string hold) =>
        Row("Audit", audit, "/api/audits", $$"""{"Code":"{{audit}}","HoldId":"@CustomsHold:{{hold}}"}""", $$"""{"Code":"{{audit}}","hold":"@CustomsHold:{{hold}}"}""");

    private static DepthStep Clear560(string hold) =>
        Act("CustomsHold", hold, "Clear", $"/api/customsholds/{hold}/clear");

    private static DepthRead Read560(string entity, string key, string property, string? expected) =>
        new(entity, key, $"/api/{Pluralizer.Pluralize(entity).ToLowerInvariant()}/{key}", property, expected);

    private static readonly DepthStep[] FleetSetup = [
        Make("Company", "co", "/api/companies"),
        Coded("Company", "co", "AddFleet", "/api/companies/co/addfleet", "Fleet:f1"),
        Coded("Fleet", "f1", "AddShipment", "/api/fleets/f1/addshipment", "Shipment:s1"),
        Coded("Fleet", "f1", "AddShipment", "/api/fleets/f1/addshipment", "Shipment:s2"),
        Coded("Shipment", "s1", "SetCarrier", "/api/shipments/s1/setcarrier", "Carrier:k1"),
        Hold560("s1", "h1", 3),
        Hold560("s1", "h2", 4),
        Hold560("s2", "h3", 5),
        Audit560("a1", "h1"),
        Audit560("a2", "h1"),
        Audit560("a3", "h1"),
        Audit560("a4", "h2"),
        Act("Audit", "a3", "Disarm", "/api/audits/a3/disarm"),
    ];

    /// <summary>The issue's own shape: <c>POST /api/customsholds/{id}/clear</c>, where nothing on the hold names its shipment. The shipment next to it stays untouched.</summary>
    private async Task When_WatchedChildIsARootWithoutABackNavigation_FiresAsTheSimulatorDoes_Issue560(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.RootChild560,
            [Make("Shipment", "s1", "/api/shipments"), Make("Shipment", "s2", "/api/shipments"),
             Act("Shipment", "s1", "Hold", "/api/shipments/s1/hold", makes: "CustomsHold:1"),
             Act("Shipment", "s2", "Hold", "/api/shipments/s2/hold", makes: "CustomsHold:2"),
             Act("CustomsHold", "2", "Clear", "/api/customsholds/2/clear")],
            [Read560("Shipment", "s2", "Note", "hold cleared"),
             Read560("Shipment", "s1", "Note", null)]);
    }

    /// <summary>The nested route already registered its parent: loading watchers must not make the handler run twice.</summary>
    private async Task When_WatchedChildIsOwnedAndNested_FiresExactlyOnce_Issue560(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.OwnedChild560,
            [Make("Owner", "o1", "/api/owners"),
             Coded("Owner", "o1", "Open", "/api/owners/o1/open", "Ticket:t1"),
             Coded("Owner", "o1", "Open", "/api/owners/o1/open", "Ticket:t2"),
             Act("Ticket", "t1", "Close", "/api/owners/o1/tickets/t1/close")],
            [Read560("Owner", "o1", "Closed", "1")]);
    }

    /// <summary>A top-level child route with a back-navigation: the handler counts and sums every stored hold and reads its carrier. Two audits watch the same hold through a to-one; the third has left the stage its <c>when</c> is scoped to, and the fourth watches another hold.</summary>
    private async Task When_WatchedChildHasANonOwnedBackNavigation_HandlerReadsItsWholeStoredState_Issue560(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.Fleet560,
            [.. FleetSetup, Clear560("h1")],
            [Read560("Shipment", "s1", "Fired", "1"),
             Read560("Shipment", "s1", "Held", "2"),
             Read560("Shipment", "s1", "Weight", "7"),
             Read560("Shipment", "s1", "By", "acme"),
             Read560("Shipment", "s2", "Fired", "0"),
             Read560("Audit", "a1", "Seen", "3"),
             Read560("Audit", "a2", "Seen", "3"),
             Read560("Audit", "a3", "Seen", "0"),
             Read560("Audit", "a4", "Seen", "0"),
             Read560("Fleet", "f1", "Released", "0")]);
    }

    /// <summary>Clearing the last hold moves the shipment, the shipment moves the fleet, and the company watches the fleet: each is loaded from the watcher before it. The second shipment then finds the fleet in its other stage.</summary>
    private async Task When_AHandlerTransitionsAWatchedEntity_TheNextWatchersFire_Issue560(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.Fleet560,
            [.. FleetSetup, Clear560("h1"), Clear560("h2"), Clear560("h3")],
            [Read560("Shipment", "s1", "Fired", "2"),
             Read560("Shipment", "s2", "Fired", "1"),
             Read560("Audit", "a4", "Seen", "4"),
             Read560("Fleet", "f1", "Released", "21"),
             Read560("Company", "co", "Busy", "1")]);
    }

    /// <summary>The route entity is neither publisher nor watcher: a to-one invoke (<c>Audit.Force</c>) and a fan-out into a fan-out (<c>Fleet.ClearAll</c>).</summary>
    private async Task When_AnActionTransitionsOtherEntitiesThroughItsNavigations_TheirWatchersFire_Issue560(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.Fleet560,
            [.. FleetSetup, Act("Audit", "a4", "Force", "/api/audits/a4/force"), Act("Fleet", "f1", "ClearAll", "/api/fleets/f1/clearall")],
            [Read560("Shipment", "s1", "Fired", "2"),
             Read560("Shipment", "s1", "Weight", "7"),
             Read560("Shipment", "s2", "Fired", "1"),
             Read560("Audit", "a1", "Seen", "3"),
             Read560("Audit", "a2", "Seen", "3"),
             Read560("Audit", "a3", "Seen", "0"),
             Read560("Audit", "a4", "Seen", "4"),
             Read560("Fleet", "f1", "Released", "21"),
             Read560("Company", "co", "Busy", "1")]);
    }

    /// <summary>The root <c>POST</c> of a section and a <c>create in</c> on a planner both fill a stored course from the new row's entry; the department watches the course.</summary>
    private async Task When_ACreateTransitionsAStoredEntity_ItsWatchersFire_Issue560(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.CreateWatch560,
            [Make("Dept", "d1", "/api/depts"),
             Coded("Dept", "d1", "AddCourse", "/api/depts/d1/addcourse", "Course:c1"),
             Coded("Dept", "d1", "AddCourse", "/api/depts/d1/addcourse", "Course:c2"),
             Coded("Dept", "d1", "AddCourse", "/api/depts/d1/addcourse", "Course:c3"),
             Make("Dept", "d2", "/api/depts"),
             Coded("Dept", "d2", "AddCourse", "/api/depts/d2/addcourse", "Course:c4"),
             Make("Planner", "p1", "/api/planners"),
             Row("Section", "x1", "/api/sections", """{"Code":"x1","CourseId":"@Course:c1"}""", """{"Code":"x1","course":"@Course:c1"}"""),
             Coded("Planner", "p1", "Plan", "/api/planners/p1/plan", "Seat:x2", ",\"TargetId\":\"@Course:c4\"", ",\"target\":\"@Course:c4\"")],
            [Read560("Dept", "d1", "Full", "1"),
             Read560("Dept", "d1", "Size", "3"),
             Read560("Dept", "d2", "Full", "1"),
             Read560("Dept", "d2", "Size", "1")]);
    }

    /// <summary>A leaf's parent, grandparent and great-grandparent are each found only from the one below, and each keeps the row its
    /// handler created. The root also waits for a branch that is still open.</summary>
    private async Task When_AnEntityWatchesItsOwnKind_TheCascadeClimbsUntilItStops_Issue560(CancellationToken cancellationToken) {
        _ = cancellationToken;
        DepthStep Add(string parent, string child) =>
            Coded("Job", parent, "AddJob", $"/api/jobs/{parent}/addjob", $"Job:{child}");
        DepthStep Count(string job) => Act("Job", job, "CountMarks", $"/api/jobs/{job}/countmarks");
        await RunDepthRowAsync(PackOracleDomains.Tree560,
            [Make("Job", "root", "/api/jobs"), Add("root", "a"), Add("root", "b"), Add("a", "a1"), Add("a1", "a2"), Add("a2", "leaf"),
             Act("Job", "leaf", "Finish", "/api/jobs/leaf/finish"),
             Count("a2"), Count("a1"), Count("a"), Count("root"),
             Act("Job", "a", "Finish", "/api/jobs/a/finish")],
            [Read560("Job", "a2", "Fired", "1"),
             Read560("Job", "a1", "Fired", "1"),
             Read560("Job", "a", "Fired", "1"),
             Read560("Job", "root", "Fired", "0")]);
    }

    /// <summary>The watcher is reached through a join table, and counts its own students; the other course does not fire.</summary>
    private async Task When_TheWatchedNavigationIsManyToMany_FiresAsTheSimulatorDoes_Issue560(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await RunDepthRowAsync(PackOracleDomains.ManyWatch560,
            [Make("Course", "c1", "/api/courses"), Make("Course", "c2", "/api/courses"),
             Coded("Course", "c1", "AddStudent", "/api/courses/c1/addstudent", "Student:s1"),
             Coded("Course", "c1", "AddStudent", "/api/courses/c1/addstudent", "Student:s2"),
             Coded("Course", "c2", "AddStudent", "/api/courses/c2/addstudent", "Student:s3"),
             Act("Student", "s1", "Leave", "/api/students/s1/leave")],
            [Read560("Course", "c1", "Gone", "1"),
             Read560("Course", "c1", "Size", "2"),
             Read560("Course", "c2", "Gone", "0")]);
    }

    private static async Task<HttpResponseMessage> PostJsonAsync(PackOracle oracle, string path, string member, JsonNode? value) {
        var body = new JsonObject { [member] = value }.ToJsonString();
        return await oracle.Client.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/json"));
    }

    /// <summary>P-12a (#687 row P-12): a created row's <c>Location</c> carries its natural key as one escaped path
    /// segment, so a key with a space, a non-ASCII letter, <c>?</c>, <c>#</c>, <c>%</c> or a newline answers 201 and its
    /// Location reads the same row back. A key containing <c>/</c> is refused at create instead (#592): ASP.NET does
    /// not turn <c>%2F</c> back into <c>/</c> in a route value, so no escaped Location could read it back.</summary>
    private async Task NaturalKey_NeedingEscape_LocationIsEscapedAndRoundTrips(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var boot = await TestBootAsync(PackOracleDomains.RouteKeys687, share: true);
        var oracle = boot.Oracle;

        foreach (var key in new[] { "a b", "a b@d", "ä", "a?b#c", "a%2Fb", "a\nb" }) {
            using var created = await PostJsonAsync(oracle, "/api/customers", "Email", key);
            await Assert.That((int)created.StatusCode).IsEqualTo(201).Because($"POST {JsonSerializer.Serialize(key)}");
            var location = created.Headers.Location?.OriginalString;
            await Assert.That(location).IsEqualTo("/api/customers/" + Uri.EscapeDataString(key)).Because(JsonSerializer.Serialize(key));
            using var read = await oracle.Client.GetAsync(new Uri(location!, UriKind.Relative));
            await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.OK).Because($"GET {location}");
            using var row = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
            await Assert.That(row.RootElement.GetProperty("email").GetString()).IsEqualTo(key);
        }
    }

    /// <summary>#592: a natural key containing <c>/</c> cannot be one route segment (ASP.NET leaves <c>%2F</c> encoded in
    /// the route value), so the create answers 400 with a message BEFORE the row is saved, never a 201 whose Location
    /// reaches nothing. Every other key still gets its escaped Location and reads back.</summary>
    private async Task NaturalKeyContainingSlash_Is400BeforeTheRowIsSaved(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var boot = await TestBootAsync(PackOracleDomains.RouteKeys687, share: true);
        var oracle = boot.Oracle;

        foreach (var key in new[] { "a/b", "a b/c@d" }) {
            using var created = await PostJsonAsync(oracle, "/api/customers", "Email", key);
            await Assert.That((int)created.StatusCode).IsEqualTo(400).Because(JsonSerializer.Serialize(key));
            await Assert.That(created.Content.Headers.ContentType?.MediaType).IsEqualTo("application/problem+json");
            using var problem = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
            await Assert.That(problem.RootElement.GetProperty("title").GetString()).IsEqualTo("Bad Request");
            await Assert.That(problem.RootElement.GetProperty("detail").GetString())
                .Contains("the natural key 'Email' contains '/', which no route can read back");
        }

        using var list = await oracle.Client.GetAsync("/api/customers");
        await Assert.That(list.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var listed = await list.Content.ReadAsStringAsync();
        await Assert.That(listed).DoesNotContain("\"a/b\"");
        await Assert.That(listed).DoesNotContain("a b/c@d");
    }

    /// <summary>P-12a regression guard: a key that needs no escaping gets the same <c>Location</c> as before, a Number
    /// key included. A shadow-key entity's POST used to answer 200 with no <c>Location</c>, which left its per-id routes
    /// unreachable (#589); it is now a 201 whose <c>Location</c> is the shadow id's route, and that route reads back.</summary>
    private async Task NaturalKey_NeedingNoEscape_LocationIsUnchanged(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var boot = await TestBootAsync(PackOracleDomains.RouteKeys687, share: true);
        var oracle = boot.Oracle;

        using var text = await PostJsonAsync(oracle, "/api/customers", "Email", "plain-key_1.x~");
        await Assert.That((int)text.StatusCode).IsEqualTo(201);
        await Assert.That(text.Headers.Location?.OriginalString).IsEqualTo("/api/customers/plain-key_1.x~");

        using var number = await PostJsonAsync(oracle, "/api/tickets", "Seq", 42);
        await Assert.That((int)number.StatusCode).IsEqualTo(201);
        await Assert.That(number.Headers.Location?.OriginalString).IsEqualTo("/api/tickets/42");
        using var readNumber = await oracle.Client.GetAsync("/api/tickets/42");
        await Assert.That(readNumber.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var shadow = await PostJsonAsync(oracle, "/api/notes", "Body", "hello");
        await Assert.That((int)shadow.StatusCode).IsEqualTo(201);
        await Assert.That(shadow.Headers.Location?.OriginalString).Matches("^/api/notes/[0-9]+$");
        using var readShadow = await oracle.Client.GetAsync(shadow.Headers.Location!.OriginalString);
        await Assert.That(readShadow.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    /// <summary>P-12a: a Date key's Location is culture-invariant ISO text that the route binds back. Before, it was the
    /// host's culture short date (<c>1/5/2026</c>), whose slashes made it a different route.</summary>
    private async Task DateKey_LocationIsInvariantAndRoundTrips(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var boot = await TestBootAsync(PackOracleDomains.RouteKeys687, share: true);
        var oracle = boot.Oracle;

        using var created = await PostJsonAsync(oracle, "/api/events", "Day", "2026-01-05");
        await Assert.That((int)created.StatusCode).IsEqualTo(201);
        await Assert.That(created.Headers.Location?.OriginalString).IsEqualTo("/api/events/2026-01-05");
        using var read = await oracle.Client.GetAsync(created.Headers.Location);
        await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var row = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        await Assert.That(row.RootElement.GetProperty("day").GetString()).IsEqualTo("2026-01-05");
    }

    /// <summary>P-12a fix round: an optional unique Date key is a <c>DateOnly?</c>, and the generated host compiles with it
    /// (it did not, CS1501, with the unguarded ISO format) and serves. #611/#634: an absent optional unique value is not a
    /// key, so a create that omits it succeeds; before the fix every such create answered 409 Unique.</summary>
    private async Task OptionalUniqueDateKey_HostCompilesAndServes(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.OptionalKeys687);

        using var list = await oracle.Client.GetAsync("/api/slots");
        await Assert.That(list.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var first = await PostJsonAsync(oracle, "/api/slots", "Name", "one");
        await Assert.That((int)first.StatusCode).IsEqualTo(201);
        using var second = await PostJsonAsync(oracle, "/api/slots", "Name", "two");
        await Assert.That((int)second.StatusCode).IsEqualTo(201)
            .Because("a second instance may omit an optional unique value");
    }

    /// <summary>P-12a: the GET body of a keyed entity carries every declared scalar and the stage, under the member
    /// names and JSON kinds the declaration implies. Names come from the parsed domain through the BCL's
    /// <see cref="JsonNamingPolicy.CamelCase"/>, not from the generator. A subset-and-required check, deliberately not a
    /// single golden body: it does not say whether <c>id</c> or a navigation is present (the missing <c>id</c> is
    /// P-12's, navigations are unstable), so it pins neither.</summary>
    private async Task GetBody_MembersFollowTheDeclaredContract(CancellationToken cancellationToken) {
        _ = cancellationToken;
        // The same entities without the host libraries (persistence stands in for sqlite), so the plain parser reads them.
        var declaration = PackOracleDomains.RouteKeys687.Poly.Replace("uses http\n", "").Replace("uses sqlite", "uses persistence");
        var domain = EvolvedDomain.FromDsl(declaration).Domain;
        var profile = domain.Types.OfType<Poly.DomainModeling.Ontology.Entity>().Single(e => e.Name == "Profile");
        var expected = profile.Properties.ToDictionary(
            p => JsonNamingPolicy.CamelCase.ConvertName(p.Name),
            p => p.Type.TypeName switch {
                "Number" or "Decimal" => JsonValueKind.Number,
                "Boolean" => JsonValueKind.True,
                _ => JsonValueKind.String,
            });
        var topology = Poly.DomainModeling.Analysis.EffectTopologyPass.Scan(domain);
        var aggregate = Poly.DomainModeling.Analysis.OwnershipAggregatePass.BuildAggregate(domain, null, topology);
        var stageName = new Poly.Extensions.Storage.StorageAnalyzer(domain).Analyze(aggregate, topology)
            .Entities.Single(e => e.Name == "Profile").StagePropertyName;
        expected[JsonNamingPolicy.CamelCase.ConvertName(stageName!)] = JsonValueKind.String;

        await using var boot = await TestBootAsync(PackOracleDomains.RouteKeys687, share: true);
        var oracle = boot.Oracle;
        var post = new JsonObject {
            ["Handle"] = "h1",
            ["Age"] = 3,
            ["Active"] = true,
            ["Born"] = "2026-01-01",
            ["Tier"] = "High",
            ["Price"] = 1.5,
        };
        using var created = await oracle.Client.PostAsync(
            "/api/profiles", new StringContent(post.ToJsonString(), Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201);

        using var read = await oracle.Client.GetAsync("/api/profiles/h1");
        await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        using var listRead = await oracle.Client.GetAsync("/api/profiles");
        await Assert.That(listRead.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var list = JsonDocument.Parse(await listRead.Content.ReadAsStringAsync());
        await Assert.That(list.RootElement.GetArrayLength()).IsGreaterThan(0);
        // A Boolean is True or False by value, one JSON kind.
        static JsonValueKind Kind(JsonElement e) => e.ValueKind == JsonValueKind.False ? JsonValueKind.True : e.ValueKind;
        foreach (var (name, kind) in expected) {
            await Assert.That(body.RootElement.TryGetProperty(name, out var member)).IsTrue().Because($"member {name}");
            await Assert.That(Kind(member)).IsEqualTo(kind).Because($"member {name}");
            foreach (var item in list.RootElement.EnumerateArray()) {
                await Assert.That(item.TryGetProperty(name, out var listed)).IsTrue().Because($"list member {name}");
                await Assert.That(Kind(listed)).IsEqualTo(kind).Because($"list member {name}");
            }
        }
    }

    /// <summary>The schema id's input must account for every table, column, key, foreign key, check and index the database
    /// really has: the app is booted, the file it created is read back (EF's own output, not a second reading of the
    /// model), and every schema fact is compared with the hashed input. A stage column (EF maps it by convention), an
    /// automatic foreign-key index, a constraint name or a foreign key derived from a navigation that no line of the
    /// input names fails here.</summary>
    [Test]
    public async Task SchemaId_Input_AccountsForEveryColumnForeignKeyAndIndexOfTheCreatedDatabase(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string body = """
            Level: public enum { Low, High }
            Tally: public entity {
              Name: Text unique length(1, 20)
              N: Number default(0) range(0, 1000000)
              Price: Decimal optional
              Born: DateTime optional
              Kind: Level optional
              Open: stage { Close: public action { transition to Done } }
              Done: stage { }
            }
            Owner: public entity {
              Code: Text unique
              tallies: many Tally
              spare: Spare optional
            }
            Spare: public entity {
              Label: Text unique
            }
            """;
        var model = Counter("SchemaCover", body);
        var input = MinimalApiGeneratorFixture.For(model.Poly).SchemaIdInput();
        var inputLines = input.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();

        static string Field(string line, string key) {
            var marker = " " + key + "=";
            var start = line.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0)
                return "";
            start += marker.Length;
            var end = line.IndexOf(' ', start);
            return end < 0 ? line[start..] : line[start..end];
        }

        // Parse the structured input: each family of lines is keyed the same way the database reports it.
        var inputTables = inputLines.Where(static line => line.StartsWith("table ", StringComparison.Ordinal))
            .Select(static line => line["table ".Length..]).ToHashSet(StringComparer.Ordinal);
        var inputColumnFacts = inputLines.Where(static line => line.StartsWith("column ", StringComparison.Ordinal))
            .Select(static line => new { Parts = line.Split(' '), Line = line })
            .ToDictionary(static item => (item.Parts[1], item.Parts[2]),
                static item => (Required: Field(item.Line, "required") == "true", Sql: Field(item.Line, "sql")));
        var inputPrimaryKeys = inputLines.Where(static line => line.StartsWith("primary-key ", StringComparison.Ordinal))
            .ToDictionary(static line => line.Split(' ')[1],
                static line => line[(line.IndexOf("cols=", StringComparison.Ordinal) + "cols=".Length)..], StringComparer.Ordinal);
        var inputIndexes = inputLines.Where(static line => line.StartsWith("index ", StringComparison.Ordinal))
            .Select(static line => new {
                Line = line,
                Parts = line.Split(' '),
                Table = line.Split(' ')[1],
                Name = line.Split(' ')[2],
                Unique = line.Contains(" unique=true ", StringComparison.Ordinal),
                Columns = line[(line.IndexOf("cols=", StringComparison.Ordinal) + "cols=".Length)..],
            })
            .ToDictionary(static index => (index.Table, index.Name));
        var inputForeignKeys = inputLines.Where(static line => line.StartsWith("foreign-key ", StringComparison.Ordinal))
            .Select(static line => new {
                Line = line,
                Parts = line.Split(' '),
                Table = line.Split(' ')[1],
                Name = line.Split(' ')[2],
                Columns = line[(line.IndexOf("cols=", StringComparison.Ordinal) + "cols=".Length)..line.IndexOf(" principal=", StringComparison.Ordinal)],
                PrincipalTable = line[(line.IndexOf("principal=", StringComparison.Ordinal) + "principal=".Length)..line.IndexOf('(', StringComparison.Ordinal)],
                PrincipalColumns = line[(line.IndexOf('(', line.IndexOf("principal=", StringComparison.Ordinal)) + 1)..line.IndexOf(')', StringComparison.Ordinal)],
                Required = line.Contains(" required=true ", StringComparison.Ordinal),
                Delete = Field(line, "delete"),
            })
            .ToDictionary(static fk => (fk.Table, fk.Columns));
        var inputChecks = inputLines.Where(static line => line.StartsWith("check ", StringComparison.Ordinal))
            .Select(static line => new {
                Table = line.Split(' ')[1],
                Name = line.Split(' ')[2],
                Sql = line[(line.IndexOf("sql=", StringComparison.Ordinal) + "sql=".Length)..],
            })
            .ToList();
        var inputUniqueKeys = inputLines.Where(static line => line.StartsWith("unique-key ", StringComparison.Ordinal))
            .Select(static line => (Table: line.Split(' ')[1], Name: line.Split(' ')[2]))
            .ToHashSet();

        await WithRunDirectory(async directory => {
            await using (await PackOracle.BootAsync(model, options: new PackOracleBootOptions { RunDirectory = directory })) { }
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(directory, "counter.db")};Pooling=False");
            connection.Open();
            List<string> Query(string sql, Func<Microsoft.Data.Sqlite.SqliteDataReader, string> read) {
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                using var reader = command.ExecuteReader();
                var rows = new List<string>();
                while (reader.Read())
                    rows.Add(read(reader));
                return rows;
            }
            string Scalar(string sql) {
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
            }
            var tableSql = Query("SELECT name || '\n' || sql FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'", r => r.GetString(0))
                .ToDictionary(static row => row.Split('\n', 2)[0], static row => row.Split('\n', 2)[1], StringComparer.Ordinal);
            var tables = tableSql.Keys.ToHashSet(StringComparer.Ordinal);
            await Assert.That(inputTables).IsEquivalentTo(tables);

            var actualColumns = new Dictionary<(string Table, string Column), (bool Required, string Sql)>();
            var actualIndexes = new Dictionary<(string Table, string Name), (bool Unique, string Columns)>();
            var actualForeignKeys = new Dictionary<(string Table, string Columns), (string Name, string PrincipalTable, string PrincipalColumns, bool Required, string Delete)>();
            foreach (var (table, sql) in tableSql) {
                var columns = Query($"SELECT name, type, \"notnull\" FROM pragma_table_info('{table}')", r =>
                    $"{r.GetString(0)}|{r.GetString(1)}|{r.GetInt64(2)}");
                foreach (var row in columns) {
                    var parts = row.Split('|');
                    actualColumns[(table, parts[0])] = (parts[2] == "1", parts[1]);
                }
                var actualPkColumns = Query($"SELECT name FROM pragma_table_info('{table}') WHERE pk > 0 ORDER BY pk", r => r.GetString(0));
                await Assert.That(inputPrimaryKeys.GetValueOrDefault(table)).IsEqualTo(string.Join(",", actualPkColumns));

                foreach (var name in Query($"SELECT name FROM pragma_index_list('{table}') WHERE origin = 'c'", r => r.GetString(0))) {
                    var unique = Scalar($"SELECT \"unique\" FROM pragma_index_list('{table}') WHERE name = '{name}'") == "1";
                    var indexColumns = Query($"SELECT name FROM pragma_index_info('{name}') ORDER BY seqno", r => r.GetString(0));
                    actualIndexes[(table, name)] = (unique, string.Join(",", indexColumns));
                }

                var foreignKeyRows = Query($"SELECT id, \"from\", \"table\", \"to\", on_delete FROM pragma_foreign_key_list('{table}') ORDER BY id, seq", r =>
                    $"{r.GetInt64(0)}|{r.GetString(1)}|{r.GetString(2)}|{r.GetString(3)}|{r.GetString(4)}");
                foreach (var group in foreignKeyRows.GroupBy(static row => row.Split('|')[0])) {
                    var rows = group.Select(static row => row.Split('|')).ToList();
                    var fromColumns = string.Join(",", rows.Select(static row => row[1]));
                    var principalTable = rows[0][2];
                    var toColumns = string.Join(",", rows.Select(static row => row[3]));
                    var onDelete = rows[0][4];
                    var delete = onDelete switch {
                        "RESTRICT" => "Restrict",
                        "CASCADE" => "Cascade",
                        _ => "ClientSetNull",
                    };
                    var fkColumnsQuoted = string.Join(", ", rows.Select(static row => "\"" + row[1] + "\""));
                    var match = Regex.Match(sql,
                        "CONSTRAINT \"([^\"]+)\" FOREIGN KEY \\(" + Regex.Escape(fkColumnsQuoted) + "\\) REFERENCES \""
                        + Regex.Escape(principalTable) + "\"");
                    await Assert.That(match.Success).IsTrue().Because($"{table} foreign key {fromColumns}");
                    var required = fromColumns.Split(',').All(column => actualColumns[(table, column)].Required);
                    actualForeignKeys[(table, fromColumns)] = (match.Groups[1].Value, principalTable, toColumns, required, delete);
                }
            }
            await Assert.That(inputColumnFacts).IsEquivalentTo(actualColumns);
            await Assert.That(inputIndexes.Count).IsEqualTo(actualIndexes.Count);
            foreach (var ((table, name), (unique, columns)) in actualIndexes) {
                await Assert.That(inputIndexes.TryGetValue((table, name), out var index)).IsTrue().Because($"{table}.{name}");
                await Assert.That(index!.Unique).IsEqualTo(unique).Because($"{table}.{name}");
                await Assert.That(index.Columns).IsEqualTo(columns).Because($"{table}.{name}");
            }
            await Assert.That(inputForeignKeys.Count).IsEqualTo(actualForeignKeys.Count);
            foreach (var ((table, columns), (name, principalTable, principalColumns, required, delete)) in actualForeignKeys) {
                await Assert.That(inputForeignKeys.TryGetValue((table, columns), out var foreignKey)).IsTrue().Because($"{table}.{columns}");
                await Assert.That(foreignKey!.Name).IsEqualTo(name).Because($"{table}.{columns}");
                await Assert.That(foreignKey.PrincipalTable).IsEqualTo(principalTable).Because($"{table}.{columns}");
                await Assert.That(foreignKey.PrincipalColumns).IsEqualTo(principalColumns).Because($"{table}.{columns}");
                await Assert.That(foreignKey.Required).IsEqualTo(required).Because($"{table}.{columns}");
                await Assert.That(foreignKey.Delete).IsEqualTo(delete).Because($"{table}.{columns}");
            }
            foreach (var check in inputChecks)
                await Assert.That(tableSql[check.Table]).Contains($"CONSTRAINT \"{check.Name}\" CHECK ({check.Sql})").Because($"{check.Table}.{check.Name}");
            foreach (var uniqueKey in inputUniqueKeys)
                await Assert.That(tableSql[uniqueKey.Table]).Contains($"CONSTRAINT \"{uniqueKey.Name}\" UNIQUE (").Because($"{uniqueKey.Table}.{uniqueKey.Name}");
            var actualCheckNames = tableSql.SelectMany(pair =>
                    Regex.Matches(pair.Value, "CONSTRAINT \"([^\"]+)\" CHECK").Select(match => (pair.Key, Name: match.Groups[1].Value)))
                .ToHashSet();
            await Assert.That(inputChecks.Select(static check => (check.Table, check.Name)).ToHashSet()).IsEquivalentTo(actualCheckNames);
        });
    }
    // ───────────────────────────── shared read-mostly boots (G-12) ─────────────────────────────

    private static readonly object SharedGate = new();
    private static readonly Dictionary<string, (Task<PackOracle> Boot, int Users)> Shared = new(StringComparer.Ordinal);

    private sealed class SharedLease(string name, PackOracle oracle) : IAsyncDisposable {
        public PackOracle Oracle { get; } = oracle;
        public ValueTask DisposeAsync() => ReleaseSharedAsync(name);
    }

    private sealed class TestBoot(PackOracle oracle, SharedLease? lease, bool owned) : IAsyncDisposable {
        public PackOracle Oracle { get; } = oracle;

        public async ValueTask DisposeAsync() {
            if (lease is not null)
                await lease.DisposeAsync();
            else if (owned)
                await Oracle.DisposeAsync();
        }
    }

    private static async Task<TestBoot> TestBootAsync(PackOracleDomain fixture, bool share) {
        if (!share)
            return new TestBoot(await PackOracle.BootAsync(fixture), null, owned: true);
        var lease = await SharedBootAsync(fixture);
        return new TestBoot(lease.Oracle, lease, owned: false);
    }

    private static async Task<SharedLease> SharedBootAsync(PackOracleDomain fixture) {
        Task<PackOracle> boot;
        lock (SharedGate) {
            if (Shared.TryGetValue(fixture.Name, out var active)) {
                boot = active.Boot;
                Shared[fixture.Name] = (boot, active.Users + 1);
            }
            else {
                boot = PackOracle.BootAsync(fixture);
                Shared[fixture.Name] = (boot, 1);
            }
        }
        try {
            return new SharedLease(fixture.Name, await boot);
        }
        catch {
            await ReleaseSharedAsync(fixture.Name);
            throw;
        }
    }

    private static async ValueTask ReleaseSharedAsync(string name) {
        Task<PackOracle>? finished = null;
        lock (SharedGate) {
            if (!Shared.TryGetValue(name, out var active))
                return;
            if (active.Users > 1)
                Shared[name] = (active.Boot, active.Users - 1);
            else {
                Shared.Remove(name);
                if (active.Boot.IsCompletedSuccessfully)
                    finished = active.Boot;
            }
        }
        if (finished is not null)
            await (await finished).DisposeAsync();
    }

    /// <summary>#1337: a unique collision on a non-Text key is the same 409 ProblemDetails whether the
    /// row is found by the pre-check or the database index, for every canonical key type.</summary>
    private async Task NonTextUniqueCollision_Returns409Not500_Issue1337(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.NonTextUnique1337);
        static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
        const string baseline = """{"Seq":1,"Day":"2026-12-21","At":"2026-12-21T10:00:00Z","Price":1.005,"Active":true}""";
        using var created = await oracle.Client.PostAsync("/api/tickets", Json(baseline));
        await Assert.That((int)created.StatusCode).IsEqualTo(201);

        var collisions = new (string Property, string Body)[] {
            ("Seq", """{"Seq":1,"Day":"2026-12-22","At":"2026-12-22T11:00:00Z","Price":2.005,"Active":false}"""),
            ("Day", """{"Seq":2,"Day":"2026-12-21","At":"2026-12-22T11:00:00Z","Price":3.005,"Active":false}"""),
            ("At", """{"Seq":3,"Day":"2026-12-23","At":"2026-12-21T10:00:00Z","Price":4.005,"Active":false}"""),
            ("Price", """{"Seq":4,"Day":"2026-12-24","At":"2026-12-24T11:00:00Z","Price":1.005,"Active":false}"""),
        };
        foreach (var (property, body) in collisions) {
            using var response = await oracle.Client.PostAsync("/api/tickets", Json(body));
            await Assert.That((int)response.StatusCode).IsEqualTo(409).Because(property);
            using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            await Assert.That(problem.RootElement.GetProperty("title").GetString()).IsEqualTo("Unique").Because(property);
            await Assert.That(problem.RootElement.GetProperty("elementPath").GetString()).IsEqualTo($"Ticket.{property}").Because(property);
        }

        // Boolean has two values: a row with false and every other key distinct stores, then collides on false.
        using var falseRow = await oracle.Client.PostAsync("/api/tickets",
            Json("""{"Seq":5,"Day":"2026-12-25","At":"2026-12-25T11:00:00Z","Price":5.005,"Active":false}"""));
        await Assert.That((int)falseRow.StatusCode).IsEqualTo(201);
        using var boolCollision = await oracle.Client.PostAsync("/api/tickets",
            Json("""{"Seq":6,"Day":"2026-12-26","At":"2026-12-26T11:00:00Z","Price":6.005,"Active":false}"""));
        await Assert.That((int)boolCollision.StatusCode).IsEqualTo(409);
        using var problem2 = JsonDocument.Parse(await boolCollision.Content.ReadAsStringAsync());
        await Assert.That(problem2.RootElement.GetProperty("elementPath").GetString()).IsEqualTo("Ticket.Active");
    }

    /// <summary>#1335: the database holds the VM's edge values losslessly — maximum decimal scale and a
    /// Duration beyond 24 hours (negative and positive) round-trip unchanged.</summary>
    private async Task DecimalMaxScaleAndLongNegativeDuration_RoundTrip_Issue1335(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.EdgeValues1335);
        static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
        const string tiny = "0.0000000000000000000000000001";
        const string huge = "79228162514264337593543950335";
        var cases = new[] {
            ("tiny", tiny, "1.06:00:00"),
            ("huge", huge, "-1.06:00:00"),
        };
        foreach (var (label, price, span) in cases) {
            using var created = await oracle.Client.PostAsync(
                "/api/readings",
                Json($$"""{"Label":"{{label}}","Price":{{price}},"Span":"{{span}}"}"""));
            await Assert.That((int)created.StatusCode).IsEqualTo(201)
                .Because($"{label}: {await created.Content.ReadAsStringAsync()}");

            using var row = JsonDocument.Parse(await oracle.Client.GetStringAsync($"/api/readings/{label}"));
            await Assert.That(row.RootElement.GetProperty("price").GetDecimal())
                .IsEqualTo(decimal.Parse(price, System.Globalization.CultureInfo.InvariantCulture)).Because(label);
            await Assert.That(row.RootElement.GetProperty("span").GetString()).IsEqualTo(span).Because(label);
        }
    }

    /// <summary>#1330: a keyword-named length column emits quoted SQLite CHECK SQL, so the host boots
    /// and the create succeeds instead of crashing EnsureCreated with a syntax error.</summary>
    private async Task KeywordNamedLengthCheck_BootsAndCreates_Issue1330(CancellationToken cancellationToken) {
        _ = cancellationToken;
        await using var oracle = await PackOracle.BootAsync(PackOracleDomains.KeywordChecks1330);
        using var created = await oracle.Client.PostAsync("/api/items",
            new StringContent("""{"Group":"abc","Order":5}""", Encoding.UTF8, "application/json"));
        await Assert.That((int)created.StatusCode).IsEqualTo(201).Because(await created.Content.ReadAsStringAsync());
        using var read = JsonDocument.Parse(await oracle.Client.GetStringAsync("/api/items"));
        await Assert.That(read.RootElement.EnumerateArray().Any(item =>
            item.GetProperty("group").GetString() == "abc" && item.GetProperty("order").GetInt32() == 5)).IsTrue();
    }


    // Regrouped by fixture ActionKeyArgument940: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_ActionKeyArgument940_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/ActionEntityArgument_WithANumericNaturalKey_ResolvesTheTargetItNames", "fixture=ActionKeyArgument940", "existing assertions pass", async ct => { await ActionEntityArgument_WithANumericNaturalKey_ResolvesTheTargetItNames(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/ActionKeyArgument940", cases, expectedCount: 1);
    }

    // Regrouped by fixture ActionShadowKeyArgument940: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_ActionShadowKeyArgument940_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/ActionEntityArgument_WithAShadowKey_Answers404NotA500", "fixture=ActionShadowKeyArgument940", "existing assertions pass", async ct => { await ActionEntityArgument_WithAShadowKey_Answers404NotA500(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/ActionShadowKeyArgument940", cases, expectedCount: 1);
    }

    // Regrouped by fixture Binary905: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_Binary905_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/BinaryProperty_CreatesAndReadsBackAsBase64", "fixture=Binary905", "existing assertions pass", async _ => { await BinaryProperty_CreatesAndReadsBackAsBase64(); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/Binary905", cases, expectedCount: 1);
    }

    // Regrouped by fixture Constraints563: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_Constraints563_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/GeneratedSchema_RefusesTooShortText_AndAppliesTheDeclaredDefault_Issue563", "fixture=Constraints563", "existing assertions pass", async _ => { await GeneratedSchema_RefusesTooShortText_AndAppliesTheDeclaredDefault_Issue563(); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/Constraints563", cases, expectedCount: 1);
    }

    // Regrouped by fixture CreateLink11b: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_CreateLink11b_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/PostSection_CarryingItsCourseKey_RunsTheUniversityFlowLikeTheSimulator", "fixture=CreateLink11b", "existing assertions pass", async ct => { await PostSection_CarryingItsCourseKey_RunsTheUniversityFlowLikeTheSimulator(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/PostSection_UnknownCourseKey_Returns404NamingTheCourse", "fixture=CreateLink11b", "existing assertions pass", async ct => { await PostSection_UnknownCourseKey_Returns404NamingTheCourse(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/PostSection_OmittedOrNullCourse_AnswersWhatTheSimulatorAnswers", "fixture=CreateLink11b", "existing assertions pass", async ct => { await PostSection_OmittedOrNullCourse_AnswersWhatTheSimulatorAnswers(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/CreateLink11b", cases, expectedCount: 3);
    }

    // Regrouped by fixture CreateLinkReads11b: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_CreateLinkReads11b_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/PostSection_WhoseEntryReadsThroughTheCourse_LoadsTheRegionFirst", "fixture=CreateLinkReads11b", "existing assertions pass", async ct => { await PostSection_WhoseEntryReadsThroughTheCourse_LoadsTheRegionFirst(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/CreateLinkReads11b", cases, expectedCount: 1);
    }

    // Regrouped by fixture CreateWatch560: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_CreateWatch560_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/When_ACreateTransitionsAStoredEntity_ItsWatchersFire_Issue560", "fixture=CreateWatch560", "existing assertions pass", async ct => { await When_ACreateTransitionsAStoredEntity_ItsWatchersFire_Issue560(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/CreateWatch560", cases, expectedCount: 1);
    }

    // Regrouped by fixture Desk658: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_Desk658_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/Action_GuardOverStoredToOne_SeesTheAssignee_Issue658", "fixture=Desk658", "existing assertions pass", async ct => { await Action_GuardOverStoredToOne_SeesTheAssignee_Issue658(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/Desk658", cases, expectedCount: 1);
    }

    // Regrouped by fixture DeskUnassigned658: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_DeskUnassigned658_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/Action_GuardOverAbsentToOne_RefusesAsTheSimulatorDoes_Issue658", "fixture=DeskUnassigned658", "existing assertions pass", async ct => { await Action_GuardOverAbsentToOne_RefusesAsTheSimulatorDoes_Issue658(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/DeskUnassigned658", cases, expectedCount: 1);
    }

    // Regrouped by fixture EdgeValues1335: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_EdgeValues1335_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/DecimalMaxScaleAndLongNegativeDuration_RoundTrip_Issue1335", "fixture=EdgeValues1335", "existing assertions pass", async ct => { await DecimalMaxScaleAndLongNegativeDuration_RoundTrip_Issue1335(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/EdgeValues1335", cases, expectedCount: 1);
    }

    // Regrouped by fixture Failures687: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_Failures687_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/Failure_KindDrivesStatus_AndBodyIsProblemDetails", "fixture=Failures687", "existing assertions pass", async ct => { await Failure_KindDrivesStatus_AndBodyIsProblemDetails(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/Create_ConcurrentSameUniqueKey_OneCreatedRestUniqueConflict_Issue562", "fixture=Failures687", "existing assertions pass", async ct => { await Create_ConcurrentSameUniqueKey_OneCreatedRestUniqueConflict_Issue562(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/Failures687", cases, expectedCount: 2);
    }

    // Regrouped by fixture Fleet560: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_Fleet560_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/When_WatchedChildHasANonOwnedBackNavigation_HandlerReadsItsWholeStoredState_Issue560", "fixture=Fleet560", "existing assertions pass", async ct => { await When_WatchedChildHasANonOwnedBackNavigation_HandlerReadsItsWholeStoredState_Issue560(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/When_AHandlerTransitionsAWatchedEntity_TheNextWatchersFire_Issue560", "fixture=Fleet560", "existing assertions pass", async ct => { await When_AHandlerTransitionsAWatchedEntity_TheNextWatchersFire_Issue560(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/When_AnActionTransitionsOtherEntitiesThroughItsNavigations_TheirWatchersFire_Issue560", "fixture=Fleet560", "existing assertions pass", async ct => { await When_AnActionTransitionsOtherEntitiesThroughItsNavigations_TheirWatchersFire_Issue560(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/Fleet560", cases, expectedCount: 3);
    }

    // Regrouped by fixture Fulfillment675: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_Fulfillment675_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/Create_DesignatedInitialStage_HonouredOverHttp", "fixture=Fulfillment675", "existing assertions pass", async ct => { await Create_DesignatedInitialStage_HonouredOverHttp(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/Fulfillment675", cases, expectedCount: 1);
    }

    // Regrouped by fixture Inventory588: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_Inventory588_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/GeneratedInventoryApp_Seed_IsOptIn_Issue595", "fixture=Inventory588", "existing assertions pass", async _ => { await GeneratedInventoryApp_Seed_IsOptIn_Issue595(); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/Create_ShadowKeyEntity_AnswersCreatedWithAGettableLocation_Issue589", "fixture=Inventory588", "existing assertions pass", async ct => { await Create_ShadowKeyEntity_AnswersCreatedWithAGettableLocation_Issue589(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/PostProduct_OmittedRequiredPrice_Returns400Required", "fixture=Inventory588", "existing assertions pass", async ct => { await PostProduct_OmittedRequiredPrice_Returns400Required(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/Inventory588", cases, expectedCount: 3);
    }

    // Regrouped by fixture Inventory626: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_Inventory626_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/Ship_ConcurrentStageGuardedAction_OneTransitionRestConflict_Issue626", "fixture=Inventory626", "existing assertions pass", async ct => { await Ship_ConcurrentStageGuardedAction_OneTransitionRestConflict_Issue626(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/Inventory626", cases, expectedCount: 1);
    }

    // Regrouped by fixture KeywordChecks1330: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_KeywordChecks1330_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/KeywordNamedLengthCheck_BootsAndCreates_Issue1330", "fixture=KeywordChecks1330", "existing assertions pass", async ct => { await KeywordNamedLengthCheck_BootsAndCreates_Issue1330(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/KeywordChecks1330", cases, expectedCount: 1);
    }

    // Regrouped by fixture KeywordNames924: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_KeywordNames924_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/KeywordNamedEntityAndEnum_PostCreatesAndGetReturnsTheRow", "fixture=KeywordNames924", "existing assertions pass", async ct => { await KeywordNamedEntityAndEnum_PostCreatesAndGetReturnsTheRow(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/KeywordNames924", cases, expectedCount: 1);
    }

    // Regrouped by fixture LeadConvert658: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_LeadConvert658_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/Action_GuardThroughToOneOfRoot_AnswersAsTheSimulatorDoes_Issue658", "fixture=LeadConvert658", "existing assertions pass", async ct => { await Action_GuardThroughToOneOfRoot_AnswersAsTheSimulatorDoes_Issue658(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/LeadConvert658", cases, expectedCount: 1);
    }

    // Regrouped by fixture ManyWatch560: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_ManyWatch560_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/When_TheWatchedNavigationIsManyToMany_FiresAsTheSimulatorDoes_Issue560", "fixture=ManyWatch560", "existing assertions pass", async ct => { await When_TheWatchedNavigationIsManyToMany_FiresAsTheSimulatorDoes_Issue560(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/ManyWatch560", cases, expectedCount: 1);
    }

    // Regrouped by fixture Names912: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_Names912_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/Action_NavigationPathsWhoseLocalNamesCollide_CompileAndAnswerAsTheSimulatorDoes_Issue912", "fixture=Names912", "existing assertions pass", async ct => { await Action_NavigationPathsWhoseLocalNamesCollide_CompileAndAnswerAsTheSimulatorDoes_Issue912(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/Names912", cases, expectedCount: 1);
    }

    // Regrouped by fixture Navigations594: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_Navigations594_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/GeneratedHost_GetLoadsNavigations_Issue594", "fixture=Navigations594", "existing assertions pass", async _ => { await GeneratedHost_GetLoadsNavigations_Issue594(); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/Navigations594", cases, expectedCount: 1);
    }

    // Regrouped by fixture NodeLink912: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_NodeLink912_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/Action_CreateIntoOccupiedToOne_IsLinkConflict_AndCreatesNoSecondRow_Issue912", "fixture=NodeLink912", "existing assertions pass", async ct => { await Action_CreateIntoOccupiedToOne_IsLinkConflict_AndCreatesNoSecondRow_Issue912(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/NodeLink912", cases, expectedCount: 1);
    }

    // Regrouped by fixture NonTextUnique1337: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_NonTextUnique1337_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/NonTextUniqueCollision_Returns409Not500_Issue1337", "fixture=NonTextUnique1337", "existing assertions pass", async ct => { await NonTextUniqueCollision_Returns409Not500_Issue1337(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/NonTextUnique1337", cases, expectedCount: 1);
    }

    // Regrouped by fixture OptionalKeys687: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_OptionalKeys687_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/OptionalUniqueDateKey_HostCompilesAndServes", "fixture=OptionalKeys687", "existing assertions pass", async ct => { await OptionalUniqueDateKey_HostCompilesAndServes(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/OptionalKeys687", cases, expectedCount: 1);
    }

    // Regrouped by fixture OwnedChild560: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_OwnedChild560_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/When_WatchedChildIsOwnedAndNested_FiresExactlyOnce_Issue560", "fixture=OwnedChild560", "existing assertions pass", async ct => { await When_WatchedChildIsOwnedAndNested_FiresExactlyOnce_Issue560(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/OwnedChild560", cases, expectedCount: 1);
    }

    // Regrouped by fixture PublicLineInternalOrder604: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_PublicLineInternalOrder604_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/PublicChildWithInternalParentNav_BootsAndReadsLinesThroughNestedRoute", "fixture=PublicLineInternalOrder604", "existing assertions pass", async _ => { await PublicChildWithInternalParentNav_BootsAndReadsLinesThroughNestedRoute(); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/PublicLineInternalOrder604", cases, expectedCount: 1);
    }

    // Regrouped by fixture PublicOrderInternalLine604: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_PublicOrderInternalLine604_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/PublicEntityWithInternalManyNav_BootsAndPersistsLines", "fixture=PublicOrderInternalLine604", "existing assertions pass", async _ => { await PublicEntityWithInternalManyNav_BootsAndPersistsLines(); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/PublicOrderInternalLine604", cases, expectedCount: 1);
    }

    // Regrouped by fixture PublicOrderInternalReceipt604: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_PublicOrderInternalReceipt604_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/PublicEntityWithInternalUnidirectionalToOneNav_PersistsTheReceipt_DatabaseDoesNotEnforceOneToOne", "fixture=PublicOrderInternalReceipt604", "existing assertions pass", async _ => { await PublicEntityWithInternalUnidirectionalToOneNav_PersistsTheReceipt_DatabaseDoesNotEnforceOneToOne(); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/PublicOrderInternalReceipt604", cases, expectedCount: 1);
    }

    // Regrouped by fixture PublicOrderInternalReceiptBidirectional604: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_PublicOrderInternalReceiptBidirectional604_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/PublicEntityWithBidirectionalInternalOneToOne_Boots_Issue791", "fixture=PublicOrderInternalReceiptBidirectional604", "existing assertions pass", async _ => { await PublicEntityWithBidirectionalInternalOneToOne_Boots_Issue791(); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/PublicEntityWithBidirectionalInternalOneToOne_IssueWritesThePart_ReadBackByValue", "fixture=PublicOrderInternalReceiptBidirectional604", "existing assertions pass", async _ => { await PublicEntityWithBidirectionalInternalOneToOne_IssueWritesThePart_ReadBackByValue(); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/PublicOrderInternalReceiptBidirectional604", cases, expectedCount: 2);
    }

    // Regrouped by fixture PublicOrderInternalReceiptTwoWay604: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_PublicOrderInternalReceiptTwoWay604_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/PublicEntityWithTwoWayNonOwnedInternalOneToOne_Boots_Issue791", "fixture=PublicOrderInternalReceiptTwoWay604", "existing assertions pass", async _ => { await PublicEntityWithTwoWayNonOwnedInternalOneToOne_Boots_Issue791(); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/PublicOrderInternalReceiptTwoWay604", cases, expectedCount: 1);
    }

    // Regrouped by fixture PublicOrderOwnedInternalLine604: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_PublicOrderOwnedInternalLine604_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/PublicEntityWithInternalOwnedManyNav_ReadsLinesBackThroughNestedRoute", "fixture=PublicOrderOwnedInternalLine604", "existing assertions pass", async _ => { await PublicEntityWithInternalOwnedManyNav_ReadsLinesBackThroughNestedRoute(); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/PublicEntityWithInternalOwnedManyNav_KeepsTwoOrdersLinesSeparate", "fixture=PublicOrderOwnedInternalLine604", "existing assertions pass", async _ => { await PublicEntityWithInternalOwnedManyNav_KeepsTwoOrdersLinesSeparate(); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/PublicOrderOwnedInternalLine604", cases, expectedCount: 2);
    }

    // Regrouped by fixture PublicOrderPublicLine604: the original test methods are the cases of this combined suite.
    [Test]
    [Timeout(300_000)]
    public async Task PackOracleTests_PublicOrderPublicLine604_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/GeneratedPublicEntityWithPublicNav_BootsAndServesOrderList", "fixture=PublicOrderPublicLine604", "existing assertions pass", async _ => { await GeneratedPublicEntityWithPublicNav_BootsAndServesOrderList(); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/PublicOrderPublicLine604", cases, expectedCount: 1);
    }

    // Regrouped by fixture ReadDepth912: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_ReadDepth912_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/Action_GuardAndReadThroughTwoLinks_AnswersAsTheSimulatorDoes_Issue912", "fixture=ReadDepth912", "existing assertions pass", async ct => { await Action_GuardAndReadThroughTwoLinks_AnswersAsTheSimulatorDoes_Issue912(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/Action_ReadThroughThreeLinks_AnswersAsTheSimulatorDoes_Issue912", "fixture=ReadDepth912", "existing assertions pass", async ct => { await Action_ReadThroughThreeLinks_AnswersAsTheSimulatorDoes_Issue912(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/Action_ReadThroughAnUnlinkedLinkMidPath_AnswersAsTheSimulatorDoes_Issue912", "fixture=ReadDepth912", "existing assertions pass", async ct => { await Action_ReadThroughAnUnlinkedLinkMidPath_AnswersAsTheSimulatorDoes_Issue912(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/Action_ReadThroughAnUnlinkedOptionalNonLeafLink_AnswersAsTheSimulatorDoes_Issue912", "fixture=ReadDepth912", "existing assertions pass", async ct => { await Action_ReadThroughAnUnlinkedOptionalNonLeafLink_AnswersAsTheSimulatorDoes_Issue912(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/Action_QuantifierBodyReadingEachItemsLink_AnswersAsTheSimulatorDoes_Issue912", "fixture=ReadDepth912", "existing assertions pass", async ct => { await Action_QuantifierBodyReadingEachItemsLink_AnswersAsTheSimulatorDoes_Issue912(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/Action_FanOutIntoItemsThatReadTheirOwnLink_AnswersAsTheSimulatorDoes_Issue912", "fixture=ReadDepth912", "existing assertions pass", async ct => { await Action_FanOutIntoItemsThatReadTheirOwnLink_AnswersAsTheSimulatorDoes_Issue912(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/Action_NestedRouteReadingThroughItsParentsLink_AnswersAsTheSimulatorDoes_Issue912", "fixture=ReadDepth912", "existing assertions pass", async ct => { await Action_NestedRouteReadingThroughItsParentsLink_AnswersAsTheSimulatorDoes_Issue912(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/Action_CollectionUnderAToOne_AnswersAsTheSimulatorDoes_Issue912", "fixture=ReadDepth912", "existing assertions pass", async ct => { await Action_CollectionUnderAToOne_AnswersAsTheSimulatorDoes_Issue912(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/Action_CollectionInACollection_AnswersAsTheSimulatorDoes_Issue912", "fixture=ReadDepth912", "existing assertions pass", async ct => { await Action_CollectionInACollection_AnswersAsTheSimulatorDoes_Issue912(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/ReadDepth912", cases, expectedCount: 9);
    }

    // Regrouped by fixture RequiredLink683: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_RequiredLink683_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/PostOrder_RootWithARequiredLink_HasNoPostRoute", "fixture=RequiredLink683", "existing assertions pass", async ct => { await PostOrder_RootWithARequiredLink_HasNoPostRoute(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/RequiredLink683", cases, expectedCount: 1);
    }

    // Regrouped by fixture RequiredOmitted683: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_RequiredOmitted683_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/PostGizmo_OmittedOrNullRequiredValue_AnswersWhatTheSimulatorAnswers", "fixture=RequiredOmitted683", "existing assertions pass", async ct => { await PostGizmo_OmittedOrNullRequiredValue_AnswersWhatTheSimulatorAnswers(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/RequiredOmitted683", cases, expectedCount: 1);
    }

    // Regrouped by fixture RootChild560: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_RootChild560_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/When_WatchedChildIsARootWithoutABackNavigation_FiresAsTheSimulatorDoes_Issue560", "fixture=RootChild560", "existing assertions pass", async ct => { await When_WatchedChildIsARootWithoutABackNavigation_FiresAsTheSimulatorDoes_Issue560(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/RootChild560", cases, expectedCount: 1);
    }

    // Regrouped by fixture RouteKeys687: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_RouteKeys687_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/NaturalKey_NeedingEscape_LocationIsEscapedAndRoundTrips", "fixture=RouteKeys687", "existing assertions pass", async ct => { await NaturalKey_NeedingEscape_LocationIsEscapedAndRoundTrips(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/NaturalKeyContainingSlash_Is400BeforeTheRowIsSaved", "fixture=RouteKeys687", "existing assertions pass", async ct => { await NaturalKeyContainingSlash_Is400BeforeTheRowIsSaved(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/NaturalKey_NeedingNoEscape_LocationIsUnchanged", "fixture=RouteKeys687", "existing assertions pass", async ct => { await NaturalKey_NeedingNoEscape_LocationIsUnchanged(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/DateKey_LocationIsInvariantAndRoundTrips", "fixture=RouteKeys687", "existing assertions pass", async ct => { await DateKey_LocationIsInvariantAndRoundTrips(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/GetBody_MembersFollowTheDeclaredContract", "fixture=RouteKeys687", "existing assertions pass", async ct => { await GetBody_MembersFollowTheDeclaredContract(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/RouteKeys687", cases, expectedCount: 5);
    }

    // Regrouped by fixture SameRow912: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_SameRow912_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/Action_ParameterThatIsTheSameRowAsALink_AnswersAsTheSimulatorDoes_Issue912", "fixture=SameRow912", "existing assertions pass", async ct => { await Action_ParameterThatIsTheSameRowAsALink_AnswersAsTheSimulatorDoes_Issue912(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/SameRow912", cases, expectedCount: 1);
    }

    // Regrouped by fixture Shipment559: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_Shipment559_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/DecimalRange_EveryValidValueSaves_AndOutOfRangeIsCreateRange_Issue559", "fixture=Shipment559", "existing assertions pass", async ct => { await DecimalRange_EveryValidValueSaves_AndOutOfRangeIsCreateRange_Issue559(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/Shipment559", cases, expectedCount: 1);
    }

    // Regrouped by fixture Shipment560: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_Shipment560_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/StoredSubscription_IsRestoredAfterReload_SoTheParentHandlerRuns_Issue560", "fixture=Shipment560", "existing assertions pass", async ct => { await StoredSubscription_IsRestoredAfterReload_SoTheParentHandlerRuns_Issue560(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/Shipment560", cases, expectedCount: 1);
    }

    // Regrouped by fixture Slots654: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_Slots654_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/DateTimePlusDurationValue_ActionRunsOnTheHttpHost", "fixture=Slots654", "existing assertions pass", async ct => { await DateTimePlusDurationValue_ActionRunsOnTheHttpHost(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/Slots654", cases, expectedCount: 1);
    }

    // Regrouped by fixture Tally653: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_Tally653_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/ActionSuccess_PersistsEffects", "fixture=Tally653", "existing assertions pass", async ct => { await ActionSuccess_PersistsEffects(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/Bump_ConcurrentIncrements_SuccessesEqualFinalValue_Issue653", "fixture=Tally653", "existing assertions pass", async ct => { await Bump_ConcurrentIncrements_SuccessesEqualFinalValue_Issue653(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/Tally653", cases, expectedCount: 2);
    }

    // Regrouped by fixture Temporal923: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_Temporal923_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/PostThing_TemporalHttpSampleBody_Returns201", "fixture=Temporal923", "existing assertions pass", async ct => { await PostThing_TemporalHttpSampleBody_Returns201(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/Temporal923", cases, expectedCount: 1);
    }

    // Regrouped by fixture Tree560: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_Tree560_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/When_AnEntityWatchesItsOwnKind_TheCascadeClimbsUntilItStops_Issue560", "fixture=Tree560", "existing assertions pass", async ct => { await When_AnEntityWatchesItsOwnKind_TheCascadeClimbsUntilItStops_Issue560(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/Tree560", cases, expectedCount: 1);
    }

    // Regrouped by fixture TwoLinks11b: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_TwoLinks11b_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/PostRoute_TwoLinksToOneEntityType_AreNotSwapped", "fixture=TwoLinks11b", "existing assertions pass", async ct => { await PostRoute_TwoLinksToOneEntityType_AreNotSwapped(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/TwoLinks11b", cases, expectedCount: 1);
    }

    // Regrouped by fixture TwoParams912: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_TwoParams912_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/Action_TwoParametersOfOneEntityType_AnswerAsTheSimulatorDoes_Issue912", "fixture=TwoParams912", "existing assertions pass", async ct => { await Action_TwoParametersOfOneEntityType_AnswerAsTheSimulatorDoes_Issue912(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/TwoParams912", cases, expectedCount: 1);
    }

    // Regrouped by fixture UtcRoundtrip937: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_UtcRoundtrip937_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/StoredDateTime_GetCarriesTheUtcMarkerThePostEchoed", "fixture=UtcRoundtrip937", "existing assertions pass", async ct => { await StoredDateTime_GetCarriesTheUtcMarkerThePostEchoed(ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/StoredDateTime_WithAnOffset_ReadsBackAsTheSameInstantInUtc", "fixture=UtcRoundtrip937", "existing assertions pass", async ct => { await StoredDateTime_WithAnOffset_ReadsBackAsTheSameInstantInUtc(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/UtcRoundtrip937", cases, expectedCount: 2);
    }

    // Regrouped by fixture ValueBinding24b: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_ValueBinding24b_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/ValueTypePayload_BindsOverHttp_WithInitOnlyProperties", "fixture=ValueBinding24b", "existing assertions pass", async ct => { await ValueTypePayload_BindsOverHttp_WithInitOnlyProperties(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/ValueBinding24b", cases, expectedCount: 1);
    }

    // Regrouped by fixture Warehouse620: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_Warehouse620_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/ActionFailure_DoesNotPersistPartialWrites", "fixture=Warehouse620", "existing assertions pass", async ct => { await ActionFailure_DoesNotPersistPartialWrites(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/Warehouse620", cases, expectedCount: 1);
    }

    // Regrouped by fixture Watch912: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleFull")]
    [Timeout(300_000)]
    public async Task PackOracleTests_Watch912_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/Action_WhenHandlerRegisteredInTheSameRequest_ReadsThroughALink_AnswersAsTheSimulatorDoes_Issue912", "fixture=Watch912", "existing assertions pass", async ct => { await Action_WhenHandlerRegisteredInTheSameRequest_ReadsThroughALink_AnswersAsTheSimulatorDoes_Issue912(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/Watch912", cases, expectedCount: 1);
    }

    // Regrouped by fixture schema: the original test methods are the cases of this combined suite.
    [Test]
    [Timeout(300_000)]
    public async Task PackOracleTests_schema_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
            new("PackOracleTests/Boot_OldSchemaDatabase_ExitsWithClearMessage", "fixture=schema", "existing assertions pass", async ct => { await Boot_OldSchemaDatabase_ExitsWithClearMessage("required property added", "Tally: entity {\n  Name: Text unique length(1, 20)\n  N: Number default(0) range(0, 1000000)\n  Label: Text length(1, 10)\n  Bump: action { assign N to N + 1 }\n}", ct); return CaseObservation.Pass("passed"); }),
            new("PackOracleTests/Boot_SameSchema_Twice_Serves", "fixture=schema", "existing assertions pass", async ct => { await Boot_SameSchema_Twice_Serves(ct); return CaseObservation.Pass("passed"); }),
        };
        await CaseRunner.RunAsync("PackOracleTests/schema", cases, expectedCount: 2);
    }

    // Regrouped by fixture subset: the original test methods are the cases of this combined suite.
    [Test]
    [Category("OracleSubset")]
    [Timeout(300_000)]
    public async Task PackOracleTests_subset_Cases(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var cases = new List<TestCase> {
        };
        foreach (var fixture in PackOracleDomains.Subset)
            cases.Add(new($"PackOracleTests/Boot_SubsetDomain_ServesJsonList/{fixture.Name}", $"fixture={fixture.Name}", "existing assertions pass", async _ => { await Boot_SubsetDomain_ServesJsonList(fixture); return CaseObservation.Pass("passed"); }));
        await CaseRunner.RunAsync("PackOracleTests/subset", cases, expectedCount: cases.Count);
    }
}