using Microsoft.Extensions.Time.Testing;

namespace MicroKit.Messaging.IntegrationTests.PostgreSql;

/// <summary>
/// The EF inbox claim's <c>Contains</c> filter over <see cref="Guid"/> row ids translates on PostgreSQL, as
/// one array parameter, server-side.
/// </summary>
/// <remarks>
/// The claim under genuine contention — disjoint and bounded over a fanned-out queue, one row raced by many
/// claims — is the store conformance's (#135), run on PostgreSQL by
/// <c>MicroKit.Messaging.IntegrationTests.Conformance</c>.
/// </remarks>
[Collection(PostgreSqlSuite.Name)]
public sealed class InboxClaimConcurrencyTests(PostgreSqlFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 8, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    private static readonly string[] Consumers =
        ["HandlerA", "HandlerB", "HandlerC", "HandlerD", "HandlerE"];

    /// <summary>
    /// The claim filters on a list of raw <see cref="Guid"/> surrogate keys. Client-side
    /// evaluation or a broken <c>IN</c> list would silently claim the wrong rows, so this pins
    /// server-side translation rather than assuming it.
    /// </summary>
    [DockerRequiredFact]
    public async Task ClaimBatchAsync_TranslatesTheRowIdContainsFilter()
    {
        await using var schema = await InboxTestDatabase.CreateAsync(fixture.ConnectionString);
        await SeedFannedOutAsync(schema.ConnectionString, messageCount: 4, consumerCount: 3);

        var sql = new List<string>();
        await using var context = new TestMessagingDbContext(
            new DbContextOptionsBuilder<TestMessagingDbContext>()
                .UseNpgsql(schema.ConnectionString)
                .LogTo(line => sql.Add(line), [DbLoggerCategory.Database.Command.Name])
                .Options);

        var store = new EfInboxStore<TestMessagingDbContext>(context, new FakeTimeProvider(Now));

        var claim = await store.ClaimBatchAsync(batchSize: 12, Lease, InboxClaimExclusions.None);

        claim.Count.ShouldBe(
            12, "a client-side evaluation or a broken IN list would not claim all 12");

        // The stamping UPDATE must carry the surrogate keys into the server, not filter in memory.
        var update = sql.FirstOrDefault(line =>
            line.Contains("UPDATE \"InboxMessages\"", StringComparison.Ordinal));

        update.ShouldNotBeNull("the claim must issue a server-side UPDATE");

        // The captured SQL, rather than an assumption:
        //
        //   UPDATE "InboxMessages" AS i
        //   SET "Status" = @p, "LockedUntilUtc" = @p4, "ClaimToken" = @p5
        //   WHERE i."RowId" = ANY (@candidateRowIds)
        //     AND NOT (i."DeadLettered")
        //     AND (i."Status" = 'Received'
        //          OR (i."Status" = 'Processing' AND i."LockedUntilUtc" <= @now))
        //     AND (i."NextRetryAtUtc" IS NULL OR i."NextRetryAtUtc" <= @now)
        //
        // `= ANY (@parameter)` is the form that matters: one bound array parameter, so the plan
        // is cached whatever the batch size. An expanded IN list of literals would work and
        // silently defeat plan caching on the module's hottest write path.
        update.ShouldContain("\"RowId\" = ANY (@candidateRowIds)");

        // And the eligibility predicate is replayed inside the UPDATE — that replay is what
        // rejects a row another processor claimed between the candidate SELECT and this stamp.
        update.ShouldContain("\"DeadLettered\"");
        update.ShouldContain("\"LockedUntilUtc\" <=");

        sql.ShouldNotContain(
            line => line.Contains("could not be translated", StringComparison.Ordinal));
    }

    /// <summary>Seeds <paramref name="messageCount"/> messages fanned out across consumers.</summary>
    private static async Task<HashSet<Guid>> SeedFannedOutAsync(
        string connectionString, int messageCount, int consumerCount = 5)
    {
        await using var context = InboxTestDatabase.NewContext(connectionString);

        var rowIds = new HashSet<Guid>();
        for (var i = 0; i < messageCount; i++)
        {
            // One MessageId, several ConsumerTypes — the shape that made the compound-key claim
            // select a cross product.
            var messageId = MessageId.New();

            for (var c = 0; c < consumerCount; c++)
            {
                var message = new InboxMessage
                {
                    RowId = Guid.NewGuid(),
                    MessageId = messageId,
                    ConsumerType = Consumers[c],
                    TenantId = "tenant-a",
                    EventType = "MicroKit.Test.TestEvent, MicroKit.Test",
                    Payload = "{}",
                    Status = InboxMessageStatus.Received,
                    ReceivedAtUtc = Now.AddSeconds(-messageCount + i),
                };

                rowIds.Add(message.RowId);
                context.InboxMessages.Add(message);
            }
        }

        await context.SaveChangesAsync();
        return rowIds;
    }
}
