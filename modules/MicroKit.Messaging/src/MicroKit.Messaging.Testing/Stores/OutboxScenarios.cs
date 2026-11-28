namespace MicroKit.Messaging.Testing;

/// <summary>The outbox half of the store conformance: the writer, the claim, its filters, settlement, admin, retention.</summary>
internal static class OutboxScenarios
{
    public static IEnumerable<ConformanceScenario<IMessageStoreFixture>> All()
    {
        yield return StoreScenario.Create(
            "OutboxWriter_EnlistsWithoutSaving_AndTheCommitWritesEveryColumn",
            "IOutboxWriter enlists rows in the scope's unit of work and saves nothing; the host's commit writes every column as enlisted, and rows of one contract coexist.",
            EnlistsWithoutSavingAsync);
        yield return StoreScenario.Create(
            "OutboxClaim_ClaimsOnlyDispatchableRows",
            "A claim returns the pending rows whose next attempt has come, and never a published, dead-lettered, not-yet-due or leased row.",
            ClaimsOnlyDispatchableAsync);
        yield return StoreScenario.Create(
            "OutboxClaim_StampsStatusLeaseAndTokenOnEveryClaimedRow",
            "Every row a claim returns is Processing, carries the claim's token and a lease ending at now plus the lock duration, in the store as in the result.",
            StampsAsync);
        yield return StoreScenario.Create(
            "OutboxClaim_IsBoundedByTheBatchSize_AndTakesTheOldestByCreatedAtUtc",
            "A claim returns at most batchSize rows, the oldest by CreatedAtUtc first — the dispatch order — never ordered by OccurredOnUtc.",
            BoundedAndOldestAsync);
        yield return StoreScenario.Create(
            "OutboxClaim_AnExpiredLeaseIsReclaimed_ALiveOneIsNot",
            "A claimed row is not claimed again while its lease runs, and is reclaimed under a new token once it has expired.",
            LeaseAsync);
        yield return StoreScenario.Create(
            "OutboxClaim_ConcurrentClaimsAreDisjoint_BoundedAndLoseNothing",
            "Claims running in parallel on one store never return the same row twice, never exceed their batch size, and together return every row.",
            ConcurrentAsync);
        yield return StoreScenario.Create(
            "OutboxClaim_OneRowRacedByManyClaims_IsWonExactlyOnce",
            "When many claims race for one row, exactly one of them returns it.",
            RaceAsync);
        yield return StoreScenario.Create(
            "OutboxClaim_ATenantListedForAnEndpoint_IsNeitherClaimedNorWrittenThere_AndIsClaimedOnTheOther",
            "A tenant listed for one endpoint has its rows of that endpoint neither claimed nor written — status, next attempt, token, lease and retry count unchanged — and its rows of the other endpoint claimed.",
            TenantListsAsync);
        yield return StoreScenario.Create(
            "OutboxClaim_ARowWithNoTenant_IsNeverLeftOutByATenantList",
            "A row whose TenantId is null is never left out by a tenant list, whatever the provider's or the host's null semantics.",
            NullTenantAsync);
        yield return StoreScenario.Create(
            "OutboxClaim_EmptyTenantLists_ClaimExactlyWhatNoFilterClaims",
            "Empty tenant lists and no excluded endpoint leave nothing out: the claim returns every claimable row.",
            EmptyListsAsync);
        yield return StoreScenario.Create(
            "OutboxClaim_AnExcludedEndpointsRows_AreNeitherClaimedNorWritten_AndAnUnroutableRowIsNeverLeftOut",
            "The rows of an excluded endpoint are neither claimed nor written, and a row whose endpoint is neither the transport nor the local endpoint is never left out.",
            EndpointsAsync);
        yield return StoreScenario.Create(
            "OutboxSettlement_WritesEveryOutcomeKind",
            "ApplyOutcomesAsync settles every outcome kind as the SPI defines it — Published, Retry, DeadLetter, Released, Deferred — and returns the rows it wrote.",
            EveryOutcomeAsync);
        yield return StoreScenario.Create(
            "OutboxSettlement_WithAStaleToken_WritesNothing",
            "A settlement under a claim token the row no longer carries writes nothing and counts nothing, whatever the outcome.",
            StaleTokenAsync);
        yield return StoreScenario.Create(
            "OutboxSettlement_ReportsOnlyTheRowsItWrote",
            "ApplyOutcomesAsync returns the rows it actually wrote: a row reclaimed by another claim, or one its claim has released, is neither written nor counted.",
            PartialAsync);
        yield return StoreScenario.Create(
            "OutboxSettlement_ASettledRowIsNotClaimedAgainAfterItsLease",
            "A settled row clears its token and lease, and is not claimed again once its former lease has passed.",
            SettledNotReclaimedAsync);
        yield return StoreScenario.Create(
            "OutboxDeadLetterPending_ParksOnlyTheTenantsUnclaimedPendingRows",
            "DeadLetterPendingAsync dead-letters only the tenant's pending rows that no claim holds, records the reason and keeps their retry count; claimed, published, dead-lettered rows and other tenants' are not written.",
            DeadLetterPendingAsync);
        yield return StoreScenario.Create(
            "OutboxRequeue_BringsADeadLetteredRowBack_AndRefusesAnyOther",
            "RequeueAsync puts a dead-lettered row back to Pending with its retry count and error cleared, claimable again, and returns false for a row that is not dead-lettered.",
            RequeueAsync);
        yield return StoreScenario.Create(
            "OutboxDeadLettered_ListsByTenant_OldestFirst",
            "GetDeadLetteredAsync lists dead-lettered rows only — every tenant's for null, one tenant's when named — oldest first, within its batch size.",
            DeadLetteredAsync);
        yield return StoreScenario.Create(
            "OutboxRetention_DeletesOnlyPublishedRowsOlderThanTheCut_ForTheTenantAsked",
            "DeleteProcessedAsync deletes only published rows processed before the cut — whenever they were created — of the tenant named or of every tenant for null, and never an unpublished row — one created before the cut, or dead-lettered before it and requeued, included.",
            RetentionAsync);
    }

    // ---------- the writer ----------

    private static async Task EnlistsWithoutSavingAsync(StoreRun run, CancellationToken ct)
    {
        var now = run.Now;
        var first = StoreRun.TransportRow("A", now.AddSeconds(-4));
        first.Headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["x-origin"] = "checkout", ["x-lang"] = "fr" };
        first.OccurredOnUtc = now.AddMinutes(-10);
        first.CausationId = CausationId.New();
        first.TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
        var sameContract = StoreRun.TransportRow("A", now.AddSeconds(-3));
        var local = StoreRun.EndpointRow(OutboxMessage.LocalEndpoint, null, now.AddSeconds(-2));
        var localToo = StoreRun.EndpointRow(OutboxMessage.LocalEndpoint, "B", now.AddSeconds(-1));
        OutboxMessage[] enlisted = [first, sameContract, local, localToo];

        var scope = run.Host.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var writer = run.Keyed<IOutboxWriter>(scope);
            await writer.AddAsync(first, ct).ConfigureAwait(false);
            await writer.AddBatchAsync([sameContract, local, localToo], ct).ConfigureAwait(false);

            var before = await run.Host.ReadOutboxAsync(null, ct).ConfigureAwait(false);
            run.Expect(before.Count == 0, "no row readable before the host commits", $"{before.Count} row(s) readable");

            await run.Host.CommitAsync(scope.ServiceProvider, ct).ConfigureAwait(false);
        }

        var rows = await run.OutboxRowsAsync(ct: ct).ConfigureAwait(false);
        run.ExpectSame(enlisted.Select(static r => r.Id), rows.Keys, "the committed rows");
        foreach (var expected in enlisted)
        {
            var actual = rows[expected.Id];
            var differences = Differences(expected, actual);
            run.Expect(differences.Count == 0, $"row {expected.Id} as enlisted", string.Join("; ", differences));
        }
    }

    private static List<string> Differences(OutboxMessage e, OutboxMessage a)
    {
        var d = new List<string>();
        void Check<T>(string name, T expected, T actual)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                d.Add($"{name} {actual?.ToString() ?? "<null>"} instead of {expected?.ToString() ?? "<null>"}");
            }
        }

        Check(nameof(e.TenantId), e.TenantId, a.TenantId);
        Check(nameof(e.Endpoint), e.Endpoint, a.Endpoint);
        Check(nameof(e.ContractName), e.ContractName, a.ContractName);
        Check(nameof(e.Source), e.Source, a.Source);
        Check(nameof(e.EventType), e.EventType, a.EventType);
        Check(nameof(e.Payload), e.Payload, a.Payload);
        Check(nameof(e.Status), e.Status, a.Status);
        Check(nameof(e.RetryCount), e.RetryCount, a.RetryCount);
        Check(nameof(e.OccurredOnUtc), e.OccurredOnUtc, a.OccurredOnUtc);
        Check(nameof(e.CreatedAtUtc), e.CreatedAtUtc, a.CreatedAtUtc);
        Check(nameof(e.TraceParent), e.TraceParent, a.TraceParent);
        Check(nameof(e.ProcessedAtUtc), e.ProcessedAtUtc, a.ProcessedAtUtc);
        Check(nameof(e.LockedUntilUtc), e.LockedUntilUtc, a.LockedUntilUtc);
        Check(nameof(e.ClaimToken), e.ClaimToken, a.ClaimToken);
        Check(nameof(e.NextRetryAtUtc), e.NextRetryAtUtc, a.NextRetryAtUtc);
        Check(nameof(e.ErrorMessage), e.ErrorMessage, a.ErrorMessage);
        Check(nameof(e.DeadLettered), e.DeadLettered, a.DeadLettered);
        Check(nameof(e.CorrelationId), e.CorrelationId, a.CorrelationId);
        Check(nameof(e.CausationId), e.CausationId, a.CausationId);
        var expectedHeaders = Render(e.Headers);
        var actualHeaders = Render(a.Headers);
        Check(nameof(e.Headers), expectedHeaders, actualHeaders);
        return d;

        static string Render(IReadOnlyDictionary<string, string>? headers) => headers is null || headers.Count == 0
            ? "<none>"
            : string.Join(",", headers.OrderBy(static h => h.Key, StringComparer.Ordinal).Select(static h => $"{h.Key}={h.Value}"));
    }

    // ---------- the claim ----------

    private static async Task ClaimsOnlyDispatchableAsync(StoreRun run, CancellationToken ct)
    {
        var t = run.Now;
        var published = StoreRun.TransportRow(null, t.AddSeconds(-10));
        var dead = StoreRun.TransportRow(null, t.AddSeconds(-9));
        var notYet = StoreRun.TransportRow(null, t.AddSeconds(-8));
        var leased = StoreRun.TransportRow(null, t.AddSeconds(-7));
        var due = StoreRun.TransportRow(null, t.AddSeconds(-6));
        var pending = StoreRun.TransportRow("A", t.AddSeconds(-5));

        await run.SeedSettledOutboxAsync(published, static m => OutboxOutcome.Published(m.Id), ct: ct).ConfigureAwait(false);
        await run.SeedSettledOutboxAsync(dead, static m => OutboxOutcome.DeadLetter(m.Id, 5, "poison"), ct: ct).ConfigureAwait(false);
        await run.SeedSettledOutboxAsync(notYet, m => OutboxOutcome.Retry(m.Id, 1, t.AddMinutes(5), "transient"), ct: ct).ConfigureAwait(false);
        await run.EnlistAsync([leased], ct: ct).ConfigureAwait(false);
        var lease = await run.ClaimOutboxAsync(100, ct: ct).ConfigureAwait(false);
        run.Expect(lease.Count == 1 && lease.Messages[0].Id == leased.Id, "seeding: the leased row is claimed alone", $"{lease.Count} row(s)");
        await run.SeedSettledOutboxAsync(due, m => OutboxOutcome.Retry(m.Id, 1, t, "transient"), ct: ct).ConfigureAwait(false);
        await run.EnlistAsync([pending], ct: ct).ConfigureAwait(false);

        var claim = await run.ClaimOutboxAsync(100, ct: ct).ConfigureAwait(false);
        run.ExpectSame([due.Id, pending.Id], claim.Messages.Select(static m => m.Id), "the dispatchable rows: the due retry and the pending row");
    }

    private static async Task StampsAsync(StoreRun run, CancellationToken ct)
    {
        var t = run.Now;
        OutboxMessage[] rows = [StoreRun.TransportRow("A", t.AddSeconds(-3)), StoreRun.TransportRow(null, t.AddSeconds(-2)), StoreRun.EndpointRow(OutboxMessage.LocalEndpoint, "B", t.AddSeconds(-1))];
        await run.EnlistAsync(rows, ct: ct).ConfigureAwait(false);

        var claim = await run.ClaimOutboxAsync(10, ct: ct).ConfigureAwait(false);
        run.Expect(claim.Count == 3 && claim.Token != Guid.Empty, "three rows under a token", $"{claim.Count} row(s), token {claim.Token}");
        var expiry = t + StoreRun.Lease;
        var stored = await run.OutboxRowsAsync(ct: ct).ConfigureAwait(false);
        foreach (var (where, row) in claim.Messages.Select(static m => ("returned", m)).Concat(stored.Values.Select(static m => ("stored", m))))
        {
            run.Expect(
                row.Status == OutboxMessageStatus.Processing && row.ClaimToken == claim.Token && row.LockedUntilUtc == expiry,
                $"{where} row {row.Id}: Processing, token {claim.Token}, lease until {expiry:O}",
                $"{row.Status}, token {row.ClaimToken}, lease until {row.LockedUntilUtc:O}");
        }
    }

    private static async Task BoundedAndOldestAsync(StoreRun run, CancellationToken ct)
    {
        var t = run.Now;

        // Created oldest first, occurred in the opposite order: a claim ordering on OccurredOnUtc takes the newest.
        var rows = Enumerable.Range(0, 12).Select(i =>
        {
            var row = StoreRun.TransportRow(i % 2 == 0 ? "A" : null, t.AddSeconds(-12 + i));
            row.OccurredOnUtc = t.AddMinutes(-i);
            return row;
        }).ToList();
        await run.EnlistAsync([.. Enumerable.Reverse(rows)], ct: ct).ConfigureAwait(false);

        var first = await run.ClaimOutboxAsync(5, ct: ct).ConfigureAwait(false);
        var expected = rows.Take(5).Select(static r => r.Id.ToString()).ToList();
        var observed = first.Messages.Select(static m => m.Id.ToString()).ToList();
        run.Expect(expected.SequenceEqual(observed, StringComparer.Ordinal), $"the five oldest by CreatedAtUtc, in that order: [{string.Join(", ", expected)}]", $"[{string.Join(", ", observed)}]");

        var rest = await run.ClaimOutboxAsync(12, ct: ct).ConfigureAwait(false);
        expected = rows.Skip(5).Select(static r => r.Id.ToString()).ToList();
        observed = rest.Messages.Select(static m => m.Id.ToString()).ToList();
        run.Expect(expected.SequenceEqual(observed, StringComparer.Ordinal), $"the seven left, oldest first: [{string.Join(", ", expected)}]", $"[{string.Join(", ", observed)}]");
    }

    private static async Task LeaseAsync(StoreRun run, CancellationToken ct)
    {
        var row = StoreRun.TransportRow("A", run.Now.AddSeconds(-1));
        await run.EnlistAsync([row], ct: ct).ConfigureAwait(false);
        var first = await run.ClaimOutboxAsync(10, ct: ct).ConfigureAwait(false);
        run.Expect(first.Count == 1, "the row claimed", $"{first.Count} row(s)");

        run.Time.Advance(StoreRun.Lease - TimeSpan.FromSeconds(1));
        var during = await run.ClaimOutboxAsync(10, ct: ct).ConfigureAwait(false);
        run.Expect(during.Count == 0, "nothing claimed while the lease runs", $"{during.Count} row(s) claimed one second before it ends");

        run.Time.Advance(TimeSpan.FromSeconds(2));
        var after = await run.ClaimOutboxAsync(10, ct: ct).ConfigureAwait(false);
        run.Expect(
            after.Count == 1 && after.Token != first.Token && after.Messages[0].ClaimToken == after.Token
                && after.Messages[0].LockedUntilUtc == run.Now + StoreRun.Lease,
            "the row reclaimed under a new token, its lease restarted",
            $"{after.Count} row(s), token {after.Token} (first {first.Token})");
    }

    private static async Task ConcurrentAsync(StoreRun run, CancellationToken ct)
    {
        const int rowCount = 200;
        const int claimers = 8;
        const int batchSize = 10;
        var created = run.Now.AddSeconds(-1);

        // One creation instant for every row: every claimer competes for the same candidates.
        var rows = Enumerable.Range(0, rowCount).Select(i => StoreRun.TransportRow(i % 3 == 0 ? null : "A", created)).ToList();
        await run.EnlistAsync(rows, ct: ct).ConfigureAwait(false);

        // Rounds: the claims of a round are released together, and each is held, in its scope, until every claim
        // of the round has returned — the window in which a claim that did not exclude the others would overlap.
        var claimed = new List<MessageId>();
        var sizes = new List<(int Claimed, int Written)>();
        for (var round = 0; round <= (rowCount / claimers) + 1; round++)
        {
            var scopes = Enumerable.Range(0, claimers).Select(_ => run.Host.Services.CreateAsyncScope()).ToArray();
            try
            {
                var stores = scopes.Select(run.Keyed<IOutboxProcessorStore>).ToArray();
                var claims = await StoreRun.RaceAsync(
                    claimers,
                    i => run.RacingAsync("ClaimBatchAsync", () => stores[i].ClaimBatchAsync(batchSize, StoreRun.Lease, OutboxEndpoints.None, [], [], ct).AsTask(), ct),
                    ct).ConfigureAwait(false);
                var inRound = claims.SelectMany(static c => c.Messages.Select(static m => m.Id)).ToList();
                var overlap = inRound.Concat(claimed).GroupBy(static id => id).Where(static g => g.Count() > 1).Select(static g => g.Key).ToList();
                run.Expect(overlap.Count == 0, "no row returned by two claims", $"{overlap.Count} row(s) returned twice in round {round}: [{string.Join(", ", overlap.Take(5))}…]");
                claimed.AddRange(inRound);
                if (inRound.Count == 0)
                {
                    // A store may answer a contended claim with nothing: only a claim of its own says nothing is left.
                    var (alone, settled) = await run.ClaimAndSettleOutboxAsync(rowCount, static m => OutboxOutcome.Published(m.Id), ct: ct).ConfigureAwait(false);
                    var overlapAlone = alone.Messages.Select(static m => m.Id).Where(claimed.Contains).ToList();
                    run.Expect(overlapAlone.Count == 0, "no row returned by two claims", $"{overlapAlone.Count} row(s) claimed again after their round");
                    claimed.AddRange(alone.Messages.Select(static m => m.Id));
                    if (alone.Count == 0)
                    {
                        break;
                    }

                    run.Expect(settled == alone.Count, "each claim's settlement writes every row it claimed", $"{settled}/{alone.Count}");
                    continue;
                }

                var written = await Task.WhenAll(claims.Select((c, i) => c.Count == 0
                    ? Task.FromResult(0)
                    : run.RacingAsync("ApplyOutcomesAsync", () => stores[i].ApplyOutcomesAsync(c.Token, [.. c.Messages.Select(static m => OutboxOutcome.Published(m.Id))], ct).AsTask(), ct))).ConfigureAwait(false);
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

        run.ExpectSame(rows.Select(static r => r.Id), claimed, "every row claimed, once");
        run.Expect(sizes.All(static s => s.Claimed <= batchSize), $"no claim over {batchSize} rows", $"claims of [{string.Join(", ", sizes.Select(static s => s.Claimed))}]");
        run.Expect(sizes.All(static s => s.Written == s.Claimed), "each claim's settlement writes every row it claimed", $"[{string.Join(", ", sizes.Select(static s => $"{s.Written}/{s.Claimed}"))}]");
        var stored = await run.OutboxRowsAsync(ct: ct).ConfigureAwait(false);
        var unpublished = stored.Values.Count(static r => r.Status != OutboxMessageStatus.Published);
        run.Expect(unpublished == 0, "every row published", $"{unpublished} row(s) not published");
    }

    private static async Task RaceAsync(StoreRun run, CancellationToken ct)
    {
        await run.EnlistAsync([StoreRun.TransportRow("A", run.Now.AddSeconds(-1))], ct: ct).ConfigureAwait(false);

        var counts = await run.RaceInScopesAsync<IOutboxProcessorStore, int>(
            16,
            async store => (await run.RacingAsync("ClaimBatchAsync", () => store.ClaimBatchAsync(10, StoreRun.Lease, OutboxEndpoints.None, [], [], ct).AsTask(), ct).ConfigureAwait(false)).Count,
            ct).ConfigureAwait(false);

        run.Expect(counts.Count(static c => c == 1) == 1 && counts.Count(static c => c == 0) == 15, "one of 16 claims wins the row, 15 win nothing", $"claims of [{string.Join(", ", counts)}]");
    }

    // ---------- the filters ----------

    private static async Task<Dictionary<string, OutboxMessage>> SeedTenantRowsAsync(StoreRun run, CancellationToken ct)
    {
        var t = run.Now;
        var rows = new Dictionary<string, OutboxMessage>(StringComparer.Ordinal)
        {
            ["transport:A"] = StoreRun.TransportRow("A", t.AddSeconds(-6)),
            ["transport:B"] = StoreRun.TransportRow("B", t.AddSeconds(-5)),
            ["transport:-"] = StoreRun.TransportRow(null, t.AddSeconds(-4)),
            ["local:A"] = StoreRun.EndpointRow(OutboxMessage.LocalEndpoint, "A", t.AddSeconds(-3)),
            ["local:B"] = StoreRun.EndpointRow(OutboxMessage.LocalEndpoint, "B", t.AddSeconds(-2)),
            ["local:-"] = StoreRun.EndpointRow(OutboxMessage.LocalEndpoint, null, t.AddSeconds(-1)),
        };
        await run.EnlistAsync([.. rows.Values], ct: ct).ConfigureAwait(false);
        return rows;
    }

    /// <summary>One claim under the filters: what it returns, and every row it leaves out unwritten. Released after.</summary>
    private static async Task FilterCaseAsync(
        StoreRun run,
        Dictionary<string, OutboxMessage> rows,
        OutboxEndpoints excluded,
        IReadOnlyList<string> transportTenants,
        IReadOnlyList<string> localTenants,
        IReadOnlyList<string> expected,
        CancellationToken ct)
    {
        var label = $"excluded {excluded}, transport tenants [{string.Join(",", transportTenants)}], local tenants [{string.Join(",", localTenants)}]";
        var before = (await run.OutboxRowsAsync(ct: ct).ConfigureAwait(false)).ToDictionary(static p => p.Key, static p => StoreRun.Fingerprint(p.Value));
        var (claim, written) = await run.ClaimAndSettleOutboxAsync(100, static m => OutboxOutcome.Released(m.Id), excluded, transportTenants, localTenants, ct: ct).ConfigureAwait(false);
        var byId = rows.ToDictionary(static p => p.Value.Id, static p => p.Key);
        run.ExpectSame(expected, claim.Messages.Select(m => byId.GetValueOrDefault(m.Id, m.Id.ToString())), $"the rows claimed with {label}");
        run.Expect(written == claim.Count, $"the claimed rows released ({label})", $"{written} of {claim.Count} written");

        var after = await run.OutboxRowsAsync(ct: ct).ConfigureAwait(false);
        foreach (var (key, row) in rows)
        {
            if (!expected.Contains(key) && StoreRun.Fingerprint(after[row.Id]) != before[row.Id])
            {
                throw run.Fail($"row {key}, left out with {label}, not written: {before[row.Id]}", StoreRun.Fingerprint(after[row.Id]));
            }
        }
    }

    private static async Task TenantListsAsync(StoreRun run, CancellationToken ct)
    {
        var rows = await SeedTenantRowsAsync(run, ct).ConfigureAwait(false);
        await FilterCaseAsync(run, rows, OutboxEndpoints.None, ["A"], [], ["transport:B", "transport:-", "local:A", "local:B", "local:-"], ct).ConfigureAwait(false);
        await FilterCaseAsync(run, rows, OutboxEndpoints.None, [], ["A"], ["transport:A", "transport:B", "transport:-", "local:B", "local:-"], ct).ConfigureAwait(false);
        await FilterCaseAsync(run, rows, OutboxEndpoints.None, ["A", "C"], [], ["transport:B", "transport:-", "local:A", "local:B", "local:-"], ct).ConfigureAwait(false);
        await FilterCaseAsync(run, rows, OutboxEndpoints.None, ["A", "B"], ["A"], ["transport:-", "local:B", "local:-"], ct).ConfigureAwait(false);
        await FilterCaseAsync(run, rows, OutboxEndpoints.Transport, [], ["B"], ["local:A", "local:-"], ct).ConfigureAwait(false);
    }

    private static async Task NullTenantAsync(StoreRun run, CancellationToken ct)
    {
        var rows = await SeedTenantRowsAsync(run, ct).ConfigureAwait(false);
        await FilterCaseAsync(run, rows, OutboxEndpoints.None, ["A", "B"], ["A", "B"], ["transport:-", "local:-"], ct).ConfigureAwait(false);
        await FilterCaseAsync(run, rows, OutboxEndpoints.None, ["A"], [], ["transport:B", "transport:-", "local:A", "local:B", "local:-"], ct).ConfigureAwait(false);
        await FilterCaseAsync(run, rows, OutboxEndpoints.Local, ["B"], [], ["transport:A", "transport:-"], ct).ConfigureAwait(false);
    }

    private static async Task EmptyListsAsync(StoreRun run, CancellationToken ct)
    {
        var rows = await SeedTenantRowsAsync(run, ct).ConfigureAwait(false);
        await FilterCaseAsync(run, rows, OutboxEndpoints.None, [], [], [.. rows.Keys], ct).ConfigureAwait(false);
    }

    private static async Task EndpointsAsync(StoreRun run, CancellationToken ct)
    {
        var t = run.Now;

        // "kafka" sorts before "local" and "rabbitmq" after it: a range exclusion around "local" must keep both.
        var rows = new Dictionary<string, OutboxMessage>(StringComparer.Ordinal)
        {
            ["transport"] = StoreRun.TransportRow(null, t.AddSeconds(-4)),
            ["local"] = StoreRun.EndpointRow(OutboxMessage.LocalEndpoint, null, t.AddSeconds(-3)),
            ["rabbitmq"] = StoreRun.EndpointRow("rabbitmq", null, t.AddSeconds(-2)),
            ["kafka"] = StoreRun.EndpointRow("kafka", "A", t.AddSeconds(-1)),
        };
        await run.EnlistAsync([.. rows.Values], ct: ct).ConfigureAwait(false);
        await FilterCaseAsync(run, rows, OutboxEndpoints.Transport, [], [], ["local", "rabbitmq", "kafka"], ct).ConfigureAwait(false);
        await FilterCaseAsync(run, rows, OutboxEndpoints.Local, [], [], ["transport", "rabbitmq", "kafka"], ct).ConfigureAwait(false);
        await FilterCaseAsync(run, rows, OutboxEndpoints.Transport | OutboxEndpoints.Local, [], [], ["rabbitmq", "kafka"], ct).ConfigureAwait(false);
    }

    // ---------- settlement ----------

    private static async Task EveryOutcomeAsync(StoreRun run, CancellationToken ct)
    {
        var t = run.Now;
        var deferred = StoreRun.TransportRow("A", t.AddSeconds(-7));
        await run.SeedSettledOutboxAsync(deferred, m => OutboxOutcome.Retry(m.Id, 2, t, "schema registry timeout"), ct: ct).ConfigureAwait(false);

        var published = StoreRun.TransportRow("A", t.AddSeconds(-6));
        var retried = StoreRun.TransportRow(null, t.AddSeconds(-5));
        var dead = StoreRun.EndpointRow(OutboxMessage.LocalEndpoint, "B", t.AddSeconds(-4));
        var released = StoreRun.TransportRow("B", t.AddSeconds(-3));
        var deferredNow = StoreRun.EndpointRow(OutboxMessage.LocalEndpoint, null, t.AddSeconds(-2));
        await run.EnlistAsync([published, retried, dead, released, deferredNow], ct: ct).ConfigureAwait(false);

        var outcomes = new Dictionary<MessageId, OutboxOutcome>
        {
            [published.Id] = OutboxOutcome.Published(published.Id),
            [retried.Id] = OutboxOutcome.Retry(retried.Id, 1, t.AddSeconds(4), "transient error"),
            [dead.Id] = OutboxOutcome.DeadLetter(dead.Id, 5, "max retries exceeded"),
            [released.Id] = OutboxOutcome.Released(released.Id),
            [deferred.Id] = OutboxOutcome.Deferred(deferred.Id, t.AddSeconds(5)),
            [deferredNow.Id] = new OutboxOutcome(deferredNow.Id, OutboxOutcomeKind.Deferred, 0, null, null),
        };
        var (claim, written) = await run.ClaimAndSettleOutboxAsync(10, m => outcomes[m.Id], ct: ct).ConfigureAwait(false);
        run.Expect(claim.Count == 6 && written == 6, "six rows claimed and six written", $"{claim.Count} claimed, {written} written");

        var rows = await run.OutboxRowsAsync(ct: ct).ConfigureAwait(false);
        void Row(OutboxMessage seeded, string kind, bool holds, string expected)
        {
            var r = rows[seeded.Id];
            run.Expect(holds, $"{kind}: {expected}", $"{r.Status}, retry {r.RetryCount}, next {r.NextRetryAtUtc:O}, error '{r.ErrorMessage}', processed {r.ProcessedAtUtc:O}, lease {r.LockedUntilUtc:O}, token {r.ClaimToken}, dead-lettered {r.DeadLettered}");
        }

        bool Unleased(OutboxMessage r) => rows[r.Id].ClaimToken is null && rows[r.Id].LockedUntilUtc is null;
        var p = rows[published.Id];
        Row(published, "Published", p.Status == OutboxMessageStatus.Published && p.ProcessedAtUtc == t && Unleased(published), "Published, processed now, lease and token cleared");
        var r1 = rows[retried.Id];
        Row(retried, "Retry", r1.Status == OutboxMessageStatus.Pending && r1.RetryCount == 1 && r1.NextRetryAtUtc == t.AddSeconds(4) && r1.ErrorMessage == "transient error" && Unleased(retried), "Pending, retry 1, next attempt in 4 s, its error, lease and token cleared");
        var d = rows[dead.Id];
        Row(dead, "DeadLetter", d.Status == OutboxMessageStatus.Failed && d.DeadLettered && d.RetryCount == 5 && d.ProcessedAtUtc == t && d.ErrorMessage == "max retries exceeded" && Unleased(dead), "Failed and dead-lettered, retry 5, processed now, its error, lease and token cleared");
        var l = rows[released.Id];
        Row(released, "Released", l.Status == OutboxMessageStatus.Pending && l.RetryCount == 0 && l.NextRetryAtUtc is null && Unleased(released), "Pending, nothing counted, no next attempt, lease and token cleared");
        var f = rows[deferred.Id];
        Row(deferred, "Deferred", f.Status == OutboxMessageStatus.Pending && f.RetryCount == 2 && f.ErrorMessage == "schema registry timeout" && f.NextRetryAtUtc == t.AddSeconds(5) && Unleased(deferred), "Pending, retry count and error kept, next attempt in 5 s, lease and token cleared");
        var n = rows[deferredNow.Id];
        Row(deferredNow, "Deferred with no next attempt", n.Status == OutboxMessageStatus.Pending && n.NextRetryAtUtc is null && Unleased(deferredNow), "Pending and claimable at once, never left claimed");

        var again = await run.ClaimOutboxAsync(10, ct: ct).ConfigureAwait(false);
        run.ExpectSame([released.Id, deferredNow.Id], again.Messages.Select(static m => m.Id), "a claim at the same instant: the released row and the row deferred with no next attempt");
    }

    private static async Task StaleTokenAsync(StoreRun run, CancellationToken ct)
    {
        var row = StoreRun.TransportRow("A", run.Now.AddSeconds(-1));
        await run.EnlistAsync([row], ct: ct).ConfigureAwait(false);

        var stale = run.Host.Services.CreateAsyncScope();
        await using (stale.ConfigureAwait(false))
        {
            var staleStore = run.Keyed<IOutboxProcessorStore>(stale);
            var first = await staleStore.ClaimBatchAsync(10, StoreRun.Lease, OutboxEndpoints.None, [], [], ct).ConfigureAwait(false);
            run.Time.Advance(StoreRun.Lease + TimeSpan.FromMinutes(1));
            var fresh = await run.ClaimOutboxAsync(10, ct: ct).ConfigureAwait(false);
            run.Expect(first.Count == 1 && fresh.Count == 1 && fresh.Token != first.Token, "the expired claim taken over under a new token", $"{first.Count} then {fresh.Count} row(s)");

            int[] written =
            [
                await staleStore.ApplyOutcomesAsync(first.Token, [OutboxOutcome.Published(row.Id)], ct).ConfigureAwait(false),
                await staleStore.ApplyOutcomesAsync(first.Token, [OutboxOutcome.Retry(row.Id, 9, run.Now.AddHours(1), "stale retry")], ct).ConfigureAwait(false),
                await staleStore.ApplyOutcomesAsync(first.Token, [OutboxOutcome.DeadLetter(row.Id, 9, "stale dead letter")], ct).ConfigureAwait(false),
                await staleStore.ApplyOutcomesAsync(first.Token, [OutboxOutcome.Released(row.Id)], ct).ConfigureAwait(false),
                await staleStore.ApplyOutcomesAsync(first.Token, [OutboxOutcome.Deferred(row.Id, run.Now.AddHours(1))], ct).ConfigureAwait(false),
            ];
            run.Expect(written.All(static w => w == 0), "every settlement under the stale token writes nothing", $"wrote [{string.Join(", ", written)}]");

            var r = (await run.OutboxRowsAsync(ct: ct).ConfigureAwait(false))[row.Id];
            run.Expect(
                r.Status == OutboxMessageStatus.Processing && r.ClaimToken == fresh.Token && r.RetryCount == 0 && r.ErrorMessage is null && r.NextRetryAtUtc is null && !r.DeadLettered,
                $"the row still Processing under the new token {fresh.Token}, nothing counted",
                StoreRun.Fingerprint(r));
        }
    }

    private static async Task PartialAsync(StoreRun run, CancellationToken ct)
    {
        var older = StoreRun.TransportRow("A", run.Now.AddSeconds(-2));
        var newer = StoreRun.TransportRow("A", run.Now.AddSeconds(-1));
        await run.EnlistAsync([older, newer], ct: ct).ConfigureAwait(false);

        var first = run.Host.Services.CreateAsyncScope();
        await using (first.ConfigureAwait(false))
        {
            var store = run.Keyed<IOutboxProcessorStore>(first);
            var claim = await store.ClaimBatchAsync(10, StoreRun.Lease, OutboxEndpoints.None, [], [], ct).ConfigureAwait(false);
            run.Time.Advance(StoreRun.Lease + TimeSpan.FromMinutes(1));
            var taken = await run.ClaimOutboxAsync(1, ct: ct).ConfigureAwait(false);
            run.Expect(claim.Count == 2 && taken.Count == 1 && taken.Messages[0].Id == older.Id, "both claimed, then the older reclaimed alone", $"{claim.Count} then {taken.Count} row(s)");

            var written = await store.ApplyOutcomesAsync(claim.Token, [OutboxOutcome.Published(older.Id), OutboxOutcome.Published(newer.Id)], ct).ConfigureAwait(false);
            run.Expect(written == 1, "the settlement reports the one row it wrote", $"{written}");
            var rows = await run.OutboxRowsAsync(ct: ct).ConfigureAwait(false);
            run.Expect(
                rows[newer.Id].Status == OutboxMessageStatus.Published && rows[older.Id].Status == OutboxMessageStatus.Processing && rows[older.Id].ClaimToken == taken.Token,
                "the newer row published, the older still held by the claim that took it over",
                $"newer {rows[newer.Id].Status}, older {rows[older.Id].Status} under {rows[older.Id].ClaimToken}");
        }

        // A row its claim released holds no claim: settling it again under that claim's token writes nothing.
        var released = StoreRun.TransportRow("A", run.Now.AddSeconds(-1));
        await run.EnlistAsync([released], ct: ct).ConfigureAwait(false);
        var second = run.Host.Services.CreateAsyncScope();
        await using (second.ConfigureAwait(false))
        {
            var store = run.Keyed<IOutboxProcessorStore>(second);
            var claim = await store.ClaimBatchAsync(10, StoreRun.Lease, OutboxEndpoints.None, [], [], ct).ConfigureAwait(false);
            run.Expect(claim.Count == 1 && claim.Messages[0].Id == released.Id, "the third row claimed alone, the older still held", $"{claim.Count} row(s)");
            var releasedCount = await store.ApplyOutcomesAsync(claim.Token, [OutboxOutcome.Released(released.Id)], ct).ConfigureAwait(false);
            var before = StoreRun.Fingerprint((await run.OutboxRowsAsync(ct: ct).ConfigureAwait(false))[released.Id]);
            var again = await store.ApplyOutcomesAsync(claim.Token, [OutboxOutcome.Published(released.Id)], ct).ConfigureAwait(false);
            run.Expect(releasedCount == 1 && again == 0, "a settlement under the token of the claim that released its row writes nothing", $"released {releasedCount}, then {again} written");
            var after = StoreRun.Fingerprint((await run.OutboxRowsAsync(ct: ct).ConfigureAwait(false))[released.Id]);
            run.Expect(after == before, $"the released row not written: {before}", after);
        }
    }

    private static async Task SettledNotReclaimedAsync(StoreRun run, CancellationToken ct)
    {
        var published = StoreRun.TransportRow(null, run.Now.AddSeconds(-2));
        var dead = StoreRun.TransportRow(null, run.Now.AddSeconds(-1));
        await run.EnlistAsync([published, dead], ct: ct).ConfigureAwait(false);
        var (claim, written) = await run.ClaimAndSettleOutboxAsync(10, m => m.Id == published.Id ? OutboxOutcome.Published(m.Id) : OutboxOutcome.DeadLetter(m.Id, 1, "boom"), ct: ct).ConfigureAwait(false);
        run.Expect(claim.Count == 2 && written == 2, "two rows claimed and settled", $"{claim.Count} claimed, {written} written");

        run.Time.Advance(StoreRun.Lease + TimeSpan.FromSeconds(1));
        var again = await run.ClaimOutboxAsync(10, ct: ct).ConfigureAwait(false);
        run.Expect(again.Count == 0, "nothing claimed once the former lease has passed", $"{again.Count} row(s) claimed again");

        var rows = await run.OutboxRowsAsync(ct: ct).ConfigureAwait(false);
        var p = rows[published.Id];
        var d = rows[dead.Id];
        run.Expect(p.Status == OutboxMessageStatus.Published && p.ClaimToken is null && p.LockedUntilUtc is null, "the published row with no token or lease", StoreRun.Fingerprint(p));
        run.Expect(d.Status == OutboxMessageStatus.Failed && d.DeadLettered && d.RetryCount == 1 && d.ClaimToken is null && d.LockedUntilUtc is null, "the dead-lettered row with no token or lease", StoreRun.Fingerprint(d));
    }

    // ---------- the operator ----------

    private static async Task DeadLetterPendingAsync(StoreRun run, CancellationToken ct)
    {
        var t = run.Now;
        var publishedA = StoreRun.TransportRow("A", t.AddSeconds(-8));
        var deadA = StoreRun.TransportRow("A", t.AddSeconds(-7));
        var claimedA = StoreRun.TransportRow("A", t.AddSeconds(-6));
        var retriedA = StoreRun.TransportRow("A", t.AddSeconds(-5));
        var pendingA = StoreRun.EndpointRow(OutboxMessage.LocalEndpoint, "A", t.AddSeconds(-4));
        var pendingB = StoreRun.TransportRow("B", t.AddSeconds(-3));
        var pendingNone = StoreRun.TransportRow(null, t.AddSeconds(-2));

        await run.SeedSettledOutboxAsync(publishedA, static m => OutboxOutcome.Published(m.Id), ct: ct).ConfigureAwait(false);
        await run.SeedSettledOutboxAsync(deadA, static m => OutboxOutcome.DeadLetter(m.Id, 0, "earlier"), ct: ct).ConfigureAwait(false);
        await run.EnlistAsync([claimedA], ct: ct).ConfigureAwait(false);
        var held = await run.ClaimOutboxAsync(10, ct: ct).ConfigureAwait(false);
        run.Expect(held.Count == 1, "seeding: the claimed row held alone", $"{held.Count} row(s)");
        await run.SeedSettledOutboxAsync(retriedA, m => OutboxOutcome.Retry(m.Id, 2, t, "retried"), ct: ct).ConfigureAwait(false);
        await run.EnlistAsync([pendingA, pendingB, pendingNone], ct: ct).ConfigureAwait(false);

        var before = (await run.OutboxRowsAsync(ct: ct).ConfigureAwait(false)).ToDictionary(static p => p.Key, static p => StoreRun.Fingerprint(p.Value));
        const string reason = "Parked by an operator: tenant A is de-provisioned.";
        int parked;
        var scope = run.Host.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            parked = await run.Keyed<IOutboxAdminStore>(scope).DeadLetterPendingAsync("A", reason, ct).ConfigureAwait(false);
        }

        run.Expect(parked == 2, "the tenant's two unclaimed pending rows parked", $"{parked}");
        var rows = await run.OutboxRowsAsync(ct: ct).ConfigureAwait(false);
        foreach (var (row, retries) in new[] { (pendingA, 0), (retriedA, 2) })
        {
            var r = rows[row.Id];
            run.Expect(
                r.Status == OutboxMessageStatus.Failed && r.DeadLettered && r.ErrorMessage == reason && r.ProcessedAtUtc == t && r.RetryCount == retries,
                $"row {row.Id}: Failed, dead-lettered, the reason, processed now, retry count {retries} kept",
                $"{StoreRun.Fingerprint(r)}, processed {r.ProcessedAtUtc:O}");
        }

        foreach (var row in new[] { publishedA, deadA, claimedA, pendingB, pendingNone })
        {
            run.Expect(StoreRun.Fingerprint(rows[row.Id]) == before[row.Id], $"row {row.Id} (tenant {row.TenantId ?? "none"}) not written: {before[row.Id]}", StoreRun.Fingerprint(rows[row.Id]));
        }
    }

    private static async Task RequeueAsync(StoreRun run, CancellationToken ct)
    {
        var dead = StoreRun.TransportRow("A", run.Now.AddSeconds(-2));
        var pending = StoreRun.TransportRow("A", run.Now.AddSeconds(-1));
        await run.SeedSettledOutboxAsync(dead, static m => OutboxOutcome.DeadLetter(m.Id, 5, "poison"), ct: ct).ConfigureAwait(false);
        await run.EnlistAsync([pending], ct: ct).ConfigureAwait(false);
        var pendingBefore = StoreRun.Fingerprint((await run.OutboxRowsAsync(ct: ct).ConfigureAwait(false))[pending.Id]);

        bool requeued, refused;
        var scope = run.Host.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var admin = run.Keyed<IOutboxAdminStore>(scope);
            requeued = await admin.RequeueAsync(dead.Id, ct).ConfigureAwait(false);
            refused = !await admin.RequeueAsync(pending.Id, ct).ConfigureAwait(false);
        }

        run.Expect(requeued && refused, "true for the dead-lettered row, false for the pending one", $"dead-lettered {requeued}, pending {!refused}");
        var rows = await run.OutboxRowsAsync(ct: ct).ConfigureAwait(false);
        var r = rows[dead.Id];
        run.Expect(
            r.Status == OutboxMessageStatus.Pending && !r.DeadLettered && r.RetryCount == 0 && r.NextRetryAtUtc is null && r.ErrorMessage is null && r.ClaimToken is null,
            "the requeued row Pending, not dead-lettered, retry count, next attempt, error and token cleared",
            StoreRun.Fingerprint(r));
        run.Expect(StoreRun.Fingerprint(rows[pending.Id]) == pendingBefore, $"the pending row not written: {pendingBefore}", StoreRun.Fingerprint(rows[pending.Id]));

        var claim = await run.ClaimOutboxAsync(10, ct: ct).ConfigureAwait(false);
        run.ExpectSame([dead.Id, pending.Id], claim.Messages.Select(static m => m.Id), "the requeued row claimable again, with the pending one");
    }

    private static async Task DeadLetteredAsync(StoreRun run, CancellationToken ct)
    {
        // Created and occurred in the same order: "oldest first" holds whichever instant a store orders on.
        var t = run.Now;
        var deadA = StoreRun.TransportRow("A", t.AddSeconds(-4));
        var deadNone = StoreRun.TransportRow(null, t.AddSeconds(-3));
        var deadB = StoreRun.EndpointRow(OutboxMessage.LocalEndpoint, "B", t.AddSeconds(-2));
        foreach (var row in new[] { deadA, deadNone, deadB })
        {
            await run.SeedSettledOutboxAsync(row, static m => OutboxOutcome.DeadLetter(m.Id, 5, "poison"), ct: ct).ConfigureAwait(false);
        }

        await run.EnlistAsync([StoreRun.TransportRow("A", t.AddSeconds(-1))], ct: ct).ConfigureAwait(false);

        var scope = run.Host.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var admin = run.Keyed<IOutboxAdminStore>(scope);
            run.ExpectSame([deadA.Id, deadNone.Id, deadB.Id], (await admin.GetDeadLetteredAsync(10, null, ct).ConfigureAwait(false)).Select(static m => m.Id), "every tenant's dead-lettered rows for null, a row with no tenant included");
            run.ExpectSame([deadA.Id], (await admin.GetDeadLetteredAsync(10, "A", ct).ConfigureAwait(false)).Select(static m => m.Id), "tenant A's dead-lettered row");
            run.ExpectSame([deadB.Id], (await admin.GetDeadLetteredAsync(10, "B", ct).ConfigureAwait(false)).Select(static m => m.Id), "tenant B's dead-lettered row");
            var oldest = (await admin.GetDeadLetteredAsync(2, null, ct).ConfigureAwait(false)).Select(static m => m.Id.ToString()).ToList();
            string[] expected = [deadA.Id.ToString(), deadNone.Id.ToString()];
            run.Expect(oldest.SequenceEqual(expected, StringComparer.Ordinal), $"a batch of 2 of the 3: the two oldest, oldest first [{string.Join(", ", expected)}]", $"[{string.Join(", ", oldest)}]");
        }
    }

    private static async Task RetentionAsync(StoreRun run, CancellationToken ct)
    {
        var oldNone = StoreRun.TransportRow(null, run.Now.AddSeconds(-4));
        var oldA = StoreRun.TransportRow("A", run.Now.AddSeconds(-3));
        var oldB = StoreRun.EndpointRow(OutboxMessage.LocalEndpoint, "B", run.Now.AddSeconds(-2));
        var deadOld = StoreRun.TransportRow(null, run.Now.AddSeconds(-1));
        foreach (var row in new[] { oldNone, oldA, oldB })
        {
            await run.SeedSettledOutboxAsync(row, static m => OutboxOutcome.Published(m.Id), ct: ct).ConfigureAwait(false);
        }

        await run.SeedSettledOutboxAsync(deadOld, static m => OutboxOutcome.DeadLetter(m.Id, 5, "poison"), ct: ct).ConfigureAwait(false);

        // Unpublished rows that look old: one created before the cut and never claimed, one dead-lettered before the
        // cut — its processing time then — and requeued since.
        var pendingOld = StoreRun.TransportRow("A", run.Now.AddSeconds(-1));
        var requeuedOld = StoreRun.TransportRow("A", run.Now.AddSeconds(-1));
        await run.SeedSettledOutboxAsync(requeuedOld, static m => OutboxOutcome.DeadLetter(m.Id, 5, "poison"), ct: ct).ConfigureAwait(false);
        run.Time.Advance(TimeSpan.FromDays(29));
        var recent = StoreRun.TransportRow(null, run.Now.AddSeconds(-2));
        await run.SeedSettledOutboxAsync(recent, static m => OutboxOutcome.Published(m.Id), ct: ct).ConfigureAwait(false);

        // Created before the cut, published after it: retention reads the processing time, not the creation.
        var latePublished = StoreRun.TransportRow("A", run.Now.AddDays(-29));
        await run.SeedSettledOutboxAsync(latePublished, static m => OutboxOutcome.Published(m.Id), ct: ct).ConfigureAwait(false);
        await run.EnlistAsync([pendingOld], ct: ct).ConfigureAwait(false);
        var admin = run.Host.Services.CreateAsyncScope();
        await using (admin.ConfigureAwait(false))
        {
            var requeued = await run.Keyed<IOutboxAdminStore>(admin).RequeueAsync(requeuedOld.Id, ct).ConfigureAwait(false);
            run.Expect(requeued, "the old dead-lettered row requeued, pending again", $"{requeued}");
        }

        var pending = StoreRun.TransportRow(null, run.Now.AddSeconds(-1));
        await run.EnlistAsync([pending], ct: ct).ConfigureAwait(false);
        run.Time.Advance(TimeSpan.FromDays(1));
        var cut = run.Now - TimeSpan.FromDays(7);

        int ofA, ofEvery;
        var scope = run.Host.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var retention = run.Keyed<IOutboxRetentionStore>(scope);
            ofA = await retention.DeleteProcessedAsync(cut, "A", ct).ConfigureAwait(false);
            ofEvery = await retention.DeleteProcessedAsync(cut, null, ct).ConfigureAwait(false);
        }

        run.Expect(ofA == 1 && ofEvery == 2, "tenant A's old published row, then every other tenant's", $"{ofA} for A, then {ofEvery} for every tenant");
        run.ExpectSame([deadOld.Id, pendingOld.Id, requeuedOld.Id, recent.Id, latePublished.Id, pending.Id], (await run.OutboxRowsAsync(ct: ct).ConfigureAwait(false)).Keys, "the rows retention keeps: dead-lettered, created before the cut and never claimed, dead-lettered before it and requeued, recent, created before the cut and published after it, pending");
    }
}
