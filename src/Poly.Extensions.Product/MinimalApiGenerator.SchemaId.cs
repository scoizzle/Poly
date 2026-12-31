using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.Extensions.Storage;
using Poly.AbstractSyntax.Nodes;

using Poly.Interpretation;
namespace Poly.Extensions.Product;

// MinimalApiGenerator (SchemaId) — the startup check that refuses a SQLite file made by a different schema.
public sealed partial class MinimalApiGenerator {
    /// <summary>
    /// The id of the schema this host's database must have, folded into a positive 31-bit integer (the range of
    /// SQLite's <c>PRAGMA user_version</c>, with 0 left to mean "no id"). Its input is <see cref="SchemaIdInput"/>.
    /// </summary>
    internal int SchemaId() => FoldSchemaId(SchemaIdInput());

    /// <summary>The same SQLite schema id for a compiled workspace domain, read from its analysis storage model.</summary>
    public static int SchemaId(Domain domain, AnalysisResult analysis) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        var storage = analysis.GetMetadata<StorageMappingMetadata>(domain)?.Storage
            ?? throw new InvalidOperationException(
                $"Domain '{domain.Name}' has no storage mapping metadata for a schema id.");
        var generator = new DbContextGenerator(
            domain, storage,
            includeOutbox: DbContextGenerator.IncludesOutbox(domain),
            includeInbox: DbContextGenerator.IncludesInbox(domain));
        return FoldSchemaId(NormalizeSchemaIdInput(generator.SchemaIdInput()));
    }

    /// <summary>
    /// What the schema id hashes: the physical schema the emitted DbContext creates — every table, column
    /// (name, CLR type, SQL type, requiredness, length, default), check constraint, primary key, alternate key,
    /// foreign key (columns, requiredness, delete behaviour), index (unique flag, columns, name), stage column and
    /// enum ordinal order, including the outbox/inbox tables a boundary workspace adds. Navigation visibility,
    /// explicit relationship-config spelling, model annotations and routes are not part of it. Line endings are
    /// normalised to <c>\n</c>.
    /// </summary>
    internal string SchemaIdInput() {
        var generator = new DbContextGenerator(
            _domain, _storageModel,
            includeOutbox: DbContextGenerator.IncludesOutbox(_domain),
            includeInbox: DbContextGenerator.IncludesInbox(_domain));
        return NormalizeSchemaIdInput(generator.SchemaIdInput());
    }

    private static string Ordinals(IEnumerable<string> members) =>
        string.Join(",", members.Select((member, ordinal) => $"{member}={ordinal}"));

    /// <summary>Line endings only: the writer joins lines with <see cref="Environment.NewLine"/>.</summary>
    internal static string NormalizeSchemaIdInput(string raw) => raw.Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>SHA-256 of the UTF-8 input; the first four bytes, big-endian, masked to 31 bits; 0 becomes 1.</summary>
    internal static int FoldSchemaId(string input) {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        var folded = BinaryPrimitives.ReadInt32BigEndian(hash) & int.MaxValue;
        return folded == 0 ? 1 : folded;
    }

    private const string UserVersionQuery = "SELECT user_version AS Value FROM pragma_user_version";

    /// <summary>
    /// SQLite only, in place of a bare <c>EnsureCreatedAsync</c>. A database this call creates is stamped with the
    /// schema id; one that already has tables must carry the same id, or the app exits before it listens. A file with
    /// tables and no id (<c>user_version</c> 0: made before schema ids, or by another tool) cannot be vouched for, so
    /// it is refused as well. <c>EnsureCreatedAsync</c> answers false exactly when the file already has tables.
    /// </summary>
    private List<Node> BuildSqliteSchemaCheck(Variable db, Variable created, int schemaId) {
        var database = new Member(db, "Database");
        var found = new Variable("found");
        var file = new Variable("databaseFile");
        var current = new Variable("schemaId");

        static Node Refuse(Node condition, InterpolatedString message) => new IfStatement(
            condition,
            new Block(
                new Invoke(new Member(new Member(new TypeReference("Console"), "Error"), "WriteLine"), message),
                new Invoke(new Member(new TypeReference("Environment"), "Exit"), new Constant(1))));

        var noId = new InterpolatedString(
            ["The database '", "' has tables but no schema id (it was created before schema ids existed, or by another tool), "
                + "so it is treated as a different version of the model; delete it, or run the app from another directory."],
            [file]);
        var otherId = new InterpolatedString(
            ["The database '", "' was created by a different version of the model (it has schema id ", ", this build has ",
                "); delete it, or run the app from another directory."],
            [file, found, current]);

        var stamp = new Await(new Invoke(new Member(database, "ExecuteSqlRawAsync"),
            new Constant($"PRAGMA user_version = {schemaId.ToString(System.Globalization.CultureInfo.InvariantCulture)}")));
        var read = new Await(new Invoke(new Member(
            new Invoke(new Member(database, "SqlQueryRaw"), new Constant(UserVersionQuery)) {
                TypeArguments = [TypeReference.To(typeof(int))]
            },
            "SingleAsync")));

        return [
            new Assignment(created, new Await(new Invoke(new Member(database, "EnsureCreatedAsync")))),
            new IfStatement(
                created,
                new Block(stamp),
                Stmts([
                    new Assignment(found, read),
                    new Assignment(file, new Invoke(
                        new Member(new TypeReference("System.IO.Path"), "GetFullPath"),
                        new Member(new Invoke(new Member(database, "GetDbConnection")), "DataSource"))),
                    Refuse(new Equal(found, new Constant(0)), noId),
                    Refuse(new NotEqual(found, current), otherId),
                ])),
        ];
    }
}