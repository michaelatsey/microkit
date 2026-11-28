using MicroKit.Messaging.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace MicroKit.Messaging.IntegrationTests.Stores;

/// <summary>
/// What is the EF outbox store's own, under SQLite: its mapping and indexes, the empty claim it returns, and
/// the order its dead-letter list keeps. The contract every store owes — the claim, its filters, settlement,
/// the operator's exit, retention — is the store conformance's (#135), run against this store on SQLite and
/// PostgreSQL by <c>MicroKit.Messaging.IntegrationTests.Conformance</c>.
/// </summary>
public sealed class EfOutboxStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    // Helper: isolated SQLite connection per test (ADR-MSG testing rule).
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

    private static EfOutboxStore<TestMessagingDbContext> Store(
        TestMessagingDbContext ctx, DateTimeOffset? now = null)
        => new(ctx, new FakeTimeProvider(now ?? Now));

    private static OutboxMessage BuildOutboxMessage(
        OutboxMessageStatus status = OutboxMessageStatus.Pending,
        DateTimeOffset? lockedUntilUtc = null,
        DateTimeOffset? nextRetryAtUtc = null,
        bool deadLettered = false,
        string? tenantId = "tenant-a",
        DateTimeOffset? occurredOnUtc = null,
        DateTimeOffset? createdAtUtc = null,
        DateTimeOffset? processedAtUtc = null,
        Guid? claimToken = null,
        string? endpoint = OutboxMessage.LocalEndpoint,
        string? contractName = null,
        string? source = null,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        return new OutboxMessage
        {
            Id = MessageId.New(),
            TenantId = tenantId,
            Endpoint = endpoint,
            ContractName = contractName,
            Source = source,
            Headers = headers,
            EventType = "MicroKit.Test.TestEvent, MicroKit.Test",
            Payload = "{}",
            Status = status,
            OccurredOnUtc = occurredOnUtc ?? Now,
            CreatedAtUtc = createdAtUtc ?? Now,
            CorrelationId = CorrelationId.New(),
            LockedUntilUtc = lockedUntilUtc,
            NextRetryAtUtc = nextRetryAtUtc,
            ProcessedAtUtc = processedAtUtc,
            DeadLettered = deadLettered,
            ClaimToken = claimToken,
        };
    }

    // ---------------------------------------------------------------------------
    // IOutboxWriter
    // ---------------------------------------------------------------------------

    // ---------------------------------------------------------------------------
    // ClaimBatchAsync — eligibility
    // ---------------------------------------------------------------------------

    [Fact]
    public Task ClaimBatchAsync_WhenNothingEligible_ReturnsEmptyClaim()
        => Task.Run(async () =>
        {
            var (conn, ctx) = CreateIsolatedDb();
            await using var _ = conn;
            await using var __ = ctx;

            var claim = await Store(ctx).ClaimBatchAsync(10, Lease, OutboxEndpoints.None, [], []);

            claim.Count.ShouldBe(0);
            claim.Token.ShouldBe(Guid.Empty);
        });

    // ---------------------------------------------------------------------------
    // ClaimBatchAsync — stamping and ordering
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Operator triage keeps the business timestamp, and the asymmetry with the claim is
    /// deliberate.
    /// </summary>
    /// <remarks>
    /// A dead-letter queue is read by someone asking when the fact happened, not where the row sat
    /// in a queue that is no longer running. Harmonising the two orders would break one purpose to
    /// serve the other.
    /// </remarks>
    [Fact]
    public Task GetDeadLetteredAsync_StillOrdersOnOccurredOnUtc()
        => Task.Run(async () =>
        {
            var (conn, ctx) = CreateIsolatedDb();
            await using var _ = conn;
            await using var __ = ctx;

            var earlierFact = BuildOutboxMessage(
                deadLettered: true, status: OutboxMessageStatus.Failed,
                createdAtUtc: Now.AddMinutes(-10), occurredOnUtc: Now.AddMinutes(-30));
            var laterFact = BuildOutboxMessage(
                deadLettered: true, status: OutboxMessageStatus.Failed,
                createdAtUtc: Now.AddMinutes(-30), occurredOnUtc: Now.AddMinutes(-10));

            ctx.OutboxMessages.AddRange(laterFact, earlierFact);
            await ctx.SaveChangesAsync();

            var rows = await Store(ctx).GetDeadLetteredAsync(10);

            rows.Select(m => m.Id).ShouldBe(
                [earlierFact.Id, laterFact.Id],
                "ordered on OccurredOnUtc; on CreatedAtUtc this would be the exact reverse");
        });

    // ---------------------------------------------------------------------------
    // ApplyOutcomesAsync — dispositions
    // ---------------------------------------------------------------------------

    // ---------------------------------------------------------------------------
    // The token guard — defect #1
    // ---------------------------------------------------------------------------

    // ---------------------------------------------------------------------------
    // IOutboxAdminStore
    // ---------------------------------------------------------------------------

    // ---------------------------------------------------------------------------
    // IOutboxRetentionStore
    // ---------------------------------------------------------------------------

    /// <summary>
    /// <c>OutboxProcessorOptions.MaxErrorMessageLength</c> documents itself as fitting the
    /// <c>ErrorMessage</c> column, but the two live in different packages with nothing linking
    /// them: the default is in Core, the column width in the EF Core configuration. Either can
    /// be changed alone, and truncation past the column would surface only as a failed
    /// settlement write in production — after a dispatch failure, which is already the worst
    /// moment to lose the batch.
    /// </summary>
    [Fact]
    public void DefaultErrorMessageLength_FitsTheMappedColumn()
    {
        var (conn, ctx) = CreateIsolatedDb();
        using var _ = conn;
        using var __ = ctx;

        var columnLength = ctx.Model
            .FindEntityType(typeof(OutboxMessage))!
            .FindProperty(nameof(OutboxMessage.ErrorMessage))!
            .GetMaxLength();

        columnLength.ShouldNotBeNull("an unbounded ErrorMessage column makes truncation pointless");
        new OutboxProcessorOptions().MaxErrorMessageLength.ShouldBeLessThanOrEqualTo(
            columnLength!.Value,
            "the truncation ceiling must fit the column it is truncating for");
        new InboxProcessorOptions().MaxErrorMessageLength.ShouldBeLessThanOrEqualTo(
            ctx.Model
                .FindEntityType(typeof(InboxMessage))!
                .FindProperty(nameof(InboxMessage.ErrorMessage))!
                .GetMaxLength()!.Value,
            "the inbox carries the same coupling");
    }

    // ---------------------------------------------------------------------------
    // Endpoint, contract name, and the removed replay key
    // ---------------------------------------------------------------------------

    private static Microsoft.EntityFrameworkCore.Metadata.IReadOnlyProperty Property(
        TestMessagingDbContext ctx, string name)
        => ctx.Model.FindEntityType(typeof(OutboxMessage))!.FindProperty(name)!;

    /// <summary>
    /// The routing column (#188 D7): a readable string, optional because a transport row is its
    /// null, and bounded.
    /// </summary>
    [Fact]
    public void Endpoint_IsMappedAsAnOptionalBoundedString()
    {
        var (conn, ctx) = CreateIsolatedDb();
        using var _ = conn;
        using var __ = ctx;

        var endpoint = Property(ctx, nameof(OutboxMessage.Endpoint));

        endpoint.ClrType.ShouldBe(typeof(string), "readable in a SQL console");
        endpoint.GetValueConverter().ShouldBeNull("stored as the string it is");
        endpoint.GetMaxLength().ShouldBe(64);
        endpoint.IsNullable.ShouldBeTrue("a transport row is the column's null");
        ctx.Model.FindEntityType(typeof(OutboxMessage))!.FindProperty("MessageKind")
            .ShouldBeNull("the column is removed (#188)");
    }

    /// <summary>
    /// The contract name is meaningful only for a transport row, and headers only when the
    /// publication has any, so both are optional — and their pairing with <c>Endpoint</c> is
    /// deliberately not enforced at this layer. The bus is the only writer that will ever set them,
    /// so the invariant belongs there.
    /// </summary>
    [Fact]
    public void ContractNameAndHeaders_AreOptional()
    {
        var (conn, ctx) = CreateIsolatedDb();
        using var _ = conn;
        using var __ = ctx;

        var contractName = Property(ctx, nameof(OutboxMessage.ContractName));
        contractName.IsNullable.ShouldBeTrue("a local message has no wire identity");
        contractName.GetMaxLength().ShouldBe(
            256,
            "a consumer's contract names are data this column truncates silently on a provider " +
            "that does not enforce width, so the bound is pinned rather than left to a comment");

        var headers = Property(ctx, nameof(OutboxMessage.Headers));
        headers.IsNullable.ShouldBeTrue("most publications carry no header of their own");
        headers.GetValueConverter().ShouldNotBeNull("a dictionary is stored as one JSON column");
    }

    /// <summary>
    /// The headers comparer is order-independent in its hash as in its equality: two equal
    /// dictionaries built in different orders must hash alike, or EF's snapshot contract breaks.
    /// </summary>
    [Fact]
    public void TheHeadersComparer_HashesEqualDictionariesAlike_WhateverTheirOrder()
    {
        var (conn, ctx) = CreateIsolatedDb();
        using var _ = conn;
        using var __ = ctx;
        var comparer = Property(ctx, nameof(OutboxMessage.Headers)).GetValueComparer().ShouldNotBeNull();

        IReadOnlyDictionary<string, string> one = new Dictionary<string, string> { ["a"] = "1", ["b"] = "2", ["c"] = "3" };
        IReadOnlyDictionary<string, string> other = new Dictionary<string, string> { ["c"] = "3", ["a"] = "1", ["b"] = "2" };

        comparer.Equals(one, other).ShouldBeTrue();
        comparer.GetHashCode(one).ShouldBe(comparer.GetHashCode(other));
    }

    /// <summary>
    /// The claim index sorts on <see cref="OutboxMessage.CreatedAtUtc"/>, matching the store's
    /// <c>OrderBy</c>.
    /// </summary>
    /// <remarks>
    /// A mismatch between the two costs no correctness and no test — the claim would still return
    /// the right rows — but every poll would sort them without an index. Nothing else in the suite
    /// would notice, which is why this reads the model rather than the behaviour.
    /// </remarks>
    [Fact]
    public void TheDispatchableIndex_SortsOnCreatedAtUtc()
    {
        var (conn, ctx) = CreateIsolatedDb();
        using var _ = conn;
        using var __ = ctx;

        var index = ctx.Model
            .FindEntityType(typeof(OutboxMessage))!
            .GetIndexes()
            .SingleOrDefault(i => i.GetDatabaseName() == "IX_OutboxMessages_Dispatchable");

        index.ShouldNotBeNull();
        index.Properties.Select(p => p.Name).ShouldBe(
            [
                nameof(OutboxMessage.DeadLettered),
                nameof(OutboxMessage.Status),
                nameof(OutboxMessage.NextRetryAtUtc),
                nameof(OutboxMessage.CreatedAtUtc),
            ],
            "the trailing column must be the claim's sort key, and the claim orders on the " +
            "staging time so a backdated event cannot jump the queue");
    }

    /// <summary>
    /// The end of an attempt's scope reports an unsaved row (4000) through a logging provider that throws, and the
    /// disposal still does not throw: an exception there would replace the handler's own as the attempt's outcome.
    /// </summary>
    [Fact]
    public Task Dispose_WhenTheLoggingProviderThrows_DoesNotThrow()
        => Task.Run(async () =>
        {
            var (conn, ctx) = CreateIsolatedDb();
            await using var _ = conn;
            await using var __ = ctx;
            var logger = new ThrowingStoreLogger();
            var store = new EfOutboxStore<TestMessagingDbContext>(ctx, new FakeTimeProvider(Now), logger);
            await store.AddAsync(BuildOutboxMessage());

            Should.NotThrow(store.Dispose);
            logger.Thrown.ShouldBe(1, "the control: the unsaved row was reported, and the provider threw");
        });

    /// <summary>
    /// The other end-of-scope report: a row discarded with the tracker (4001), through the same throwing provider —
    /// a handler that published and then threw — and the disposal still does not throw.
    /// </summary>
    [Fact]
    public Task Dispose_WhenTheLoggingProviderThrowsReportingADiscardedRow_DoesNotThrow()
        => Task.Run(async () =>
        {
            var (conn, ctx) = CreateIsolatedDb();
            await using var _ = conn;
            await using var __ = ctx;
            var logger = new ThrowingStoreLogger();
            var store = new EfOutboxStore<TestMessagingDbContext>(ctx, new FakeTimeProvider(Now), logger);
            await store.AddAsync(BuildOutboxMessage());
            ctx.ChangeTracker.Clear();

            Should.NotThrow(store.Dispose);
            logger.Thrown.ShouldBe(1, "the control: the discarded row was reported, and the provider threw");
        });

    private sealed class ThrowingStoreLogger : ILogger<EfOutboxStore<TestMessagingDbContext>>
    {
        public int Thrown { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Thrown++;
            throw new InvalidOperationException("the logging provider is down");
        }
    }

    /// <summary>
    /// A converter that maps but does not round-trip passes every metadata assertion above. Kept beside the
    /// store conformance, which reads null and empty headers alike: a local row's null headers read back null.
    /// </summary>
    [Fact]
    public Task BothEndpoints_RoundTripThroughTheDatabase()
        => Task.Run(async () =>
        {
            var (conn, ctx) = CreateIsolatedDb();
            await using var _ = conn;
            await using var __ = ctx;

            ctx.OutboxMessages.Add(BuildOutboxMessage());
            ctx.OutboxMessages.Add(BuildOutboxMessage(
                endpoint: null,
                contractName: "saasbtp.safety.constat-recorded.v1"));
            await ctx.SaveChangesAsync();

            await using var probe = SecondContext(conn);
            var rows = await probe.OutboxMessages.AsNoTracking().ToListAsync();

            var local = rows.Single(m => m.Endpoint == OutboxMessage.LocalEndpoint);
            local.ContractName.ShouldBeNull();
            local.Headers.ShouldBeNull();

            var contract = rows.Single(m => m.Endpoint == null);
            contract.ContractName.ShouldBe("saasbtp.safety.constat-recorded.v1");
        });

    /// <summary>
    /// The replay key is gone (#188 D5): the outbox table carries no unique index beside its
    /// primary key, so two contract rows of one contract from one delivery coexist.
    /// </summary>
    /// <remarks>
    /// Its job — keeping a redelivered handler's publications from duplicating — moved to the inbox
    /// guard, where those publications commit or roll back with the handler's inbox row.
    /// </remarks>
    [Fact]
    public void TheOutboxTable_HasNoUniqueIndexBesideItsKey()
    {
        var (conn, ctx) = CreateIsolatedDb();
        using var _ = conn;
        using var __ = ctx;

        var entity = ctx.Model.FindEntityType(typeof(OutboxMessage)).ShouldNotBeNull();
        entity.GetIndexes().Where(i => i.IsUnique).ShouldBeEmpty();
        entity.FindProperty("OriginMessageId").ShouldBeNull("the replay column is removed");
    }

}
