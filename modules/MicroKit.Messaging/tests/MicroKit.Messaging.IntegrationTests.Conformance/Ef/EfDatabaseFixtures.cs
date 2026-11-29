using Microsoft.Data.Sqlite;
using Npgsql;

namespace MicroKit.Messaging.IntegrationTests.Conformance.Ef;

/// <summary>
/// The EF store on PostgreSQL, under the four configurations a host is free to choose. Each scenario gets a
/// database cloned from a template that carries the schema, dropped when it ends.
/// </summary>
public sealed class EfPostgreSqlStoreFixture(PostgreSqlFixture server) : EfStoreFixture
{
    public static readonly ConformanceVariant Default = new("postgresql", "UseNpgsql with its defaults.");
    public static readonly ConformanceVariant RelationalNulls = new("postgresql-relational-nulls", "UseNpgsql(o => o.UseRelationalNulls()): the database's null semantics, no compensation.");
    public static readonly ConformanceVariant RetryOnFailure = new("postgresql-retry-on-failure", "UseNpgsql(o => o.EnableRetryOnFailure()): a retrying execution strategy.");
    public static readonly ConformanceVariant NoTracking = new("postgresql-no-tracking", "UseQueryTrackingBehavior(NoTracking): queries do not track by default.");

    public static IReadOnlyList<ConformanceVariant> AllVariants { get; } = [Default, RelationalNulls, RetryOnFailure, NoTracking];

    private static readonly SemaphoreSlim TemplateGate = new(1, 1);
    private static readonly Dictionary<string, string> Templates = new(StringComparer.Ordinal);

    public override IReadOnlyList<ConformanceVariant> Variants => AllVariants;

    public override IReadOnlyList<MissingCapability> MissingCapabilities => [];

    protected internal override async Task<string> CreateDatabaseAsync(CancellationToken ct)
    {
        var template = await TemplateAsync(ct);
        var name = $"conf_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(server.ConnectionString))
        {
            await admin.OpenAsync(ct);
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\" TEMPLATE \"{template}\"", admin);
            await create.ExecuteNonQueryAsync(ct);
        }

        return new NpgsqlConnectionStringBuilder(server.ConnectionString) { Database = name }.ConnectionString;
    }

    protected internal override async Task DropDatabaseAsync(string connectionString)
    {
        await using (var pooled = new NpgsqlConnection(connectionString))
        {
            NpgsqlConnection.ClearPool(pooled);
        }

        var name = new NpgsqlConnectionStringBuilder(connectionString).Database;
        await using var admin = new NpgsqlConnection(server.ConnectionString);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
    }

    protected internal override void Configure(DbContextOptionsBuilder options, string connectionString, ConformanceVariant variant)
    {
        if (variant == RelationalNulls)
        {
            options.UseNpgsql(connectionString, o => o.UseRelationalNulls());
        }
        else if (variant == RetryOnFailure)
        {
            options.UseNpgsql(connectionString, o => o.EnableRetryOnFailure());
        }
        else if (variant == NoTracking)
        {
            options.UseNpgsql(connectionString).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
        }
        else
        {
            options.UseNpgsql(connectionString);
        }
    }

    protected internal override void ConfigureReader(DbContextOptionsBuilder options, string connectionString)
        => options.UseNpgsql(connectionString);

    /// <summary>The schema once per server, in a template no connection stays open on: CREATE DATABASE clones it.</summary>
    private async Task<string> TemplateAsync(CancellationToken ct)
    {
        await TemplateGate.WaitAsync(ct);
        try
        {
            if (Templates.TryGetValue(server.ConnectionString, out var existing))
            {
                return existing;
            }

            var name = $"conf_template_{Guid.NewGuid():N}";
            await using (var admin = new NpgsqlConnection(server.ConnectionString))
            {
                await admin.OpenAsync(ct);
                await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", admin);
                await create.ExecuteNonQueryAsync(ct);
            }

            var connectionString = new NpgsqlConnectionStringBuilder(server.ConnectionString) { Database = name, Pooling = false }.ConnectionString;
            var options = new DbContextOptionsBuilder<ConformanceDbContext>().UseNpgsql(connectionString).Options;
            await using (var context = new ConformanceDbContext(options))
            {
                await context.Database.EnsureCreatedAsync(ct);
            }

            Templates[server.ConnectionString] = name;
            return name;
        }
        finally
        {
            TemplateGate.Release();
        }
    }
}

/// <summary>
/// The EF store on SQLite: a file database per scenario in write-ahead-log mode, each context on a connection
/// of its own, so two scopes hold two connections and concurrent claims meet in the database.
/// </summary>
/// <remarks>
/// <para>
/// <b>Unpooled.</b> With pooling, sixteen claims released together failed two runs in ten of the conformance
/// project (#135 V8, under the load of the PostgreSQL collection running alongside), in the driver's own open
/// and close, never in a statement:
/// </para>
/// <list type="bullet">
///   <item><c>SQLite Error 5: 'database is locked'</c> thrown by <c>SqliteConnection.Open()</c>, from EF
///   opening the connection for <c>EfInboxStore.ClaimBatchAsync</c>'s candidate query, before it ran;</item>
///   <item><c>SQLite Error 5: 'unable to delete/modify collation sequence due to active statements'</c> thrown
///   by <c>SqliteConnection.Close()</c> → <c>SqliteConnectionPool.Return</c> → <c>Deactivate</c>, after
///   <c>EfOutboxStore.ClaimBatchAsync</c>'s candidate query had completed and EF had disposed its reader.</item>
/// </list>
/// <para>
/// The claims run without a transaction, and the store holds no command or reader of its own: every statement
/// is EF Core's, disposed by EF. Unpooled, each context opens a connection of its own and the pool's activation
/// and deactivation of a reused connection never run: ten runs green.
/// </para>
/// </remarks>
public sealed class EfSqliteStoreFixture : EfStoreFixture
{
    public static readonly ConformanceVariant Default = new("sqlite", "A file database in WAL mode; each context on a connection of its own, unpooled.");

    public static readonly MissingCapability SingleWriter = new(
        StoreCapabilities.ConcurrentWriteTransactions,
        "SQLite takes one writer at a time: while an inbox attempt's transaction is open, another connection's claim waits for it to end, so a lease cannot be lost mid-attempt.");

    public static IReadOnlyList<ConformanceVariant> AllVariants { get; } = [Default];

    public static IReadOnlyList<MissingCapability> Missing { get; } = [SingleWriter];

    public override IReadOnlyList<ConformanceVariant> Variants => AllVariants;

    public override IReadOnlyList<MissingCapability> MissingCapabilities => Missing;

    protected internal override async Task<string> CreateDatabaseAsync(CancellationToken ct)
    {
        var path = Path.Combine(Path.GetTempPath(), $"mk-conformance-{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 30 }.ToString();
        try
        {
            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync(ct);
                await using var wal = connection.CreateCommand();
                wal.CommandText = "PRAGMA journal_mode=WAL;";
                await wal.ExecuteNonQueryAsync(ct);
            }

            var options = new DbContextOptionsBuilder<ConformanceDbContext>().UseSqlite(connectionString).Options;
            await using (var context = new ConformanceDbContext(options))
            {
                await context.Database.EnsureCreatedAsync(ct);
            }

            return connectionString;
        }
        catch
        {
            await DropDatabaseAsync(connectionString);
            throw;
        }
    }

    protected internal override Task DropDatabaseAsync(string connectionString)
    {
        var path = new SqliteConnectionStringBuilder(connectionString).DataSource;
        foreach (var file in new[] { path, path + "-wal", path + "-shm" })
        {
            File.Delete(file);
        }

        return Task.CompletedTask;
    }

    protected internal override void Configure(DbContextOptionsBuilder options, string connectionString, ConformanceVariant variant)
        => options.UseSqlite(connectionString);

    protected internal override void ConfigureReader(DbContextOptionsBuilder options, string connectionString)
        => options.UseSqlite(connectionString);
}
