using Microsoft.Extensions.Time.Testing;

namespace MicroKit.Messaging.IntegrationTests.PostgreSql;

/// <summary>
/// The EF outbox claim's <c>Contains</c> filter over <see cref="MessageId"/> translates on PostgreSQL.
/// </summary>
/// <remarks>
/// The claim under real concurrency — disjoint, bounded, one row raced by many claims, a stale token fenced —
/// is the store conformance's (#135), run on PostgreSQL by <c>MicroKit.Messaging.IntegrationTests.Conformance</c>.
/// Skipped, not failed, when Docker is absent.
/// </remarks>
[Collection(PostgreSqlSuite.Name)]
public sealed class OutboxClaimConcurrencyTests(PostgreSqlFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 8, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    [DockerRequiredFact]
    public async Task ClaimBatchAsync_TranslatesTheMessageIdContainsFilter()
    {
        // INTEGRATION.md flags this explicitly: the claim filters with a strongly-typed
        // MessageId inside Contains, and whether that translates depends on the value-converter
        // configuration. Confirm against the real provider rather than assuming.
        await using var schema = await NewDatabaseAsync();
        await SeedAsync(schema.ConnectionString, 12);

        await using var context = NewContext(schema.ConnectionString);
        var store = new EfOutboxStore<TestMessagingDbContext>(context, new FakeTimeProvider(Now));

        var claim = await store.ClaimBatchAsync(12, Lease, OutboxEndpoints.None, [], []);

        claim.Count.ShouldBe(12, "a client-side evaluation or a broken IN list would not claim all 12");
    }

    // ---------------------------------------------------------------------------
    // helpers
    // ---------------------------------------------------------------------------

    private static TestMessagingDbContext NewContext(string connectionString)
        => new(new DbContextOptionsBuilder<TestMessagingDbContext>()
            .UseNpgsql(connectionString)
            .Options);

    /// <summary>Creates a database unique to one test, so tests never see each other's rows.</summary>
    private async Task<TestDatabase> NewDatabaseAsync()
    {
        var name = $"outbox_{Guid.NewGuid():N}";
        var builder = new Npgsql.NpgsqlConnectionStringBuilder(fixture.ConnectionString);
        var adminConnectionString = builder.ConnectionString;
        builder.Database = name;

        await using (var admin = new Npgsql.NpgsqlConnection(adminConnectionString))
        {
            await admin.OpenAsync();
            await using var create = admin.CreateCommand();
            create.CommandText = $"CREATE DATABASE \"{name}\"";
            await create.ExecuteNonQueryAsync();
        }

        var database = new TestDatabase(builder.ConnectionString, adminConnectionString, name);

        await using var context = NewContext(database.ConnectionString);
        await context.Database.EnsureCreatedAsync();

        return database;
    }

    private static async Task<HashSet<MessageId>> SeedAsync(string connectionString, int count)
    {
        await using var context = NewContext(connectionString);

        var ids = new HashSet<MessageId>();
        for (var i = 0; i < count; i++)
        {
            var message = new OutboxMessage
            {
                Id = MessageId.New(),
                TenantId = "tenant-a",
                EventType = "MicroKit.Test.TestEvent, MicroKit.Test",
                Payload = "{}",
                Status = OutboxMessageStatus.Pending,
                OccurredOnUtc = Now.AddSeconds(-count + i),
                CreatedAtUtc = Now,
                CorrelationId = CorrelationId.New(),
            };

            ids.Add(message.Id);
            context.OutboxMessages.Add(message);
        }

        await context.SaveChangesAsync();
        return ids;
    }

    private sealed class TestDatabase(string connectionString, string adminConnectionString, string name)
        : IAsyncDisposable
    {
        public string ConnectionString { get; } = connectionString;

        public async ValueTask DisposeAsync()
        {
            Npgsql.NpgsqlConnection.ClearAllPools();

            await using var admin = new Npgsql.NpgsqlConnection(adminConnectionString);
            await admin.OpenAsync();
            await using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)";
            await drop.ExecuteNonQueryAsync();
        }
    }
}
