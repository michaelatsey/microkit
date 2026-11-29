namespace MicroKit.Messaging.Testing;

/// <summary>The inbox half of the store conformance: the guard, the claim, its exclusions, settlement, admin, retention.</summary>
internal static class InboxScenarios
{
    private const string X = "MicroKit.Conformance.ConsumerX, MicroKit.Conformance";
    private const string Y = "MicroKit.Conformance.ConsumerY, MicroKit.Conformance";

    public static IEnumerable<ConformanceScenario<IMessageStoreFixture>> All()
    {
        yield return StoreScenario.Create(
            "InboxGuard_FindReadsTheRowStateFromTheStore",
            "FindAsync returns null when no row of the (message, consumer) pair exists, and otherwise the state the store holds: status, dead-lettered flag and row id.",
            FindAsync);
        yield return StoreScenario.Create(
            "InboxGuard_AnEnlistedRowIsWrittenOnlyByTheCommit",
            "EnlistProcessedAsync writes nothing: the row becomes readable, Processed, only once the attempt commits.",
            EnlistedOnlyByCommitAsync);
        yield return StoreScenario.Create(
            "InboxGuard_OneRowPerMessageAndConsumer_ASecondCommitOfThePairFails",
            "The store holds one row per (MessageId, ConsumerType): a second attempt committing the same pair fails, and the first row stands.",
            OneRowPerPairAsync);
        yield return StoreScenario.Create(
            "InboxGuard_InsertingAFailedRowOverAnExistingOne_ReportsIt_AndLeavesTheStoreUsable",
            "TryInsertFailedAsync returns false, writing nothing, when a row of the pair exists, and the same store instance keeps inserting rows of other pairs.",
            InsertFailedAsync);
        yield return StoreScenario.Create(
            "InboxGuard_MarkingAClaimedRowWithAStaleToken_ReportsFalse",
            "MarkClaimedProcessedAsync returns false when the row does not carry the claim token it is given, and writes nothing.",
            StaleMarkAsync);
        yield return StoreScenario.Create(
            "InboxGuard_ARetrysMarkAndItsWorkCommitTogether",
            "A retry's mark and the work enlisted in its scope commit together, in the attempt's transaction, and neither is readable before.",
            MarkCommitsWithWorkAsync);
        yield return StoreScenario.Create(
            "InboxGuard_ARetryWhoseLeaseExpiredMidAttempt_RollsBackEntirely_AndTheWinnerStands",
            "When a retry's claim is lost while its attempt is open, the attempt's commit fails as a lost lease (IsLeaseLost), none of its work is written, and the claim that took the row over stands.",
            LeaseLostMidAttemptAsync,
            StoreCapabilities.ConcurrentWriteTransactions);
        yield return StoreScenario.Create(
            "InboxSettlement_AReleaseAfterACommittedRetry_WritesNothing",
            "A committed retry clears the claim token, so a settlement issued afterwards under that token writes nothing and the row stays Processed.",
            ReleaseAfterCommitAsync);
        yield return StoreScenario.Create(
            "InboxClaim_ClaimsOnlyProcessableRows",
            "A claim returns failed rows whose next attempt has come, and never a not-yet-due, dead-lettered, processed or leased row.",
            ClaimsOnlyProcessableAsync);
        yield return StoreScenario.Create(
            "InboxClaim_StampsStatusLeaseAndToken",
            "Every row a claim returns is Processing, carries the claim's token and a lease ending at now plus the lease duration, in the store as in the result.",
            StampsAsync);
        yield return StoreScenario.Create(
            "InboxClaim_IsBoundedByTheBatchSize_AndTakesTheOldestByReceivedAtUtc",
            "A claim over a fanned-out queue returns at most batchSize rows, the oldest by ReceivedAtUtc first, never ordered by OccurredOnUtc.",
            BoundedAndOldestAsync);
        yield return StoreScenario.Create(
            "InboxClaim_AnExpiredLeaseIsReclaimed_ALiveOneIsNot",
            "A claimed row is not claimed again while its lease runs, and is reclaimed under a new token once it has expired.",
            LeaseAsync);
        yield return StoreScenario.Create(
            "InboxClaim_ConcurrentClaimsOverAFannedOutQueue_AreDisjointAndBounded",
            "Claims running in parallel over rows sharing message ids never return the same row twice, never exceed their batch size, and together return every row.",
            ConcurrentAsync);
        yield return StoreScenario.Create(
            "InboxClaim_OneRowRacedByManyClaims_IsWonExactlyOnce",
            "When many claims race for one row, exactly one of them returns it.",
            RaceAsync);
        yield return StoreScenario.Create(
            "InboxClaim_AListedPair_IsNeitherClaimedNorWritten_AndTheSameTenantOfAnotherConsumerIsClaimed",
            "The rows of a listed (consumer, tenant) pair are neither claimed nor written — status, next attempt, token, lease and retry count unchanged — matched exactly, every listed pair's, and the same tenant's rows of another consumer are claimed.",
            ListedPairAsync);
        yield return StoreScenario.Create(
            "InboxClaim_AListedConsumer_LeavesOutOnlyItsRowsWithATenant",
            "A listed consumer leaves out only its rows that have a tenant, matched exactly, together with any listed pair's; its rows with no tenant are claimed.",
            ListedConsumerAsync);
        yield return StoreScenario.Create(
            "InboxClaim_ARowWithNoTenantIsNeverLeftOut_AndAnEmptyTenantIdIsATenant",
            "A row whose TenantId is null is never left out, whatever the provider's or the host's null semantics; an empty tenant id is a tenant, not the absence of one.",
            NullAndEmptyTenantAsync);
        yield return StoreScenario.Create(
            "InboxClaim_NoExclusions_ClaimsExactlyWhatTheUnfilteredClaimClaims",
            "InboxClaimExclusions.None, like any empty exclusion, leaves nothing out: the claim returns every processable row.",
            NoExclusionsAsync);
        yield return StoreScenario.Create(
            "InboxSettlement_WritesEveryOutcomeKind",
            "ApplyOutcomesAsync settles every outcome kind as the SPI defines it — Processed, Retry, DeadLetter, Released — writes only the rows it is given, and returns the rows it wrote.",
            EveryOutcomeAsync);
        yield return StoreScenario.Create(
            "InboxSettlement_WithAStaleToken_WritesNothing",
            "A settlement under a claim token the row no longer carries writes nothing and counts nothing.",
            StaleTokenAsync);
        yield return StoreScenario.Create(
            "InboxDeadLetterPending_ParksTheTenantsUnclaimedRowsOfEveryConsumer",
            "DeadLetterPendingAsync dead-letters the tenant's unclaimed waiting rows of every consumer, records the reason and keeps their retry count; claimed, processed, dead-lettered rows and other tenants' are not written.",
            DeadLetterPendingAsync);
        yield return StoreScenario.Create(
            "InboxRequeue_BringsADeadLetteredRowBack_AndRefusesAnyOther",
            "RequeueAsync makes a dead-lettered row claimable again with its retry count and error cleared, and returns false for a row that is not dead-lettered.",
            RequeueAsync);
        yield return StoreScenario.Create(
            "InboxDeadLettered_ListsByTenant_OldestFirst",
            "GetDeadLetteredAsync lists dead-lettered rows only — every tenant's for null, one tenant's when named — oldest first, within its batch size.",
            DeadLetteredAsync);
        yield return StoreScenario.Create(
            "InboxRetention_DeletesOnlyProcessedRowsOlderThanTheCut_ForTheTenantAsked",
            "DeleteProcessedAsync deletes only processed rows processed before the cut — whenever they were received — of the tenant named or of every tenant for null, and never an unprocessed row, however old.",
            RetentionAsync);
    }

    private static InboxMessage Failed(StoreRun run, string consumer, string? tenant, int secondsAgo, MessageId? messageId = null)
        => StoreRun.FailedRow(consumer, tenant, run.Now.AddSeconds(-secondsAgo), messageId);

    private static InboxMessage Processed(StoreRun run, string consumer, string? tenant, int secondsAgo)
    {
        var row = Failed(run, consumer, tenant, secondsAgo);
        row.Status = InboxMessageStatus.Processed;
        row.RetryCount = 0;
        row.ProcessedAtUtc = run.Now;
        return row;
    }

    private static InboxMessageKey KeyOf(InboxMessage row) => new(row.MessageId, row.ConsumerType);

    // ---------- the guard ----------

    private static async Task FindAsync(StoreRun run, CancellationToken ct)
    {
        var dead = Failed(run, X, "A", 2);
        dead.DeadLettered = true;
        dead.ProcessedAtUtc = run.Now;
        var processed = Processed(run, Y, null, 1);
        await run.InsertFailedAsync([dead], ct: ct).ConfigureAwait(false);
        await run.CommitProcessedAsync(processed, ct: ct).ConfigureAwait(false);

        var scope = run.Host.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var guard = run.Keyed<IInboxGuardStore>(scope);
            var absent = await guard.FindAsync(new InboxMessageKey(MessageId.New(), X), ct).ConfigureAwait(false);
            var foundDead = await guard.FindAsync(KeyOf(dead), ct).ConfigureAwait(false);
            var foundProcessed = await guard.FindAsync(KeyOf(processed), ct).ConfigureAwait(false);
            run.Expect(absent is null, "null for a pair with no row", $"{absent}");
            run.Expect(foundDead == new InboxRowState(InboxMessageStatus.Failed, true, dead.RowId), $"the dead-lettered row's state (Failed, dead-lettered, {dead.RowId})", $"{foundDead}");
            run.Expect(foundProcessed == new InboxRowState(InboxMessageStatus.Processed, false, processed.RowId), $"the processed row's state (Processed, {processed.RowId})", $"{foundProcessed}");
        }
    }

    private static async Task EnlistedOnlyByCommitAsync(StoreRun run, CancellationToken ct)
    {
        var row = Processed(run, X, "A", 1);
        var readBeforeCommit = -1;
        await run.CommitProcessedAsync(row, async (_, token) =>
        {
            readBeforeCommit = (await run.Host.ReadInboxAsync(null, token).ConfigureAwait(false)).Count;
        }, ct: ct).ConfigureAwait(false);

        run.Expect(readBeforeCommit == 0, "no row readable before the attempt commits", $"{readBeforeCommit} row(s)");
        var rows = await run.InboxRowsAsync(ct: ct).ConfigureAwait(false);
        run.Expect(
            rows.Count == 1 && rows.TryGetValue(row.RowId, out var r) && r.Status == InboxMessageStatus.Processed && r.ConsumerType == X && r.MessageId == row.MessageId,
            $"the row {row.RowId}, Processed, after the commit",
            string.Join("; ", rows.Values.Select(static v => $"{v.RowId} {v.Status} {v.ConsumerType}")));
    }

    private static async Task OneRowPerPairAsync(StoreRun run, CancellationToken ct)
    {
        var first = Processed(run, X, "A", 2);
        await run.CommitProcessedAsync(first, ct: ct).ConfigureAwait(false);
        var duplicate = Processed(run, X, "A", 1);
        duplicate.MessageId = first.MessageId;

        Exception? refused = null;
        try
        {
            await run.CommitProcessedAsync(duplicate, ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not ConformanceException and not OperationCanceledException)
        {
            refused = ex;
        }

        run.Expect(refused is not null, "the second commit of the pair fails", "it committed");
        var sibling = Processed(run, Y, "A", 1);
        sibling.MessageId = first.MessageId;
        await run.CommitProcessedAsync(sibling, ct: ct).ConfigureAwait(false);

        var rows = await run.InboxRowsAsync(ct: ct).ConfigureAwait(false);
        run.ExpectSame([first.RowId, sibling.RowId], rows.Keys, "the first row of the pair, and the other consumer's row of the message");
    }

    private static async Task InsertFailedAsync(StoreRun run, CancellationToken ct)
    {
        var first = Failed(run, X, "A", 3);
        var again = Failed(run, X, "B", 2, first.MessageId);
        var other = Failed(run, Y, "A", 1, first.MessageId);
        bool[] results;
        var scope = run.Host.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var guard = run.Keyed<IInboxGuardStore>(scope);
            results =
            [
                await guard.TryInsertFailedAsync(first, ct).ConfigureAwait(false),
                await guard.TryInsertFailedAsync(again, ct).ConfigureAwait(false),
                await guard.TryInsertFailedAsync(other, ct).ConfigureAwait(false),
            ];
        }

        run.Expect(results is [true, false, true], "true, false for the existing pair, then true for another consumer on the same instance", $"[{string.Join(", ", results)}]");
        var rows = await run.InboxRowsAsync(ct: ct).ConfigureAwait(false);
        run.ExpectSame([first.RowId, other.RowId], rows.Keys, "the first row of the pair and the other consumer's");
        run.Expect(rows[first.RowId].TenantId == "A", "the existing row not written over", $"tenant {rows[first.RowId].TenantId}");
    }

    private static async Task StaleMarkAsync(StoreRun run, CancellationToken ct)
    {
        var row = Failed(run, X, "A", 1);
        await run.InsertFailedAsync([row], ct: ct).ConfigureAwait(false);
        var claim = await run.ClaimInboxAsync(10, InboxClaimExclusions.None, ct: ct).ConfigureAwait(false);
        run.Expect(claim.Count == 1, "the row claimed", $"{claim.Count} row(s)");
        var before = StoreRun.Fingerprint((await run.InboxRowsAsync(ct: ct).ConfigureAwait(false))[row.RowId]);

        var marked = await AttemptAsync(run, async (guard, _, token) =>
            await guard.MarkClaimedProcessedAsync(KeyOf(row), Guid.NewGuid(), token).ConfigureAwait(false), commit: false, ct).ConfigureAwait(false);

        run.Expect(!marked, "false for a token the row does not carry", "true");
        var after = StoreRun.Fingerprint((await run.InboxRowsAsync(ct: ct).ConfigureAwait(false))[row.RowId]);
        run.Expect(after == before, $"the row not written: {before}", after);
    }

    /// <summary>One attempt as the engine runs it: the strategy's operation, a scope of its own, begun, then <paramref name="body"/>.</summary>
    private static async Task<T> AttemptAsync<T>(
        StoreRun run, Func<IInboxGuardStore, AsyncServiceScope, CancellationToken, Task<T>> body, bool commit, CancellationToken ct)
    {
        var outer = run.Host.Services.CreateAsyncScope();
        await using (outer.ConfigureAwait(false))
        {
            return await run.Keyed<IInboxGuardStore>(outer).ExecuteAsync(
                (run, body, commit),
                static async (s, token) =>
                {
                    var attempt = s.run.Host.Services.CreateAsyncScope();
                    await using (attempt.ConfigureAwait(false))
                    {
                        var guard = s.run.Keyed<IInboxGuardStore>(attempt);
                        await guard.BeginAsync(token).ConfigureAwait(false);
                        var result = await s.body(guard, attempt, token).ConfigureAwait(false);
                        if (s.commit)
                        {
                            await guard.CommitAsync(token).ConfigureAwait(false);
                        }

                        return result;
                    }
                },
                static (_, _) => ValueTask.FromResult(false),
                default!,
                ct).ConfigureAwait(false);
        }
    }

    private static async Task MarkCommitsWithWorkAsync(StoreRun run, CancellationToken ct)
    {
        var row = Failed(run, X, "A", 1);
        await run.InsertFailedAsync([row], ct: ct).ConfigureAwait(false);
        var claim = await run.ClaimInboxAsync(10, InboxClaimExclusions.None, ct: ct).ConfigureAwait(false);
        var work = StoreRun.TransportRow("A", run.Now);
        string? beforeCommit = null;

        var marked = await AttemptAsync(run, async (guard, attempt, token) =>
        {
            var ok = await guard.MarkClaimedProcessedAsync(KeyOf(row), claim.Token, token).ConfigureAwait(false);
            await run.Keyed<IOutboxWriter>(attempt).AddAsync(work, token).ConfigureAwait(false);
            var inbox = (await run.Host.ReadInboxAsync(null, token).ConfigureAwait(false)).Single(r => r.RowId == row.RowId);
            var outbox = await run.Host.ReadOutboxAsync(null, token).ConfigureAwait(false);
            beforeCommit = $"{inbox.Status}|{inbox.ClaimToken}|{outbox.Count}";
            return ok;
        }, commit: true, ct).ConfigureAwait(false);

        run.Expect(marked, "the claimed row marked under its token", "false");
        run.Expect(beforeCommit == $"{InboxMessageStatus.Processing}|{claim.Token}|0", "before the commit: the row still Processing under the claim, no work readable", beforeCommit ?? "<not read>");
        var r = (await run.InboxRowsAsync(ct: ct).ConfigureAwait(false))[row.RowId];
        run.Expect(
            r.Status == InboxMessageStatus.Processed && r.ClaimToken is null && r.LockedUntilUtc is null && r.NextRetryAtUtc is null && r.ProcessedAtUtc == run.Now,
            "after it: Processed now, token, lease and next attempt cleared",
            $"{StoreRun.Fingerprint(r)}, processed {r.ProcessedAtUtc:O}");
        var outboxAfter = await run.OutboxRowsAsync(ct: ct).ConfigureAwait(false);
        run.Expect(outboxAfter.ContainsKey(work.Id), "the work enlisted in the attempt committed with the mark", $"{outboxAfter.Count} outbox row(s)");
    }

    private static async Task LeaseLostMidAttemptAsync(StoreRun run, CancellationToken ct)
    {
        var row = Failed(run, X, "A", 1);
        await run.InsertFailedAsync([row], ct: ct).ConfigureAwait(false);
        var claim = await run.ClaimInboxAsync(10, InboxClaimExclusions.None, ct: ct).ConfigureAwait(false);
        var work = StoreRun.TransportRow("A", run.Now);
        (int Claimed, Guid Token, int Written) winner = default;
        var marked = false;
        IInboxGuardStore? loser = null;
        Exception? thrown = null;

        try
        {
            await AttemptAsync(run, async (guard, attempt, token) =>
            {
                loser = guard;
                marked = await guard.MarkClaimedProcessedAsync(KeyOf(row), claim.Token, token).ConfigureAwait(false);
                await run.Keyed<IOutboxWriter>(attempt).AddAsync(work, token).ConfigureAwait(false);

                // The lease runs out while the attempt is open, and another claim takes the row and settles it.
                run.Time.Advance(StoreRun.Lease + TimeSpan.FromMinutes(1));

                // Bounded: the mark writes nothing until the commit (IInboxGuardStore.MarkClaimedProcessedAsync), so
                // nothing of the open attempt can hold the row; a store whose mark does would block this claim forever.
                using var bound = CancellationTokenSource.CreateLinkedTokenSource(token);
                bound.CancelAfter(WinnerBound);
                try
                {
                    var (taken, written) = await run.ClaimAndSettleInboxAsync(10, InboxClaimExclusions.None, static m => InboxOutcome.Processed(new InboxMessageKey(m.MessageId, m.ConsumerType)), ct: bound.Token).ConfigureAwait(false);
                    winner = (taken.Count, taken.Token, written);
                }
                catch (OperationCanceledException) when (bound.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    throw run.Fail(
                        "the expired claim taken over and settled while the attempt is open — the mark writes nothing until the commit",
                        $"the claim did not return within {WinnerBound.TotalSeconds:F0} s: something of the open attempt holds the row");
                }

                return true;
            }, commit: true, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not ConformanceException and not OperationCanceledException)
        {
            thrown = ex;
        }

        run.Expect(marked, "the attempt's mark accepted while it still held the claim", "false");
        run.Expect(winner.Claimed == 1 && winner.Token != claim.Token && winner.Written == 1, "the expired claim taken over and settled by another claim", $"{winner.Claimed} claimed, {winner.Written} written");
        run.Expect(thrown is not null, "the losing attempt's commit fails", "it committed");
        run.Expect(loser!.IsLeaseLost(thrown!), "IsLeaseLost true for the failed commit", $"false for {thrown!.GetType().Name}: {thrown.Message}");
        var r = (await run.InboxRowsAsync(ct: ct).ConfigureAwait(false))[row.RowId];
        run.Expect(r.Status == InboxMessageStatus.Processed && r.ClaimToken is null, "the winner's settlement stands: Processed, no token", StoreRun.Fingerprint(r));
        var outbox = await run.OutboxRowsAsync(ct: ct).ConfigureAwait(false);
        run.Expect(!outbox.ContainsKey(work.Id), "none of the losing attempt's work written", "its outbox row is in the store");
    }

    /// <summary>How long the winner's claim may take while the losing attempt is open: a deadline, not a wait.</summary>
    private static readonly TimeSpan WinnerBound = TimeSpan.FromSeconds(30);

    private static async Task ReleaseAfterCommitAsync(StoreRun run, CancellationToken ct)
    {
        var row = Failed(run, X, "A", 1);
        await run.InsertFailedAsync([row], ct: ct).ConfigureAwait(false);

        var loop = run.Host.Services.CreateAsyncScope();
        await using (loop.ConfigureAwait(false))
        {
            var store = run.Keyed<IInboxProcessorStore>(loop);
            var claim = await store.ClaimBatchAsync(10, StoreRun.Lease, InboxClaimExclusions.None, ct).ConfigureAwait(false);
            var marked = await AttemptAsync(run, async (guard, _, token) =>
                await guard.MarkClaimedProcessedAsync(KeyOf(row), claim.Token, token).ConfigureAwait(false), commit: true, ct).ConfigureAwait(false);
            run.Expect(claim.Count == 1 && marked, "the row claimed, then its retry committed", $"{claim.Count} claimed, marked {marked}");

            var written = await store.ApplyOutcomesAsync(claim.Token, [InboxOutcome.Released(KeyOf(row))], ct).ConfigureAwait(false);
            run.Expect(written == 0, "the release after the commit writes nothing", $"{written}");
        }

        var r = (await run.InboxRowsAsync(ct: ct).ConfigureAwait(false))[row.RowId];
        run.Expect(r.Status == InboxMessageStatus.Processed, "the row stays Processed", StoreRun.Fingerprint(r));
    }

    // ---------- the claim ----------

    private static async Task ClaimsOnlyProcessableAsync(StoreRun run, CancellationToken ct)
    {
        var leased = Failed(run, X, "A", 10);
        await run.InsertFailedAsync([leased], ct: ct).ConfigureAwait(false);
        var held = await run.ClaimInboxAsync(10, InboxClaimExclusions.None, ct: ct).ConfigureAwait(false);
        run.Expect(held.Count == 1, "seeding: the leased row claimed alone", $"{held.Count} row(s)");

        var due = Failed(run, X, "B", 9);
        var pastDue = Failed(run, Y, null, 8);
        pastDue.NextRetryAtUtc = run.Now.AddSeconds(-1);
        var notYet = Failed(run, X, null, 7);
        notYet.NextRetryAtUtc = run.Now.AddSeconds(30);
        var dead = Failed(run, Y, "A", 6);
        dead.DeadLettered = true;
        dead.ProcessedAtUtc = run.Now;
        await run.InsertFailedAsync([due, pastDue, notYet, dead], ct: ct).ConfigureAwait(false);
        await run.CommitProcessedAsync(Processed(run, Y, "B", 5), ct: ct).ConfigureAwait(false);

        var claim = await run.ClaimInboxAsync(10, InboxClaimExclusions.None, ct: ct).ConfigureAwait(false);
        run.ExpectSame([due.RowId, pastDue.RowId], claim.Messages.Select(static m => m.RowId), "the processable rows: failed and due");
    }

    private static async Task StampsAsync(StoreRun run, CancellationToken ct)
    {
        await run.InsertFailedAsync([Failed(run, X, "A", 2), Failed(run, Y, null, 1)], ct: ct).ConfigureAwait(false);
        var claim = await run.ClaimInboxAsync(10, InboxClaimExclusions.None, ct: ct).ConfigureAwait(false);
        run.Expect(claim.Count == 2 && claim.Token != Guid.Empty, "two rows under a token", $"{claim.Count} row(s), token {claim.Token}");
        var expiry = run.Now + StoreRun.Lease;
        var stored = await run.InboxRowsAsync(ct: ct).ConfigureAwait(false);
        foreach (var (where, row) in claim.Messages.Select(static m => ("returned", m)).Concat(stored.Values.Select(static m => ("stored", m))))
        {
            run.Expect(
                row.Status == InboxMessageStatus.Processing && row.ClaimToken == claim.Token && row.LockedUntilUtc == expiry,
                $"{where} row {row.RowId}: Processing, token {claim.Token}, lease until {expiry:O}",
                $"{row.Status}, token {row.ClaimToken}, lease until {row.LockedUntilUtc:O}");
        }
    }

    private static async Task BoundedAndOldestAsync(StoreRun run, CancellationToken ct)
    {
        // Six messages, three consumers each: a claim over (MessageId, ConsumerType) pairs must not exceed the batch.
        string[] consumers = [X, Y, "MicroKit.Conformance.ConsumerZ, MicroKit.Conformance"];
        var rows = new List<InboxMessage>();
        for (var m = 0; m < 6; m++)
        {
            var id = MessageId.New();
            for (var c = 0; c < consumers.Length; c++)
            {
                var i = (m * consumers.Length) + c;
                var row = Failed(run, consumers[c], m % 2 == 0 ? "A" : null, 18 - i, id);
                row.OccurredOnUtc = run.Now.AddDays(-i);
                rows.Add(row);
            }
        }

        await run.InsertFailedAsync([.. Enumerable.Reverse(rows)], ct: ct).ConfigureAwait(false);
        var claim = await run.ClaimInboxAsync(4, InboxClaimExclusions.None, ct: ct).ConfigureAwait(false);
        var expected = rows.Take(4).Select(static r => r.RowId.ToString()).ToList();
        var observed = claim.Messages.Select(static m => m.RowId.ToString()).ToList();
        run.Expect(expected.SequenceEqual(observed, StringComparer.Ordinal), $"the four oldest by ReceivedAtUtc, in that order: [{string.Join(", ", expected)}]", $"[{string.Join(", ", observed)}]");
        var stamped = (await run.InboxRowsAsync(ct: ct).ConfigureAwait(false)).Values.Count(static r => r.ClaimToken is not null);
        run.Expect(stamped == 4, "four rows stamped in the store", $"{stamped}");
    }

    private static async Task LeaseAsync(StoreRun run, CancellationToken ct)
    {
        await run.InsertFailedAsync([Failed(run, X, "A", 1)], ct: ct).ConfigureAwait(false);
        var first = await run.ClaimInboxAsync(10, InboxClaimExclusions.None, ct: ct).ConfigureAwait(false);
        run.Expect(first.Count == 1, "the row claimed", $"{first.Count} row(s)");

        run.Time.Advance(StoreRun.Lease - TimeSpan.FromSeconds(1));
        var during = await run.ClaimInboxAsync(10, InboxClaimExclusions.None, ct: ct).ConfigureAwait(false);
        run.Expect(during.Count == 0, "nothing claimed while the lease runs", $"{during.Count} row(s) claimed one second before it ends");

        run.Time.Advance(TimeSpan.FromSeconds(2));
        var after = await run.ClaimInboxAsync(10, InboxClaimExclusions.None, ct: ct).ConfigureAwait(false);
        run.Expect(
            after.Count == 1 && after.Token != first.Token && after.Messages[0].ClaimToken == after.Token
                && after.Messages[0].LockedUntilUtc == run.Now + StoreRun.Lease,
            "the row reclaimed under a new token, its lease restarted",
            $"{after.Count} row(s), token {after.Token} (first {first.Token})");
    }

    private static async Task ConcurrentAsync(StoreRun run, CancellationToken ct)
    {
        const int claimers = 8;
        const int batchSize = 20;
        string[] consumers = [X, Y, "C3, Conformance", "C4, Conformance", "C5, Conformance"];
        var rows = new List<InboxMessage>();
        for (var m = 0; m < 20; m++)
        {
            var id = MessageId.New();
            rows.AddRange(consumers.Select(c => Failed(run, c, m % 2 == 0 ? "A" : null, 100 - m, id)));
        }

        await run.InsertFailedAsync(rows, ct: ct).ConfigureAwait(false);

        // Rounds, as for the outbox: each claim held in its scope until every claim of the round has returned.
        var claimed = new List<Guid>();
        var sizes = new List<(int Claimed, int Written)>();
        for (var round = 0; round <= (rows.Count / claimers) + 1; round++)
        {
            var scopes = Enumerable.Range(0, claimers).Select(_ => run.Host.Services.CreateAsyncScope()).ToArray();
            try
            {
                var stores = scopes.Select(run.Keyed<IInboxProcessorStore>).ToArray();
                var claims = await StoreRun.RaceAsync(
                    claimers,
                    i => run.RacingAsync("ClaimBatchAsync", () => stores[i].ClaimBatchAsync(batchSize, StoreRun.Lease, InboxClaimExclusions.None, ct).AsTask(), ct),
                    ct).ConfigureAwait(false);
                var inRound = claims.SelectMany(static c => c.Messages.Select(static m => m.RowId)).ToList();
                var overlap = inRound.Concat(claimed).GroupBy(static id => id).Where(static g => g.Count() > 1).Select(static g => g.Key).ToList();
                run.Expect(overlap.Count == 0, "no row returned by two claims", $"{overlap.Count} row(s) returned twice in round {round}: [{string.Join(", ", overlap.Take(5))}…]");
                claimed.AddRange(inRound);
                if (inRound.Count == 0)
                {
                    // A store may answer a contended claim with nothing: only a claim of its own says nothing is left.
                    var (alone, settled) = await run.ClaimAndSettleInboxAsync(
                        rows.Count, InboxClaimExclusions.None, static m => InboxOutcome.Processed(new InboxMessageKey(m.MessageId, m.ConsumerType)), ct: ct).ConfigureAwait(false);
                    var overlapAlone = alone.Messages.Select(static m => m.RowId).Where(claimed.Contains).ToList();
                    run.Expect(overlapAlone.Count == 0, "no row returned by two claims", $"{overlapAlone.Count} row(s) claimed again after their round");
                    claimed.AddRange(alone.Messages.Select(static m => m.RowId));
                    if (alone.Count == 0)
                    {
                        break;
                    }

                    run.Expect(settled == alone.Count, "each claim's settlement writes every row it claimed", $"{settled}/{alone.Count}");
                    continue;
                }

                // Settled on the store that claimed, as an inbox settlement must be.
                var written = await Task.WhenAll(claims.Select((c, i) => c.Count == 0
                    ? Task.FromResult(0)
                    : run.RacingAsync("ApplyOutcomesAsync", () => stores[i].ApplyOutcomesAsync(c.Token, [.. c.Messages.Select(static m => InboxOutcome.Processed(new InboxMessageKey(m.MessageId, m.ConsumerType)))], ct).AsTask(), ct))).ConfigureAwait(false);
                sizes.AddRange(claims.Select((c, i) => (c.Count, written[i])));
            }
            finally
            {
                foreach (var scope in scopes)
                {
                    await scope.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        run.ExpectSame(rows.Select(static r => r.RowId), claimed, "every row claimed, once");
        run.Expect(sizes.All(static s => s.Claimed <= batchSize), $"no claim over {batchSize} rows", $"claims of [{string.Join(", ", sizes.Select(static s => s.Claimed))}]");
        run.Expect(sizes.All(static s => s.Written == s.Claimed), "each claim's settlement writes every row it claimed", $"[{string.Join(", ", sizes.Select(static s => $"{s.Written}/{s.Claimed}"))}]");
        var unprocessed = (await run.InboxRowsAsync(ct: ct).ConfigureAwait(false)).Values.Count(static r => r.Status != InboxMessageStatus.Processed);
        run.Expect(unprocessed == 0, "every row processed", $"{unprocessed} row(s) not processed");
    }

    private static async Task RaceAsync(StoreRun run, CancellationToken ct)
    {
        await run.InsertFailedAsync([Failed(run, X, "A", 1)], ct: ct).ConfigureAwait(false);
        var counts = await run.RaceInScopesAsync<IInboxProcessorStore, int>(
            16,
            async store => (await run.RacingAsync("ClaimBatchAsync", () => store.ClaimBatchAsync(10, StoreRun.Lease, InboxClaimExclusions.None, ct).AsTask(), ct).ConfigureAwait(false)).Count,
            ct).ConfigureAwait(false);

        run.Expect(counts.Count(static c => c == 1) == 1 && counts.Count(static c => c == 0) == 15, "one of 16 claims wins the row, 15 win nothing", $"claims of [{string.Join(", ", counts)}]");
    }

    // ---------- the exclusions ----------

    private static async Task<Dictionary<string, InboxMessage>> SeedPairsAsync(StoreRun run, CancellationToken ct)
    {
        var rows = new Dictionary<string, InboxMessage>(StringComparer.Ordinal)
        {
            ["X|A#1"] = Failed(run, X, "A", 10),
            ["X|A#2"] = Failed(run, X, "A", 9),
            ["Y|A#1"] = Failed(run, Y, "A", 8),
            ["Y|A#2"] = Failed(run, Y, "A", 7),
            ["X|B"] = Failed(run, X, "B", 6),
            ["X|A\u001FB"] = Failed(run, X, "A\u001FB", 5),
            ["X|\u001F"] = Failed(run, X, "\u001F", 4),
            ["K|AB"] = Failed(run, "K", "AB", 3),
            ["KA|B"] = Failed(run, "KA", "B", 2),
            ["X|-"] = Failed(run, X, null, 1),
        };
        await run.InsertFailedAsync([.. rows.Values], ct: ct).ConfigureAwait(false);
        return rows;
    }

    /// <summary>One claim under <paramref name="excluded"/>: what it returns, every row it leaves out unwritten. Released after.</summary>
    private static async Task ExclusionCaseAsync(
        StoreRun run, Dictionary<string, InboxMessage> rows, InboxClaimExclusions excluded, IReadOnlyList<string> leftOut, CancellationToken ct)
    {
        var label = $"consumers [{string.Join(",", excluded.ConsumerTypes.Select(Visible))}], pairs [{string.Join(",", excluded.Pairs.Select(static p => $"({Visible(p.ConsumerType)},{Visible(p.TenantId)})"))}]";
        var before = (await run.InboxRowsAsync(ct: ct).ConfigureAwait(false)).ToDictionary(static p => p.Key, static p => StoreRun.Fingerprint(p.Value));
        var (claim, written) = await run.ClaimAndSettleInboxAsync(100, excluded, static m => InboxOutcome.Released(new InboxMessageKey(m.MessageId, m.ConsumerType)), ct: ct).ConfigureAwait(false);
        var byRow = rows.ToDictionary(static p => p.Value.RowId, static p => p.Key);
        run.ExpectSame(rows.Keys.Except(leftOut).Select(Visible), claim.Messages.Select(m => Visible(byRow.GetValueOrDefault(m.RowId, m.RowId.ToString()))), $"the rows claimed with {label}");
        run.Expect(written == claim.Count, $"the claimed rows released ({label})", $"{written} of {claim.Count} written");

        var after = await run.InboxRowsAsync(ct: ct).ConfigureAwait(false);
        foreach (var key in leftOut)
        {
            var id = rows[key].RowId;
            if (StoreRun.Fingerprint(after[id]) != before[id])
            {
                throw run.Fail($"row {Visible(key)}, left out with {label}, not written: {before[id]}", StoreRun.Fingerprint(after[id]));
            }
        }

        static string Visible(string text) => text.Replace("\u001F", "<U+001F>", StringComparison.Ordinal);
    }

    private static async Task ListedPairAsync(StoreRun run, CancellationToken ct)
    {
        var rows = await SeedPairsAsync(run, ct).ConfigureAwait(false);
        await ExclusionCaseAsync(run, rows, new InboxClaimExclusions([], [(X, "A")]), ["X|A#1", "X|A#2"], ct).ConfigureAwait(false);
        await ExclusionCaseAsync(run, rows, new InboxClaimExclusions([], [(X, "A\u001FB")]), ["X|A\u001FB"], ct).ConfigureAwait(false);
        await ExclusionCaseAsync(run, rows, new InboxClaimExclusions([], [(X, "\u001F")]), ["X|\u001F"], ct).ConfigureAwait(false);

        // Joined without a separator, ("K", "AB") and ("KA", "B") are the same text: each must leave out only its own.
        await ExclusionCaseAsync(run, rows, new InboxClaimExclusions([], [("KA", "B")]), ["KA|B"], ct).ConfigureAwait(false);
        await ExclusionCaseAsync(run, rows, new InboxClaimExclusions([], [("K", "AB")]), ["K|AB"], ct).ConfigureAwait(false);

        // Several pairs: each one's rows left out, not only the first's.
        await ExclusionCaseAsync(run, rows, new InboxClaimExclusions([], [(X, "B"), (X, "A"), (Y, "C")]), ["X|B", "X|A#1", "X|A#2"], ct).ConfigureAwait(false);
    }

    private static async Task ListedConsumerAsync(StoreRun run, CancellationToken ct)
    {
        var rows = await SeedPairsAsync(run, ct).ConfigureAwait(false);
        await ExclusionCaseAsync(run, rows, new InboxClaimExclusions([X], []), ["X|A#1", "X|A#2", "X|B", "X|A\u001FB", "X|\u001F"], ct).ConfigureAwait(false);
        await ExclusionCaseAsync(run, rows, new InboxClaimExclusions(["K"], []), ["K|AB"], ct).ConfigureAwait(false);

        // A consumer and pairs together: the consumer's rows with a tenant and the listed pair's, never one without the other.
        await ExclusionCaseAsync(run, rows, new InboxClaimExclusions([Y], [(X, "A"), (X, "C")]), ["Y|A#1", "Y|A#2", "X|A#1", "X|A#2"], ct).ConfigureAwait(false);
    }

    private static async Task NullAndEmptyTenantAsync(StoreRun run, CancellationToken ct)
    {
        var rows = new Dictionary<string, InboxMessage>(StringComparer.Ordinal)
        {
            ["X|"] = Failed(run, X, string.Empty, 4),
            ["X|-"] = Failed(run, X, null, 3),
            ["Y|"] = Failed(run, Y, string.Empty, 2),
            ["X|A"] = Failed(run, X, "A", 1),
        };
        await run.InsertFailedAsync([.. rows.Values], ct: ct).ConfigureAwait(false);
        await ExclusionCaseAsync(run, rows, new InboxClaimExclusions([], [(X, string.Empty)]), ["X|"], ct).ConfigureAwait(false);
        await ExclusionCaseAsync(run, rows, new InboxClaimExclusions([], [(X, "A")]), ["X|A"], ct).ConfigureAwait(false);
        await ExclusionCaseAsync(run, rows, new InboxClaimExclusions([X], []), ["X|", "X|A"], ct).ConfigureAwait(false);
        await ExclusionCaseAsync(run, rows, new InboxClaimExclusions([X, Y], [(Y, "B")]), ["X|", "Y|", "X|A"], ct).ConfigureAwait(false);
    }

    private static async Task NoExclusionsAsync(StoreRun run, CancellationToken ct)
    {
        var rows = await SeedPairsAsync(run, ct).ConfigureAwait(false);
        await ExclusionCaseAsync(run, rows, InboxClaimExclusions.None, [], ct).ConfigureAwait(false);
        await ExclusionCaseAsync(run, rows, new InboxClaimExclusions([], []), [], ct).ConfigureAwait(false);
    }

    // ---------- settlement ----------

    private static async Task EveryOutcomeAsync(StoreRun run, CancellationToken ct)
    {
        var id = MessageId.New();
        var processed = Failed(run, "A, Conformance", "A", 5, id);
        var retried = Failed(run, "B, Conformance", "A", 4, id);
        var dead = Failed(run, "C, Conformance", null, 3, id);
        var released = Failed(run, "D, Conformance", null, 2, id);
        var sibling = Failed(run, "E, Conformance", "A", 1, id);
        await run.InsertFailedAsync([processed, retried, dead, released, sibling], ct: ct).ConfigureAwait(false);

        var t = run.Now;
        var outcomes = new Dictionary<string, InboxOutcome>(StringComparer.Ordinal)
        {
            [processed.ConsumerType] = InboxOutcome.Processed(KeyOf(processed)),
            [retried.ConsumerType] = InboxOutcome.Retry(KeyOf(retried), 2, t.AddSeconds(4), "transient"),
            [dead.ConsumerType] = InboxOutcome.DeadLetter(KeyOf(dead), 5, "poison"),
            [released.ConsumerType] = InboxOutcome.Released(KeyOf(released)),
        };

        int written;
        InboxClaim claim;
        var scope = run.Host.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var store = run.Keyed<IInboxProcessorStore>(scope);
            claim = await store.ClaimBatchAsync(10, StoreRun.Lease, InboxClaimExclusions.None, ct).ConfigureAwait(false);
            written = await store.ApplyOutcomesAsync(claim.Token, [.. outcomes.Values], ct).ConfigureAwait(false);
        }

        run.Expect(claim.Count == 5 && written == 4, "five rows claimed, the four given outcomes written", $"{claim.Count} claimed, {written} written");
        var rows = await run.InboxRowsAsync(ct: ct).ConfigureAwait(false);
        void Row(InboxMessage seeded, string kind, Func<InboxMessage, bool> holds, string expected)
        {
            var r = rows[seeded.RowId];
            run.Expect(holds(r), $"{kind}: {expected}", $"{StoreRun.Fingerprint(r)}, processed {r.ProcessedAtUtc:O}");
        }

        Row(processed, "Processed", r => r.Status == InboxMessageStatus.Processed && r.ProcessedAtUtc == t && r.ClaimToken is null && r.LockedUntilUtc is null, "Processed now, lease and token cleared");
        Row(retried, "Retry", r => r.Status == InboxMessageStatus.Failed && r.RetryCount == 2 && r.NextRetryAtUtc == t.AddSeconds(4) && r.ErrorMessage == "transient" && r.ClaimToken is null && r.LockedUntilUtc is null, "Failed (awaiting its retry), retry 2, next attempt in 4 s, its error, lease and token cleared");
        Row(dead, "DeadLetter", r => r.Status == InboxMessageStatus.Failed && r.DeadLettered && r.RetryCount == 5 && r.ProcessedAtUtc == t && r.ErrorMessage == "poison" && r.ClaimToken is null, "Failed and dead-lettered, retry 5, processed now, its error, token cleared");
        Row(released, "Released", r => r.Status == InboxMessageStatus.Failed && r.RetryCount == 1 && r.NextRetryAtUtc is null && r.ClaimToken is null && r.LockedUntilUtc is null && !r.DeadLettered, "Failed, nothing counted, no next attempt, lease and token cleared");
        Row(sibling, "the sibling consumer's row, given no outcome", r => r.Status == InboxMessageStatus.Processing && r.ClaimToken == claim.Token, "still Processing under the claim");
    }

    private static async Task StaleTokenAsync(StoreRun run, CancellationToken ct)
    {
        var row = Failed(run, X, "A", 1);
        await run.InsertFailedAsync([row], ct: ct).ConfigureAwait(false);

        var stale = run.Host.Services.CreateAsyncScope();
        await using (stale.ConfigureAwait(false))
        {
            var staleStore = run.Keyed<IInboxProcessorStore>(stale);
            var first = await staleStore.ClaimBatchAsync(10, StoreRun.Lease, InboxClaimExclusions.None, ct).ConfigureAwait(false);
            run.Time.Advance(StoreRun.Lease + TimeSpan.FromMinutes(1));
            var fresh = await run.ClaimInboxAsync(10, InboxClaimExclusions.None, ct: ct).ConfigureAwait(false);
            run.Expect(first.Count == 1 && fresh.Count == 1 && fresh.Token != first.Token, "the expired claim taken over under a new token", $"{first.Count} then {fresh.Count} row(s)");

            var key = KeyOf(row);
            int[] written =
            [
                await staleStore.ApplyOutcomesAsync(first.Token, [InboxOutcome.Processed(key)], ct).ConfigureAwait(false),
                await staleStore.ApplyOutcomesAsync(first.Token, [InboxOutcome.Retry(key, 9, run.Now.AddHours(1), "stale retry")], ct).ConfigureAwait(false),
                await staleStore.ApplyOutcomesAsync(first.Token, [InboxOutcome.DeadLetter(key, 9, "stale dead letter")], ct).ConfigureAwait(false),
                await staleStore.ApplyOutcomesAsync(first.Token, [InboxOutcome.Released(key)], ct).ConfigureAwait(false),
            ];
            run.Expect(written.All(static w => w == 0), "every settlement under the stale token writes nothing", $"wrote [{string.Join(", ", written)}]");

            var r = (await run.InboxRowsAsync(ct: ct).ConfigureAwait(false))[row.RowId];
            run.Expect(
                r.Status == InboxMessageStatus.Processing && r.ClaimToken == fresh.Token && r.RetryCount == 1 && r.ErrorMessage is null && !r.DeadLettered,
                $"the row still Processing under the new token {fresh.Token}, nothing counted",
                StoreRun.Fingerprint(r));
        }
    }

    // ---------- the operator ----------

    private static async Task DeadLetterPendingAsync(StoreRun run, CancellationToken ct)
    {
        var claimedA = Failed(run, X, "A", 10);
        await run.InsertFailedAsync([claimedA], ct: ct).ConfigureAwait(false);
        var held = await run.ClaimInboxAsync(10, InboxClaimExclusions.None, ct: ct).ConfigureAwait(false);
        run.Expect(held.Count == 1, "seeding: the claimed row held alone", $"{held.Count} row(s)");

        var waitingXA = Failed(run, X, "A", 9);
        waitingXA.RetryCount = 3;
        var waitingYA = Failed(run, Y, "A", 8);
        waitingYA.NextRetryAtUtc = run.Now.AddMinutes(10);
        var deadA = Failed(run, Y, "A", 7);
        deadA.DeadLettered = true;
        deadA.ErrorMessage = "earlier";
        deadA.ProcessedAtUtc = run.Now;
        var waitingB = Failed(run, X, "B", 6);
        var waitingNone = Failed(run, X, null, 5);
        await run.InsertFailedAsync([waitingXA, waitingYA, deadA, waitingB, waitingNone], ct: ct).ConfigureAwait(false);
        var processedA = Processed(run, X, "A", 4);
        await run.CommitProcessedAsync(processedA, ct: ct).ConfigureAwait(false);

        var before = (await run.InboxRowsAsync(ct: ct).ConfigureAwait(false)).ToDictionary(static p => p.Key, static p => StoreRun.Fingerprint(p.Value));
        const string reason = "Parked by an operator: tenant A is de-provisioned.";
        int parked;
        var scope = run.Host.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            parked = await run.Keyed<IInboxAdminStore>(scope).DeadLetterPendingAsync("A", reason, ct).ConfigureAwait(false);
        }

        run.Expect(parked == 2, "the tenant's two unclaimed waiting rows parked, one per consumer", $"{parked}");
        var rows = await run.InboxRowsAsync(ct: ct).ConfigureAwait(false);
        foreach (var (row, retries) in new[] { (waitingXA, 3), (waitingYA, 1) })
        {
            var r = rows[row.RowId];
            run.Expect(
                r.Status == InboxMessageStatus.Failed && r.DeadLettered && r.ErrorMessage == reason && r.ProcessedAtUtc == run.Now && r.RetryCount == retries,
                $"row {row.RowId} ({row.ConsumerType}): dead-lettered, the reason, processed now, retry count {retries} kept",
                $"{StoreRun.Fingerprint(r)}, processed {r.ProcessedAtUtc:O}");
        }

        foreach (var row in new[] { claimedA, deadA, processedA, waitingB, waitingNone })
        {
            run.Expect(StoreRun.Fingerprint(rows[row.RowId]) == before[row.RowId], $"row {row.RowId} (tenant {row.TenantId ?? "none"}) not written: {before[row.RowId]}", StoreRun.Fingerprint(rows[row.RowId]));
        }
    }

    private static async Task RequeueAsync(StoreRun run, CancellationToken ct)
    {
        var dead = Failed(run, X, "A", 2);
        dead.DeadLettered = true;
        dead.RetryCount = 5;
        dead.ErrorMessage = "poison";
        dead.ProcessedAtUtc = run.Now;
        var waiting = Failed(run, Y, "A", 1);
        await run.InsertFailedAsync([dead, waiting], ct: ct).ConfigureAwait(false);
        var waitingBefore = StoreRun.Fingerprint((await run.InboxRowsAsync(ct: ct).ConfigureAwait(false))[waiting.RowId]);

        bool requeued, refused;
        var scope = run.Host.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var admin = run.Keyed<IInboxAdminStore>(scope);
            requeued = await admin.RequeueAsync(KeyOf(dead), ct).ConfigureAwait(false);
            refused = !await admin.RequeueAsync(KeyOf(waiting), ct).ConfigureAwait(false);
        }

        run.Expect(requeued && refused, "true for the dead-lettered row, false for the waiting one", $"dead-lettered {requeued}, waiting {!refused}");
        var rows = await run.InboxRowsAsync(ct: ct).ConfigureAwait(false);
        var r = rows[dead.RowId];
        run.Expect(
            !r.DeadLettered && r.RetryCount == 0 && r.NextRetryAtUtc is null && r.ErrorMessage is null && r.ClaimToken is null,
            "the requeued row not dead-lettered, retry count, next attempt, error and token cleared",
            StoreRun.Fingerprint(r));
        run.Expect(StoreRun.Fingerprint(rows[waiting.RowId]) == waitingBefore, $"the waiting row not written: {waitingBefore}", StoreRun.Fingerprint(rows[waiting.RowId]));

        var claim = await run.ClaimInboxAsync(10, InboxClaimExclusions.None, ct: ct).ConfigureAwait(false);
        run.ExpectSame([dead.RowId, waiting.RowId], claim.Messages.Select(static m => m.RowId), "the requeued row claimable again, with the waiting one");
    }

    private static async Task DeadLetteredAsync(StoreRun run, CancellationToken ct)
    {
        InboxMessage Dead(string consumer, string? tenant, int secondsAgo)
        {
            var row = Failed(run, consumer, tenant, secondsAgo);
            row.DeadLettered = true;
            row.ProcessedAtUtc = run.Now;
            return row;
        }

        // Received, and occurred, in that order: "oldest first" has one answer.
        var deadA = Dead(X, "A", 4);
        var deadNone = Dead(Y, null, 3);
        var deadB = Dead(X, "B", 2);
        await run.InsertFailedAsync([deadA, deadNone, deadB, Failed(run, Y, "A", 1)], ct: ct).ConfigureAwait(false);

        var scope = run.Host.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var admin = run.Keyed<IInboxAdminStore>(scope);
            run.ExpectSame([deadA.RowId, deadNone.RowId, deadB.RowId], (await admin.GetDeadLetteredAsync(10, null, ct).ConfigureAwait(false)).Select(static m => m.RowId), "every tenant's dead-lettered rows for null, a row with no tenant included");
            run.ExpectSame([deadA.RowId], (await admin.GetDeadLetteredAsync(10, "A", ct).ConfigureAwait(false)).Select(static m => m.RowId), "tenant A's dead-lettered row");
            var oldest = (await admin.GetDeadLetteredAsync(2, null, ct).ConfigureAwait(false)).Select(static m => m.RowId.ToString()).ToList();
            string[] expected = [deadA.RowId.ToString(), deadNone.RowId.ToString()];
            run.Expect(oldest.SequenceEqual(expected, StringComparer.Ordinal), $"a batch of 2 of the 3: the two oldest, oldest first [{string.Join(", ", expected)}]", $"[{string.Join(", ", oldest)}]");
        }
    }

    private static async Task RetentionAsync(StoreRun run, CancellationToken ct)
    {
        var oldNone = Processed(run, X, null, 5);
        var oldA = Processed(run, X, "A", 4);
        var oldB = Processed(run, Y, "B", 3);
        foreach (var row in new[] { oldNone, oldA, oldB })
        {
            await run.CommitProcessedAsync(row, ct: ct).ConfigureAwait(false);
        }

        var deadOld = Failed(run, Y, null, 2);
        deadOld.DeadLettered = true;
        deadOld.ProcessedAtUtc = run.Now;
        var waitingOld = Failed(run, X, "A", 1);
        await run.InsertFailedAsync([deadOld, waitingOld], ct: ct).ConfigureAwait(false);
        run.Time.Advance(TimeSpan.FromDays(39));
        var recent = Processed(run, X, null, 2);
        await run.CommitProcessedAsync(recent, ct: ct).ConfigureAwait(false);

        // Received before the cut, processed after it: retention reads the processing time, not the arrival.
        var lateProcessed = Processed(run, Y, "A", (int)TimeSpan.FromDays(35).TotalSeconds);
        await run.CommitProcessedAsync(lateProcessed, ct: ct).ConfigureAwait(false);
        var waiting = Failed(run, Y, "A", 1);
        await run.InsertFailedAsync([waiting], ct: ct).ConfigureAwait(false);
        run.Time.Advance(TimeSpan.FromDays(1));
        var cut = run.Now - TimeSpan.FromDays(30);

        int ofA, ofEvery;
        var scope = run.Host.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var retention = run.Keyed<IInboxRetentionStore>(scope);
            ofA = await retention.DeleteProcessedAsync(cut, "A", ct).ConfigureAwait(false);
            ofEvery = await retention.DeleteProcessedAsync(cut, null, ct).ConfigureAwait(false);
        }

        run.Expect(ofA == 1 && ofEvery == 2, "tenant A's old processed row, then every other tenant's", $"{ofA} for A, then {ofEvery} for every tenant");
        run.ExpectSame([deadOld.RowId, waitingOld.RowId, recent.RowId, lateProcessed.RowId, waiting.RowId], (await run.InboxRowsAsync(ct: ct).ConfigureAwait(false)).Keys, "the rows retention keeps: dead-lettered, waiting since before the cut, recent, received before the cut and processed after it, waiting");
    }
}
