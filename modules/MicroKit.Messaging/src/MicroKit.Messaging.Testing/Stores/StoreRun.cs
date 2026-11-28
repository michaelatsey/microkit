namespace MicroKit.Messaging.Testing;

/// <summary>
/// One store scenario's run: the host, the clock, and the operations a scenario performs, each through the
/// public SPI in a scope of its own.
/// </summary>
internal sealed class StoreRun : IAsyncDisposable
{
    /// <summary>The instant every run starts at, so failures read the same from run to run.</summary>
    internal static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    internal static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    private readonly ConformanceScenario<IMessageStoreFixture> _scenario;

    private StoreRun(
        ConformanceScenario<IMessageStoreFixture> scenario, MessageStoreTestContext context, IMessageStoreTestHost host)
    {
        _scenario = scenario;
        Context = context;
        Host = host;
    }

    public MessageStoreTestContext Context { get; }

    public IMessageStoreTestHost Host { get; }

    public FakeTimeProvider Time => Context.Time;

    public DateTimeOffset Now => Time.GetUtcNow();

    public MessageStoreKey Store => Host.Store;

    public static async Task RunAsync(
        IMessageStoreFixture fixture,
        ConformanceVariant variant,
        ConformanceScenario<IMessageStoreFixture> scenario,
        bool partitioned,
        Func<StoreRun, CancellationToken, Task> body,
        CancellationToken ct = default)
    {
        IReadOnlyList<MessageStoreInstance> instances = partitioned
            ? [new MessageStoreInstance("conformance-i"), new MessageStoreInstance("conformance-j")]
            : [];
        var context = new MessageStoreTestContext(variant, new FakeTimeProvider(Start), instances);
        var host = await fixture.CreateHostAsync(context, ct).ConfigureAwait(false);
        var run = new StoreRun(scenario, context, host);
        await using (run.ConfigureAwait(false))
        {
            await body(run, ct).ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync() => Host.DisposeAsync();

    // ---------- failures ----------

    public ConformanceException Fail(string expected, string observed, Exception? inner = null)
        => _scenario.Failure(expected, observed, inner);

    public void Expect(bool holds, string expected, string observed)
    {
        if (!holds)
        {
            throw Fail(expected, observed);
        }
    }

    public void ExpectSame<T>(IEnumerable<T> expected, IEnumerable<T> observed, string what)
    {
        var e = expected.Select(static x => x?.ToString() ?? "<null>").Order(StringComparer.Ordinal).ToList();
        var o = observed.Select(static x => x?.ToString() ?? "<null>").Order(StringComparer.Ordinal).ToList();
        if (!e.SequenceEqual(o, StringComparer.Ordinal))
        {
            throw Fail($"{what}: [{string.Join(", ", e)}]", $"[{string.Join(", ", o)}]");
        }
    }

    // ---------- scopes ----------

    /// <summary>A scope of the host; for a partitioned store, prepared for <paramref name="instance"/> first.</summary>
    public async Task<AsyncServiceScope> ScopeAsync(MessageStoreInstance? instance, CancellationToken ct = default)
    {
        var scope = Host.Services.CreateAsyncScope();
        if (instance is not null)
        {
            try
            {
                // As the engine does: the instance initializer prepares the scope before anything else is resolved.
                var initializer = scope.ServiceProvider.GetRequiredKeyedService<IMessageStoreInstanceInitializer>(Store);
                await initializer.InitializeAsync(instance, scope.ServiceProvider, ct).ConfigureAwait(false);
            }
            catch
            {
                await scope.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        return scope;
    }

    public T Keyed<T>(AsyncServiceScope scope)
        where T : notnull
        => scope.ServiceProvider.GetRequiredKeyedService<T>(Store);

    // ---------- outbox ----------

    /// <summary>Enlists <paramref name="rows"/> in one scope and commits them.</summary>
    public async Task EnlistAsync(IReadOnlyList<OutboxMessage> rows, MessageStoreInstance? instance = null, CancellationToken ct = default)
    {
        var scope = await ScopeAsync(instance, ct).ConfigureAwait(false);
        await using (scope.ConfigureAwait(false))
        {
            await Keyed<IOutboxWriter>(scope).AddBatchAsync(rows, ct).ConfigureAwait(false);
            await Host.CommitAsync(scope.ServiceProvider, ct).ConfigureAwait(false);
        }
    }

    public async Task<OutboxClaim> ClaimOutboxAsync(
        int batchSize,
        OutboxEndpoints excluded = OutboxEndpoints.None,
        IReadOnlyList<string>? transportTenants = null,
        IReadOnlyList<string>? localTenants = null,
        MessageStoreInstance? instance = null,
        CancellationToken ct = default)
    {
        var scope = await ScopeAsync(instance, ct).ConfigureAwait(false);
        await using (scope.ConfigureAwait(false))
        {
            return await Keyed<IOutboxProcessorStore>(scope)
                .ClaimBatchAsync(batchSize, Lease, excluded, transportTenants ?? [], localTenants ?? [], ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Claims, then settles each claimed row with <paramref name="settle"/>, in one scope, as a batch does.</summary>
    public async Task<(OutboxClaim Claim, int Written)> ClaimAndSettleOutboxAsync(
        int batchSize,
        Func<OutboxMessage, OutboxOutcome> settle,
        OutboxEndpoints excluded = OutboxEndpoints.None,
        IReadOnlyList<string>? transportTenants = null,
        IReadOnlyList<string>? localTenants = null,
        MessageStoreInstance? instance = null,
        CancellationToken ct = default)
    {
        var scope = await ScopeAsync(instance, ct).ConfigureAwait(false);
        await using (scope.ConfigureAwait(false))
        {
            var store = Keyed<IOutboxProcessorStore>(scope);
            var claim = await store
                .ClaimBatchAsync(batchSize, Lease, excluded, transportTenants ?? [], localTenants ?? [], ct)
                .ConfigureAwait(false);
            if (claim.Count == 0)
            {
                return (claim, 0);
            }

            var outcomes = claim.Messages.Select(settle).ToList();
            var written = await store.ApplyOutcomesAsync(claim.Token, outcomes, ct).ConfigureAwait(false);
            return (claim, written);
        }
    }

    /// <summary>Enlists one row, claims it alone and settles it with <paramref name="settle"/>: a row in a later state.</summary>
    public async Task SeedSettledOutboxAsync(OutboxMessage row, Func<OutboxMessage, OutboxOutcome> settle, CancellationToken ct = default)
    {
        await EnlistAsync([row], ct: ct).ConfigureAwait(false);
        var (claim, written) = await ClaimAndSettleOutboxAsync(100, settle, ct: ct).ConfigureAwait(false);
        Expect(
            claim.Count == 1 && claim.Messages[0].Id == row.Id && written == 1,
            $"seeding: a claim returns the one claimable row {row.Id} and its settlement writes it",
            $"claimed [{string.Join(", ", claim.Messages.Select(static m => m.Id))}], wrote {written}");
    }

    public async Task<Dictionary<MessageId, OutboxMessage>> OutboxRowsAsync(MessageStoreInstance? instance = null, CancellationToken ct = default)
        => (await Host.ReadOutboxAsync(instance, ct).ConfigureAwait(false)).ToDictionary(static r => r.Id);

    // ---------- inbox ----------

    /// <summary>Inserts failed rows through the guard, each committed alone, in one scope.</summary>
    public async Task InsertFailedAsync(IReadOnlyList<InboxMessage> rows, MessageStoreInstance? instance = null, CancellationToken ct = default)
    {
        var scope = await ScopeAsync(instance, ct).ConfigureAwait(false);
        await using (scope.ConfigureAwait(false))
        {
            var guard = Keyed<IInboxGuardStore>(scope);
            foreach (var row in rows)
            {
                var inserted = await guard.TryInsertFailedAsync(row, ct).ConfigureAwait(false);
                Expect(inserted, $"seeding: the failed row of ({row.MessageId}, {row.ConsumerType}) is inserted", "TryInsertFailedAsync returned false");
            }
        }
    }

    /// <summary>Commits <paramref name="row"/>, already processed, as a new delivery's attempt does.</summary>
    public async Task CommitProcessedAsync(InboxMessage row, Func<AsyncServiceScope, CancellationToken, Task>? work = null, CancellationToken ct = default)
    {
        var outer = Host.Services.CreateAsyncScope();
        await using (outer.ConfigureAwait(false))
        {
            await Keyed<IInboxGuardStore>(outer).ExecuteAsync(
                (run: this, row, work),
                static async (s, token) =>
                {
                    var attempt = s.run.Host.Services.CreateAsyncScope();
                    await using (attempt.ConfigureAwait(false))
                    {
                        var guard = s.run.Keyed<IInboxGuardStore>(attempt);
                        await guard.BeginAsync(token).ConfigureAwait(false);
                        await guard.EnlistProcessedAsync(s.row, token).ConfigureAwait(false);
                        if (s.work is not null)
                        {
                            await s.work(attempt, token).ConfigureAwait(false);
                        }

                        await guard.CommitAsync(token).ConfigureAwait(false);
                        return true;
                    }
                },
                static (_, _) => ValueTask.FromResult(false),
                verifiedResult: true,
                ct).ConfigureAwait(false);
        }
    }

    public async Task<InboxClaim> ClaimInboxAsync(int batchSize, InboxClaimExclusions excluded, MessageStoreInstance? instance = null, CancellationToken ct = default)
    {
        var scope = await ScopeAsync(instance, ct).ConfigureAwait(false);
        await using (scope.ConfigureAwait(false))
        {
            return await Keyed<IInboxProcessorStore>(scope).ClaimBatchAsync(batchSize, Lease, excluded, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Claims, then settles each claimed row, in one scope: an inbox settlement runs on the store that claimed.</summary>
    public async Task<(InboxClaim Claim, int Written)> ClaimAndSettleInboxAsync(
        int batchSize, InboxClaimExclusions excluded, Func<InboxMessage, InboxOutcome> settle, MessageStoreInstance? instance = null, CancellationToken ct = default)
    {
        var scope = await ScopeAsync(instance, ct).ConfigureAwait(false);
        await using (scope.ConfigureAwait(false))
        {
            var store = Keyed<IInboxProcessorStore>(scope);
            var claim = await store.ClaimBatchAsync(batchSize, Lease, excluded, ct).ConfigureAwait(false);
            if (claim.Count == 0)
            {
                return (claim, 0);
            }

            var written = await store.ApplyOutcomesAsync(claim.Token, claim.Messages.Select(settle).ToList(), ct).ConfigureAwait(false);
            return (claim, written);
        }
    }

    public async Task<Dictionary<Guid, InboxMessage>> InboxRowsAsync(MessageStoreInstance? instance = null, CancellationToken ct = default)
        => (await Host.ReadInboxAsync(instance, ct).ConfigureAwait(false)).ToDictionary(static r => r.RowId);

    // ---------- concurrency ----------

    /// <summary>
    /// A store call made during a race. Whatever the provider throws is the failure of the obligation the race
    /// proves — a deadlock between overlapping claims, say — reported as such with the provider's exception
    /// inside; a cancellation of <paramref name="ct"/>, the run's own, is not.
    /// </summary>
    public async Task<T> RacingAsync<T>(string call, Func<Task<T>> operation, CancellationToken ct = default)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not ConformanceException)
        {
            throw Fail($"{call} completes while the other claims run", $"{ex.GetType().Name}: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Runs <paramref name="count"/> operations, each on a thread of its own, released together: the gate opens
    /// once every one has reached it. Every operation is awaited, whatever any of them does.
    /// </summary>
    /// <remarks>An operation only runs its call: what it calls is resolved before, in a scope its caller disposes.</remarks>
    public static async Task<T[]> RaceAsync<T>(int count, Func<int, Task<T>> operation, CancellationToken ct = default)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        var racers = new Task<T>[count];
        for (var i = 0; i < count; i++)
        {
            var index = i;
            racers[i] = Task.Run(async () =>
            {
                if (Interlocked.Increment(ref arrived) == count)
                {
                    waiting.TrySetResult();
                }

                await gate.Task.ConfigureAwait(false);
                return await operation(index).ConfigureAwait(false);
            });
        }

        try
        {
            await waiting.Task.WaitAsync(ct).ConfigureAwait(false);
            gate.TrySetResult();
        }
        catch
        {
            // Cancelled before every racer arrived: none runs its call, and each is awaited before the run unwinds.
            gate.TrySetCanceled(ct);
            await Task.WhenAll(racers).ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).ConfigureAwait(false);
            throw;
        }

        return await Task.WhenAll(racers).ConfigureAwait(false);
    }

    /// <summary>
    /// One scope per racer, its store resolved before the race starts; <paramref name="operation"/> raced on each,
    /// and every scope disposed afterwards, whatever happened.
    /// </summary>
    public async Task<T[]> RaceInScopesAsync<TStore, T>(int count, Func<TStore, Task<T>> operation, CancellationToken ct = default)
        where TStore : notnull
    {
        var scopes = new List<AsyncServiceScope>(count);
        try
        {
            var stores = new TStore[count];
            for (var i = 0; i < count; i++)
            {
                var scope = Host.Services.CreateAsyncScope();
                scopes.Add(scope);
                stores[i] = Keyed<TStore>(scope);
            }

            return await RaceAsync(count, i => operation(stores[i]), ct).ConfigureAwait(false);
        }
        finally
        {
            foreach (var scope in scopes)
            {
                await scope.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    // ---------- rows ----------

    public const string ContractName = "microkit.conformance.message.v1";
    public const string Source = "microkit.conformance";
    public const string EventType = "MicroKit.Messaging.Testing.ConformanceMessage, MicroKit.Messaging.Testing";

    /// <summary>A transport row (no endpoint) of <paramref name="tenant"/>, created at <paramref name="created"/>.</summary>
    public static OutboxMessage TransportRow(string? tenant, DateTimeOffset created) => new()
    {
        Id = MessageId.New(),
        TenantId = tenant,
        Endpoint = null,
        ContractName = ContractName,
        Source = Source,
        EventType = EventType,
        Payload = "{}",
        Status = OutboxMessageStatus.Pending,
        CreatedAtUtc = created,
        OccurredOnUtc = created,
        CorrelationId = CorrelationId.New(),
    };

    /// <summary>A row of <paramref name="endpoint"/> (the local endpoint, or one no dispatcher routes).</summary>
    public static OutboxMessage EndpointRow(string endpoint, string? tenant, DateTimeOffset created) => new()
    {
        Id = MessageId.New(),
        TenantId = tenant,
        Endpoint = endpoint,
        EventType = EventType,
        Payload = "{}",
        Status = OutboxMessageStatus.Pending,
        CreatedAtUtc = created,
        OccurredOnUtc = created,
        CorrelationId = CorrelationId.New(),
    };

    /// <summary>An inbox row of (<paramref name="messageId"/>, <paramref name="consumer"/>), failed and due.</summary>
    public static InboxMessage FailedRow(
        string consumer, string? tenant, DateTimeOffset received, MessageId? messageId = null) => new()
    {
        RowId = Guid.NewGuid(),
        MessageId = messageId ?? MessageId.New(),
        ConsumerType = consumer,
        TenantId = tenant,
        EventType = EventType,
        Payload = "{}",
        Source = Source,
        Status = InboxMessageStatus.Failed,
        RetryCount = 1,
        ReceivedAtUtc = received,
        OccurredOnUtc = received,
    };

    /// <summary>The (status, next attempt, claim token, lease, retry count) of a row: what "not written" compares.</summary>
    public static string Fingerprint(OutboxMessage r)
        => $"{r.Status}|{r.NextRetryAtUtc:O}|{r.ClaimToken}|{r.LockedUntilUtc:O}|{r.RetryCount}|{r.DeadLettered}|{r.ErrorMessage}";

    /// <summary>The same fingerprint for an inbox row.</summary>
    public static string Fingerprint(InboxMessage r)
        => $"{r.Status}|{r.NextRetryAtUtc:O}|{r.ClaimToken}|{r.LockedUntilUtc:O}|{r.RetryCount}|{r.DeadLettered}|{r.ErrorMessage}";
}
