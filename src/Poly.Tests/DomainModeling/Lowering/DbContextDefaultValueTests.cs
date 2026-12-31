using System.Reflection;

using Microsoft.EntityFrameworkCore;

using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #563/#1577: a column default must not swallow a value. EF treats a value equal to a property's sentinel
/// (the CLR default) as "unset" when the property has a store default, so a non-CLR value-type default
/// overwrote member 0 values on insert. Value-type defaults other than the CLR default stay off the schema;
/// Create still applies them in memory, and a member-0 value round-trips through SQLite.
/// </summary>
public class DbContextDefaultValueTests {
    private const string Fixture = """
        domain Freight
        uses sqlite
        uses http

        CoverageState: public enum { Modelled, Unmapped }
        Carrier: public entity {
          Name: Text unique length(2, 80)
          Active: Boolean default(true)
          State: CoverageState default(Unmapped)
          Visits: Number default(7)
        }
        """;

    [Test]
    public async Task Create_ValueEqualToTheClrDefault_IsWritten_NotReplacedByTheStoreDefault() {
        using var model = EfModel.Create(Fixture, "Freight").EnsureSchema();

        var carrier = model.Assembly.GetTypes().Single(t => t.Name == "Carrier");
        var create = carrier.GetMethod("Create", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        var result = create.Invoke(null, ["AB", false, null, null])!;
        await Assert.That((bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!).IsTrue();

        model.Db.Add(result.GetType().GetProperty("Value")!.GetValue(result)!);
        await model.Db.SaveChangesAsync();

        await Assert.That(Scalar(model, "SELECT active FROM Carriers WHERE name = 'AB'")).IsEqualTo("0");
    }

    [Test]
    public async Task NonClrValueTypeDefaults_KeepSchemaDefault_UseDeclaredSentinel_AndCreateAppliesThem() {
        using var model = EfModel.Create(Fixture, "FreightDefaultsModel").EnsureSchema();
        var entity = model.Entity("Carrier");
        var stateType = model.Assembly.GetTypes().Single(t => t.Name == "CoverageState");
        var unmapped = Enum.Parse(stateType, "Unmapped");

        // The declared default stays as the DB default for rows written outside the domain (#563), and the
        // property sentinel is that same default, so every other value (including CLR default member 0) is
        // written explicitly instead of being replaced by the store default (#1577).
        await Assert.That(entity.FindProperty("Active")!.FindAnnotation("Relational:DefaultValue")).IsNotNull();
        await Assert.That(entity.FindProperty("State")!.FindAnnotation("Relational:DefaultValue")).IsNotNull();
        await Assert.That(entity.FindProperty("Visits")!.FindAnnotation("Relational:DefaultValue")).IsNotNull();
        await Assert.That(entity.FindProperty("Active")!.Sentinel is true).IsTrue();
        await Assert.That(entity.FindProperty("State")!.Sentinel).IsEqualTo(unmapped);
        await Assert.That(entity.FindProperty("Visits")!.Sentinel).IsEqualTo(7L);

        var carrier = GeneratedEntity.Create(model, "Carrier", ("Name", "CD"));
        model.Db.Add(carrier);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var reloaded = GeneratedEntity.LoadSingle(model, model.Db, "Carrier");
        await Assert.That((bool)GeneratedEntity.Property(reloaded, "Active")!).IsTrue();
        await Assert.That(GeneratedEntity.Property(reloaded, "State")!.ToString()).IsEqualTo("Unmapped");
        await Assert.That(GeneratedEntity.Property(reloaded, "Visits")).IsEqualTo(7L);

        using var external = model.Connection.CreateCommand();
        external.CommandText = "INSERT INTO Carriers (name) VALUES ('GH')";
        await Assert.That(await external.ExecuteNonQueryAsync()).IsEqualTo(1);
        await Assert.That(Scalar(model, "SELECT active FROM Carriers WHERE name = 'GH'")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT state FROM Carriers WHERE name = 'GH'")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT visits FROM Carriers WHERE name = 'GH'")).IsEqualTo("7");
    }

    [Test]
    public async Task MemberZeroEnum_ZeroNumber_AndFalseBoolean_RoundTripThroughSqlite() {
        using var model = EfModel.Create(Fixture, "FreightRoundTrip").EnsureSchema();
        var stateType = model.Assembly.GetTypes().Single(t => t.Name == "CoverageState");
        var modelled = Enum.Parse(stateType, "Modelled");
        await Assert.That(Convert.ToInt32(modelled, System.Globalization.CultureInfo.InvariantCulture)).IsEqualTo(0);

        var carrier = GeneratedEntity.Create(model, "Carrier",
            ("Name", "EF"), ("Active", false), ("State", modelled), ("Visits", 0L));
        model.Db.Add(carrier);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var reloaded = GeneratedEntity.LoadSingle(model, model.Db, "Carrier");
        await Assert.That(GeneratedEntity.Property(reloaded, "State")).IsEqualTo(modelled);
        await Assert.That((bool)GeneratedEntity.Property(reloaded, "Active")!).IsFalse();
        await Assert.That(GeneratedEntity.Property(reloaded, "Visits")).IsEqualTo(0L);
        await Assert.That(Scalar(model, "SELECT state FROM Carriers WHERE name = 'EF'")).IsEqualTo("0");
        await Assert.That(Scalar(model, "SELECT visits FROM Carriers WHERE name = 'EF'")).IsEqualTo("0");
    }

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }
}
