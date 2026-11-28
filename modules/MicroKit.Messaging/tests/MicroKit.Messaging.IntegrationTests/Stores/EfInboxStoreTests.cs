using Microsoft.Extensions.Time.Testing;

namespace MicroKit.Messaging.IntegrationTests.Stores;

/// <summary>
/// What is the EF inbox store's own, under SQLite: the exception types it raises, its refusal of a context
/// that already has a transaction, its untracked read, the pre-#188 <c>Received</c> state — still claimed once
/// due, never requeued, never deleted by retention — the requeued row's status, the structural lease-lost test,
/// and its indexes.
/// </summary>
/// <remarks>
/// The contract every store owes — the guard, the claim, its exclusions, settlement, the operator's exit,
/// retention, and the lease lost mid-attempt on PostgreSQL — is the store conformance's (#135), run against
/// this store by <c>MicroKit.Messaging.IntegrationTests.Conformance</c>.
/// </remarks>
public sealed class EfInboxStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    // Isolated SQLite connection per test (ADR-MSG testing rule).
    private static (SqliteConnection conn, TestMessagingDbContext ctx) CreateIsolatedDb()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        var ctx = new TestMessagingDbContext(
            new DbContextOptionsBuilder<TestMessagingDbContext>().UseSqlite(conn).Options);
        ctx.Database.EnsureCreated();
        return (conn, ctx);
    }

    private static TestMessagingDbContext SecondContext(SqliteConnection conn)
        => new(new DbContextOptionsBuilder<TestMessagingDbContext>().UseSqlite(conn).Options);

    private static EfInboxStore<TestMessagingDbContext> Store(
        TestMessagingDbContext ctx, DateTimeOffset? now = null)
        => new(ctx, new FakeTimeProvider(now ?? Now));

    private static InboxMessage BuildInboxMessage(
        MessageId? messageId = null,
        string consumerType = "MicroKit.Test.TestHandler, MicroKit.Test",
        InboxMessageStatus status = InboxMessageStatus.Received,
        DateTimeOffset? lockedUntilUtc = null,
        DateTimeOffset? nextRetryAtUtc = null,
        DateTimeOffset? receivedAtUtc = null,
        DateTimeOffset? occurredOnUtc = null,
        DateTimeOffset? processedAtUtc = null,
        bool deadLettered = false,
        Guid? claimToken = null,
        string? tenantId = "tenant-a")
    {
        return new InboxMessage
        {
            RowId = Guid.NewGuid(),
            MessageId = messageId ?? MessageId.New(),
            ConsumerType = consumerType,
            TenantId = tenantId,
            EventType = "MicroKit.Test.TestEvent, MicroKit.Test",
            Payload = "{}",
            Status = status,
            ReceivedAtUtc = receivedAtUtc ?? Now,
            OccurredOnUtc = occurredOnUtc ?? Now,
            ProcessedAtUtc = processedAtUtc,
            LockedUntilUtc = lockedUntilUtc,
            NextRetryAtUtc = nextRetryAtUtc,
            DeadLettered = deadLettered,
            ClaimToken = claimToken,
        };
    }

    // ---------------------------------------------------------------------------
    // The guard (#188 D6)
    // ---------------------------------------------------------------------------

    [Fact]
    public Task FindAsync_WhenPresent_ReadsItsStateWithoutTrackingIt()
        => Task.Run(async () =>
        {
            var (conn, ctx) = CreateIsolatedDb();
            await using var _ = conn;
            await using var __ = ctx;

            var message = BuildInboxMessage(status: InboxMessageStatus.Failed, deadLettered: true);
            await using (var seed = SecondContext(conn))
            {
                seed.InboxMessages.Add(message);
                await seed.SaveChangesAsync();
            }

            var state = await Store(ctx).FindAsync(new InboxMessageKey(message.MessageId, message.ConsumerType));

            state.ShouldBe(new InboxRowState(InboxMessageStatus.Failed, DeadLettered: true, message.RowId));
            ctx.ChangeTracker.Entries().ShouldBeEmpty("the answer comes from the database, never the tracker");
        });

    [Fact]
    public Task EnlistProcessedAsync_WhenAnotherDeliveryCommittedThePairFirst_FailsTheCommit()
        => Task.Run(async () =>
        {
            var (conn, ctx) = CreateIsolatedDb();
            await using var _ = conn;
            await using var __ = ctx;

            var first = BuildInboxMessage(status: InboxMessageStatus.Processed);
            await using (var other = SecondContext(conn))
            {
                other.InboxMessages.Add(first);
                await other.SaveChangesAsync();
            }

            var store = Store(ctx);
            await store.BeginAsync();
            await store.EnlistProcessedAsync(BuildInboxMessage(first.MessageId, first.ConsumerType, InboxMessageStatus.Processed));

            await Should.ThrowAsync<DbUpdateException>(async () => await store.CommitAsync());
        });

    [Fact]
    public Task BeginAsync_WhenTheContextAlreadyHasATransaction_Refuses()
        => Task.Run(async () =>
        {
            var (conn, ctx) = CreateIsolatedDb();
            await using var _ = conn;
            await using var __ = ctx;

            await using var handlerTransaction = await ctx.Database.BeginTransactionAsync();

            var ex = await Should.ThrowAsync<InvalidOperationException>(async () => await Store(ctx).BeginAsync());
            ex.Message.ShouldContain("must not begin a transaction");
        });

    [Fact]
    public Task TryInsertFailedAsync_WhenTheFailureIsNotTheGuard_Throws()
        => Task.Run(async () =>
        {
            // The row is not there afterwards, so whatever failed was not another delivery owning
            // the pair: absorbing it would lose the failure.
            var (conn, ctx) = CreateIsolatedDb();
            await using var _ = conn;
            await using var __ = ctx;

            var invalid = BuildInboxMessage(status: InboxMessageStatus.Failed);
            invalid.Payload = null!;

            await Should.ThrowAsync<DbUpdateException>(async () => await Store(ctx).TryInsertFailedAsync(invalid));
        });

    // ---------------------------------------------------------------------------
    // Claim
    // ---------------------------------------------------------------------------

    [Fact]
    public Task ClaimBatchAsync_StampsStatusLeaseAndToken()
        => Task.Run(async () =>
        {
            var (conn, ctx) = CreateIsolatedDb();
            await using var _ = conn;
            await using var __ = ctx;

            var message = BuildInboxMessage();
            ctx.InboxMessages.Add(message);
            await ctx.SaveChangesAsync();

            var claim = await Store(ctx).ClaimBatchAsync(10, Lease, InboxClaimExclusions.None);

            claim.Count.ShouldBe(1);
            claim.Token.ShouldNotBe(Guid.Empty);

            var row = await SecondContext(conn).InboxMessages.AsNoTracking().SingleAsync();
            row.Status.ShouldBe(InboxMessageStatus.Processing);
            row.ClaimToken.ShouldBe(claim.Token);
            row.LockedUntilUtc.ShouldBe(Now.Add(Lease));
        });

    /// <summary>
    /// Kept beside the store conformance, which seeds through the SPI only: a row in the
    /// <see cref="InboxMessageStatus.Received"/> state, which no path writes since #188, is claimed once due and
    /// not before.
    /// </summary>
    [Fact]
    public Task ClaimBatchAsync_ClaimsAReceivedRowOnceDue_AndNoUnprocessableOne()
        => Task.Run(async () =>
        {
            var (conn, ctx) = CreateIsolatedDb();
            await using var _ = conn;
            await using var __ = ctx;

            ctx.InboxMessages.AddRange(
                BuildInboxMessage(status: InboxMessageStatus.Processed, consumerType: "A"),
                BuildInboxMessage(deadLettered: true, status: InboxMessageStatus.Failed, consumerType: "B"),
                BuildInboxMessage(consumerType: "C", nextRetryAtUtc: Now.AddMinutes(5)),
                BuildInboxMessage(consumerType: "D"));
            await ctx.SaveChangesAsync();

            // The control: the due Received row is claimed, so the claim can match a Received row at all.
            var claim = await Store(ctx).ClaimBatchAsync(10, Lease, InboxClaimExclusions.None);
            claim.Messages.Select(m => m.ConsumerType).ShouldBe(["D"]);
        });

    // ---------------------------------------------------------------------------
    // Settlement — token guard
    // ---------------------------------------------------------------------------

    // ---------------------------------------------------------------------------
    // Staged settlement
    // ---------------------------------------------------------------------------

    [Fact]
    public Task IsLeaseLost_DiscriminatesStructurally()
        => Task.Run(async () =>
        {
            var (conn, ctx) = CreateIsolatedDb();
            await using var _ = conn;
            await using var __ = ctx;

            var store = Store(ctx);

            store.IsLeaseLost(new InvalidOperationException("domain conflict")).ShouldBeFalse();
            store.IsLeaseLost(new DbUpdateConcurrencyException("no entries")).ShouldBeFalse(
                "a domain concurrency conflict is legitimately transient and must keep its retry");
        });

    // ---------------------------------------------------------------------------
    // Admin and retention — the single-tenant null case the old signature never matched
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Kept beside the store conformance, which seeds through the SPI only: a row in the
    /// <see cref="InboxMessageStatus.Received"/> state, which no path writes since #188, is not requeued; and a
    /// requeued row is <see cref="InboxMessageStatus.Failed"/>, this store's choice — the conformance requires it
    /// claimable, not a status.
    /// </summary>
    [Fact]
    public Task RequeueAsync_ReturnsWhetherARowWasActuallyRequeued()
        => Task.Run(async () =>
        {
            var (conn, ctx) = CreateIsolatedDb();
            await using var _ = conn;
            await using var __ = ctx;

            var dead = BuildInboxMessage(
                consumerType: "A", deadLettered: true, status: InboxMessageStatus.Failed);
            var alive = BuildInboxMessage(consumerType: "B");
            ctx.InboxMessages.AddRange(dead, alive);
            await ctx.SaveChangesAsync();

            var store = Store(ctx);

            (await store.RequeueAsync(new InboxMessageKey(dead.MessageId, "A"))).ShouldBeTrue();
            (await store.RequeueAsync(new InboxMessageKey(alive.MessageId, "B"))).ShouldBeFalse(
                "zero rows means the message was not dead-lettered, which the operator must see");

            var row = await SecondContext(conn).InboxMessages.AsNoTracking()
                .SingleAsync(m => m.ConsumerType == "A");
            row.Status.ShouldBe(InboxMessageStatus.Failed, "requeued: due now, nothing counted");
            row.DeadLettered.ShouldBeFalse();
            row.RetryCount.ShouldBe(0);
            row.NextRetryAtUtc.ShouldBeNull();
        });

    /// <summary>
    /// Kept beside the store conformance, which seeds through the SPI only: an old row in the
    /// <see cref="InboxMessageStatus.Received"/> state, which no path writes since #188, is never deleted.
    /// </summary>
    [Fact]
    public Task DeleteProcessedAsync_NeverDeletesAnUnprocessedRow()
        => Task.Run(async () =>
        {
            // Deleting a row the inbox still needs is how retention reopens reprocessing.
            var (conn, ctx) = CreateIsolatedDb();
            await using var _ = conn;
            await using var __ = ctx;

            ctx.InboxMessages.AddRange(
                BuildInboxMessage(consumerType: "A", receivedAtUtc: Now.AddDays(-400)),
                BuildInboxMessage(consumerType: "B", status: InboxMessageStatus.Failed,
                    deadLettered: true, processedAtUtc: Now.AddDays(-400)));
            await ctx.SaveChangesAsync();

            (await Store(ctx).DeleteProcessedAsync(Now)).ShouldBe(0);
            (await SecondContext(conn).InboxMessages.AsNoTracking().CountAsync()).ShouldBe(2);
        });

    // ---------------------------------------------------------------------------
    // The two clocks
    // ---------------------------------------------------------------------------

    /// <summary>
    /// No index touches <see cref="InboxMessage.OccurredOnUtc"/>, and the claim index still sorts
    /// on <see cref="InboxMessage.ReceivedAtUtc"/>.
    /// </summary>
    /// <remarks>
    /// The store conformance's <c>InboxClaim_IsBoundedByTheBatchSize_AndTakesTheOldestByReceivedAtUtc</c> pins the
    /// <c>OrderBy</c>; this pins the schema, because the two
    /// fail differently. Adding the business clock to <c>IX_InboxMessages_Processable</c> costs no
    /// correctness and breaks no test — it just makes the column look like a legitimate sort key to
    /// whoever reads the schema next, which is how the outbox acquired the defect in the first
    /// place.
    /// </remarks>
    [Fact]
    public void NoIndexTouchesOccurredOnUtc_AndTheClaimIndexSortsOnReceivedAtUtc()
    {
        var (conn, ctx) = CreateIsolatedDb();
        using var _ = conn;
        using var __ = ctx;

        var entity = ctx.Model.FindEntityType(typeof(InboxMessage))!;

        entity.FindProperty(nameof(InboxMessage.OccurredOnUtc)).ShouldNotBeNull(
            "control assertion: a misspelled name would make the emptiness assertion below vacuous");

        entity.GetIndexes()
            .Where(i => i.Properties.Any(pr => pr.Name == nameof(InboxMessage.OccurredOnUtc)))
            .ShouldBeEmpty(
                "OccurredOnUtc is caller-supplied business time and read-only here — indexing it " +
                "is the first step toward ordering on it");

        var processable = entity.GetIndexes()
            .SingleOrDefault(i => i.GetDatabaseName() == "IX_InboxMessages_Processable");

        processable.ShouldNotBeNull();
        processable.Properties.Select(pr => pr.Name).ShouldBe(
            [
                nameof(InboxMessage.DeadLettered),
                nameof(InboxMessage.Status),
                nameof(InboxMessage.NextRetryAtUtc),
                nameof(InboxMessage.ReceivedAtUtc),
            ],
            "the trailing column must be the claim's sort key — the receipt clock, not the " +
            "business one");
    }
}
