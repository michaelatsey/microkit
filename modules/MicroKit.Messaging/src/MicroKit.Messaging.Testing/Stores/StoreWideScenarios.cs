namespace MicroKit.Messaging.Testing;

/// <summary>The obligations of a store as a whole: disposal, the commit signal, partitioned instances.</summary>
internal static class StoreWideScenarios
{
    public static IEnumerable<ConformanceScenario<IMessageStoreFixture>> All()
    {
        yield return StoreScenario.Create(
            "Stores_AScopeDisposedSynchronously_DoesNotThrow",
            "A scope that used every store service — enlisted and committed, claimed and settled, began an attempt — disposes synchronously without throwing: a scoped store that implements IAsyncDisposable also implements IDisposable.",
            DisposedSynchronouslyAsync);
        yield return StoreScenario.Create(
            "CommitSignal_IsCalledOnlyOnceTheRowsAreReadableFromAnotherScope",
            "IOutboxCommitSignal.Committed is called for the store once the scope's enlisted rows are readable from another scope, and never before.",
            CommitSignalAsync);
        yield return StoreScenario.Create(
            "PartitionedStore_RowsWrittenInAnInstancesScope_AreClaimedFromThatInstanceOnly",
            "In a partitioned store, rows written in a scope prepared for instance I are held by I: claimed from I, never from J.",
            PartitionedAsync,
            StoreCapabilities.PartitionedStore);
    }

    private static async Task DisposedSynchronouslyAsync(StoreRun run, CancellationToken ct)
    {
        var row = StoreRun.TransportRow("A", run.Now.AddSeconds(-1));
        var failed = StoreRun.FailedRow("MicroKit.Conformance.ConsumerX, MicroKit.Conformance", "A", run.Now.AddSeconds(-1));
        var scope = run.Host.Services.CreateScope();
        try
        {
            var sp = scope.ServiceProvider;
            await sp.GetRequiredKeyedService<IOutboxWriter>(run.Store).AddAsync(row, ct).ConfigureAwait(false);
            await run.Host.CommitAsync(sp, ct).ConfigureAwait(false);
            var outbox = sp.GetRequiredKeyedService<IOutboxProcessorStore>(run.Store);
            var claim = await outbox.ClaimBatchAsync(10, StoreRun.Lease, OutboxEndpoints.None, [], [], ct).ConfigureAwait(false);
            await outbox.ApplyOutcomesAsync(claim.Token, [.. claim.Messages.Select(static m => OutboxOutcome.Published(m.Id))], ct).ConfigureAwait(false);
            _ = await sp.GetRequiredKeyedService<IOutboxAdminStore>(run.Store).GetDeadLetteredAsync(10, null, ct).ConfigureAwait(false);
            _ = await sp.GetRequiredKeyedService<IOutboxRetentionStore>(run.Store).DeleteProcessedAsync(run.Now.AddYears(-1), null, ct).ConfigureAwait(false);

            var guard = sp.GetRequiredKeyedService<IInboxGuardStore>(run.Store);
            _ = await guard.TryInsertFailedAsync(failed, ct).ConfigureAwait(false);
            var inbox = sp.GetRequiredKeyedService<IInboxProcessorStore>(run.Store);
            var inboxClaim = await inbox.ClaimBatchAsync(10, StoreRun.Lease, InboxClaimExclusions.None, ct).ConfigureAwait(false);
            await inbox.ApplyOutcomesAsync(inboxClaim.Token, [.. inboxClaim.Messages.Select(static m => InboxOutcome.Released(new InboxMessageKey(m.MessageId, m.ConsumerType)))], ct).ConfigureAwait(false);
            _ = await sp.GetRequiredKeyedService<IInboxAdminStore>(run.Store).GetDeadLetteredAsync(10, null, ct).ConfigureAwait(false);
            _ = await sp.GetRequiredKeyedService<IInboxRetentionStore>(run.Store).DeleteProcessedAsync(run.Now.AddYears(-1), null, ct).ConfigureAwait(false);
        }
        finally
        {
            Dispose(run, scope, "the scope that used every store service");
        }

        // An attempt abandoned mid-way, its scope disposed synchronously: no throw, and nothing it enlisted written.
        var abandoned = StoreRun.FailedRow("MicroKit.Conformance.ConsumerY, MicroKit.Conformance", "A", run.Now);
        abandoned.Status = InboxMessageStatus.Processed;
        var outer = run.Host.Services.CreateAsyncScope();
        await using (outer.ConfigureAwait(false))
        {
            await run.Keyed<IInboxGuardStore>(outer).ExecuteAsync(
                (run, abandoned),
                static async (s, token) =>
                {
                    var attempt = s.run.Host.Services.CreateScope();
                    try
                    {
                        var guard = attempt.ServiceProvider.GetRequiredKeyedService<IInboxGuardStore>(s.run.Store);
                        await guard.BeginAsync(token).ConfigureAwait(false);
                        await guard.EnlistProcessedAsync(s.abandoned, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        Dispose(s.run, attempt, "the scope of an attempt begun and never committed");
                    }

                    return true;
                },
                static (_, _) => ValueTask.FromResult(false),
                true,
                ct).ConfigureAwait(false);
        }

        var rows = await run.InboxRowsAsync(ct: ct).ConfigureAwait(false);
        run.Expect(!rows.ContainsKey(abandoned.RowId), "nothing the abandoned attempt enlisted written", "its row is in the store");
    }

    private static void Dispose(StoreRun run, IServiceScope scope, string which)
    {
        try
        {
            scope.Dispose();
        }
        catch (Exception ex) when (ex is not ConformanceException)
        {
            throw run.Fail($"{which} disposes synchronously", $"{ex.GetType().Name}: {ex.Message}", ex);
        }
    }

    private static async Task CommitSignalAsync(StoreRun run, CancellationToken ct)
    {
        var host = run.Host;
        run.Context.Signals.Arm(token => host.ReadOutboxAsync(null, token));
        var row = StoreRun.TransportRow("A", run.Now.AddSeconds(-1));

        int callsBeforeCommit;
        var scope = run.Host.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            await run.Keyed<IOutboxWriter>(scope).AddAsync(row, ct).ConfigureAwait(false);
            callsBeforeCommit = run.Context.Signals.Calls.Count;
            await run.Host.CommitAsync(scope.ServiceProvider, ct).ConfigureAwait(false);
        }

        var calls = run.Context.Signals.Calls;
        run.Expect(callsBeforeCommit == 0, "no call before the rows are committed", $"{callsBeforeCommit} call(s) at enlistment");
        run.Expect(calls.Count > 0, $"Committed called for store '{run.Store}'", "never called: a host that registers the suite's services (MessageStoreTestContext.AddSuiteServices) must get its call");
        foreach (var call in calls)
        {
            run.Expect(call.Store == run.Store, $"a call naming store '{run.Store}'", $"a call naming '{call.Store}'");
            run.Expect(call.ReadFailure is null, "another scope's read during the call succeeds", call.ReadFailure ?? string.Empty);
            run.Expect(call.Readable!.Contains(row.Id), $"row {row.Id} readable from another scope when Committed is called", $"[{string.Join(", ", call.Readable!)}] readable");
        }
    }

    private static async Task PartitionedAsync(StoreRun run, CancellationToken ct)
    {
        var i = run.Context.Instances[0];
        var j = run.Context.Instances[1];
        var outboxOfI = StoreRun.TransportRow("A", run.Now.AddSeconds(-2));
        var outboxOfJ = StoreRun.TransportRow("A", run.Now.AddSeconds(-1));
        var inboxOfI = StoreRun.FailedRow("MicroKit.Conformance.ConsumerX, MicroKit.Conformance", "A", run.Now.AddSeconds(-2));
        var inboxOfJ = StoreRun.FailedRow("MicroKit.Conformance.ConsumerX, MicroKit.Conformance", "A", run.Now.AddSeconds(-1));
        await run.EnlistAsync([outboxOfI], i, ct: ct).ConfigureAwait(false);
        await run.EnlistAsync([outboxOfJ], j, ct: ct).ConfigureAwait(false);
        await run.InsertFailedAsync([inboxOfI], i, ct: ct).ConfigureAwait(false);
        await run.InsertFailedAsync([inboxOfJ], j, ct: ct).ConfigureAwait(false);

        foreach (var (instance, outbox, inbox) in new[] { (i, outboxOfI, inboxOfI), (j, outboxOfJ, inboxOfJ) })
        {
            run.ExpectSame([outbox.Id], (await run.OutboxRowsAsync(instance, ct: ct).ConfigureAwait(false)).Keys, $"instance {instance}'s outbox rows");
            run.ExpectSame([inbox.RowId], (await run.InboxRowsAsync(instance, ct: ct).ConfigureAwait(false)).Keys, $"instance {instance}'s inbox rows");
            var outboxClaim = await run.ClaimOutboxAsync(10, instance: instance, ct: ct).ConfigureAwait(false);
            run.ExpectSame([outbox.Id], outboxClaim.Messages.Select(static m => m.Id), $"the outbox claim from instance {instance}");
            var inboxClaim = await run.ClaimInboxAsync(10, InboxClaimExclusions.None, instance, ct: ct).ConfigureAwait(false);
            run.ExpectSame([inbox.RowId], inboxClaim.Messages.Select(static m => m.RowId), $"the inbox claim from instance {instance}");
        }
    }
}
