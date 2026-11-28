using System.Collections.Concurrent;
using MicroKit.Messaging.IntegrationTests.Conformance.Ef;

namespace MicroKit.Messaging.IntegrationTests.Conformance.Faulty;

/// <summary>
/// The store conformance's mutants (#135 D8): each the smallest change to the EF store that breaks one
/// obligation of the Spec's Verification, made by decorating its keyed services.
/// </summary>
public static class FaultyStores
{
    /// <summary>A store that ignores its exclusions: every claim leaves nothing out.</summary>
    public const string IgnoresExclusions = "ignores its exclusions";

    /// <summary>A store whose claims overlap: it claims with no lease, so a claimed row is claimable at once.</summary>
    public const string ClaimsOverlap = "claims overlap";

    /// <summary>A store whose settlement ignores the token: it settles under the row's newest token.</summary>
    public const string SettlementIgnoresTheToken = "settlement ignores the token";

    /// <summary>A store whose DeadLetterPendingAsync also parks the tenant's claimed rows.</summary>
    public const string DeadLetterPendingTouchesClaimedRows = "DeadLetterPendingAsync touches claimed rows";

    /// <summary>A store that implements IAsyncDisposable only.</summary>
    public const string OnlyAsyncDisposable = "only implements IAsyncDisposable";

    /// <summary>A store that signals the commit at enlistment, before the rows are committed.</summary>
    public const string SignalsBeforeTheCommit = "signals before the commit";

    public static IReadOnlyList<string> All { get; } =
        [IgnoresExclusions, ClaimsOverlap, SettlementIgnoresTheToken, DeadLetterPendingTouchesClaimedRows, OnlyAsyncDisposable, SignalsBeforeTheCommit];

    /// <summary>The scenarios that name each double's obligation: each must fail.</summary>
    public static IReadOnlyList<string> ScenariosOf(string fault) => fault switch
    {
        IgnoresExclusions =>
        [
            "OutboxClaim_ATenantListedForAnEndpoint_IsNeitherClaimedNorWrittenThere_AndIsClaimedOnTheOther",
            "OutboxClaim_AnExcludedEndpointsRows_AreNeitherClaimedNorWritten_AndAnUnroutableRowIsNeverLeftOut",
            "InboxClaim_AListedPair_IsNeitherClaimedNorWritten_AndTheSameTenantOfAnotherConsumerIsClaimed",
            "InboxClaim_AListedConsumer_LeavesOutOnlyItsRowsWithATenant",
            "InboxClaim_ARowWithNoTenantIsNeverLeftOut_AndAnEmptyTenantIdIsATenant",
        ],
        ClaimsOverlap =>
        [
            "OutboxClaim_ConcurrentClaimsAreDisjoint_BoundedAndLoseNothing",
            "OutboxClaim_OneRowRacedByManyClaims_IsWonExactlyOnce",
            "InboxClaim_ConcurrentClaimsOverAFannedOutQueue_AreDisjointAndBounded",
            "InboxClaim_OneRowRacedByManyClaims_IsWonExactlyOnce",
        ],
        SettlementIgnoresTheToken =>
        [
            "OutboxSettlement_WithAStaleToken_WritesNothing",
            "OutboxSettlement_ReportsOnlyTheRowsItWrote",
            "InboxSettlement_WithAStaleToken_WritesNothing",
        ],
        DeadLetterPendingTouchesClaimedRows =>
        [
            "OutboxDeadLetterPending_ParksOnlyTheTenantsUnclaimedPendingRows",
            "InboxDeadLetterPending_ParksTheTenantsUnclaimedRowsOfEveryConsumer",
        ],
        OnlyAsyncDisposable => ["Stores_AScopeDisposedSynchronously_DoesNotThrow"],
        SignalsBeforeTheCommit => ["CommitSignal_IsCalledOnlyOnceTheRowsAreReadableFromAnotherScope"],
        _ => throw new ArgumentOutOfRangeException(nameof(fault), fault, null),
    };

    /// <summary>The decoration that turns the EF store into the double named <paramref name="fault"/>.</summary>
    public static Action<IServiceCollection, MessageStoreKey> Decoration(string fault) => fault switch
    {
        IgnoresExclusions => static (services, key) =>
        {
            DecorateKeyed<IOutboxProcessorStore>(services, key, static (_, inner) => new ExclusionBlindOutbox(inner));
            DecorateKeyed<IInboxProcessorStore>(services, key, static (_, inner) => new ExclusionBlindInbox(inner));
        },
        ClaimsOverlap => static (services, key) =>
        {
            DecorateKeyed<IOutboxProcessorStore>(services, key, static (_, inner) => new LeaselessOutbox(inner));
            DecorateKeyed<IInboxProcessorStore>(services, key, static (_, inner) => new LeaselessInbox(inner));
        },
        SettlementIgnoresTheToken => static (services, key) =>
        {
            services.AddSingleton<TokenLedger>();
            DecorateKeyed<IOutboxProcessorStore>(services, key, static (sp, inner) => new TokenBlindOutbox(inner, sp.GetRequiredService<TokenLedger>()));
            DecorateKeyed<IInboxProcessorStore>(services, key, static (sp, inner) => new TokenBlindInbox(inner, sp.GetRequiredService<TokenLedger>()));
        },
        DeadLetterPendingTouchesClaimedRows => static (services, key) =>
        {
            DecorateKeyed<IOutboxAdminStore>(services, key, static (sp, inner) => new GreedyOutboxAdmin(inner, sp.GetRequiredService<ConformanceDbContext>(), sp.GetRequiredService<TimeProvider>()));
            DecorateKeyed<IInboxAdminStore>(services, key, static (sp, inner) => new GreedyInboxAdmin(inner, sp.GetRequiredService<ConformanceDbContext>(), sp.GetRequiredService<TimeProvider>()));
        },
        OnlyAsyncDisposable => static (services, key) =>
            DecorateKeyed<IOutboxWriter>(services, key, static (_, inner) => new AsyncOnlyWriter(inner)),
        SignalsBeforeTheCommit => static (services, key) =>
            DecorateKeyed<IOutboxWriter>(services, key, (sp, inner) => new EarlySignalWriter(inner, sp, key)),
        _ => throw new ArgumentOutOfRangeException(nameof(fault), fault, null),
    };

    /// <summary>Replaces the keyed scoped registration of <typeparamref name="T"/> with a decorator over it.</summary>
    private static void DecorateKeyed<T>(IServiceCollection services, MessageStoreKey key, Func<IServiceProvider, T, T> wrap)
        where T : class
    {
        var original = services.Last(d => d.ServiceType == typeof(T) && d.IsKeyedService && Equals(d.ServiceKey, key));
        var factory = original.KeyedImplementationFactory
            ?? throw new InvalidOperationException($"The store registers {typeof(T).Name} without a factory.");
        services.Remove(original);
        services.Add(ServiceDescriptor.KeyedScoped<T>(key, (sp, k) => wrap(sp, (T)factory(sp, k))));
    }

    private sealed class ExclusionBlindOutbox(IOutboxProcessorStore inner) : IOutboxProcessorStore
    {
        public ValueTask<OutboxClaim> ClaimBatchAsync(int batchSize, TimeSpan lockDuration, OutboxEndpoints excluded, IReadOnlyList<string> excludedTransportTenants, IReadOnlyList<string> excludedLocalTenants, CancellationToken ct = default)
            => inner.ClaimBatchAsync(batchSize, lockDuration, OutboxEndpoints.None, [], [], ct);

        public ValueTask<int> ApplyOutcomesAsync(Guid claimToken, IReadOnlyList<OutboxOutcome> outcomes, CancellationToken ct = default)
            => inner.ApplyOutcomesAsync(claimToken, outcomes, ct);
    }

    private sealed class ExclusionBlindInbox(IInboxProcessorStore inner) : IInboxProcessorStore
    {
        public ValueTask<InboxClaim> ClaimBatchAsync(int batchSize, TimeSpan leaseDuration, InboxClaimExclusions excluded, CancellationToken ct = default)
            => inner.ClaimBatchAsync(batchSize, leaseDuration, InboxClaimExclusions.None, ct);

        public ValueTask<int> ApplyOutcomesAsync(Guid claimToken, IReadOnlyList<InboxOutcome> outcomes, CancellationToken ct = default)
            => inner.ApplyOutcomesAsync(claimToken, outcomes, ct);
    }

    private sealed class LeaselessOutbox(IOutboxProcessorStore inner) : IOutboxProcessorStore
    {
        public ValueTask<OutboxClaim> ClaimBatchAsync(int batchSize, TimeSpan lockDuration, OutboxEndpoints excluded, IReadOnlyList<string> excludedTransportTenants, IReadOnlyList<string> excludedLocalTenants, CancellationToken ct = default)
            => inner.ClaimBatchAsync(batchSize, TimeSpan.Zero, excluded, excludedTransportTenants, excludedLocalTenants, ct);

        public ValueTask<int> ApplyOutcomesAsync(Guid claimToken, IReadOnlyList<OutboxOutcome> outcomes, CancellationToken ct = default)
            => inner.ApplyOutcomesAsync(claimToken, outcomes, ct);
    }

    private sealed class LeaselessInbox(IInboxProcessorStore inner) : IInboxProcessorStore
    {
        public ValueTask<InboxClaim> ClaimBatchAsync(int batchSize, TimeSpan leaseDuration, InboxClaimExclusions excluded, CancellationToken ct = default)
            => inner.ClaimBatchAsync(batchSize, TimeSpan.Zero, excluded, ct);

        public ValueTask<int> ApplyOutcomesAsync(Guid claimToken, IReadOnlyList<InboxOutcome> outcomes, CancellationToken ct = default)
            => inner.ApplyOutcomesAsync(claimToken, outcomes, ct);
    }

    /// <summary>The newest claim token each row was given, across every scope of the host.</summary>
    private sealed class TokenLedger
    {
        public ConcurrentDictionary<string, Guid> Newest { get; } = new(StringComparer.Ordinal);
    }

    private sealed class TokenBlindOutbox(IOutboxProcessorStore inner, TokenLedger ledger) : IOutboxProcessorStore
    {
        public async ValueTask<OutboxClaim> ClaimBatchAsync(int batchSize, TimeSpan lockDuration, OutboxEndpoints excluded, IReadOnlyList<string> excludedTransportTenants, IReadOnlyList<string> excludedLocalTenants, CancellationToken ct = default)
        {
            var claim = await inner.ClaimBatchAsync(batchSize, lockDuration, excluded, excludedTransportTenants, excludedLocalTenants, ct);
            foreach (var message in claim.Messages)
            {
                ledger.Newest[message.Id.ToString()] = claim.Token;
            }

            return claim;
        }

        public async ValueTask<int> ApplyOutcomesAsync(Guid claimToken, IReadOnlyList<OutboxOutcome> outcomes, CancellationToken ct = default)
        {
            var written = 0;
            foreach (var group in outcomes.GroupBy(o => ledger.Newest.GetValueOrDefault(o.MessageId.ToString(), claimToken)))
            {
                written += await inner.ApplyOutcomesAsync(group.Key, [.. group], ct);
            }

            return written;
        }
    }

    private sealed class TokenBlindInbox(IInboxProcessorStore inner, TokenLedger ledger) : IInboxProcessorStore
    {
        public async ValueTask<InboxClaim> ClaimBatchAsync(int batchSize, TimeSpan leaseDuration, InboxClaimExclusions excluded, CancellationToken ct = default)
        {
            var claim = await inner.ClaimBatchAsync(batchSize, leaseDuration, excluded, ct);
            foreach (var message in claim.Messages)
            {
                ledger.Newest[$"{message.MessageId}|{message.ConsumerType}"] = claim.Token;
            }

            return claim;
        }

        public async ValueTask<int> ApplyOutcomesAsync(Guid claimToken, IReadOnlyList<InboxOutcome> outcomes, CancellationToken ct = default)
        {
            var written = 0;
            foreach (var group in outcomes.GroupBy(o => ledger.Newest.GetValueOrDefault($"{o.Key.MessageId}|{o.Key.ConsumerType}", claimToken)))
            {
                written += await inner.ApplyOutcomesAsync(group.Key, [.. group], ct);
            }

            return written;
        }
    }

    private sealed class GreedyOutboxAdmin(IOutboxAdminStore inner, ConformanceDbContext context, TimeProvider time) : IOutboxAdminStore
    {
        public ValueTask<IReadOnlyList<OutboxMessage>> GetDeadLetteredAsync(int batchSize, string? tenantId = null, CancellationToken ct = default)
            => inner.GetDeadLetteredAsync(batchSize, tenantId, ct);

        public ValueTask<bool> RequeueAsync(MessageId id, CancellationToken ct = default) => inner.RequeueAsync(id, ct);

        public async ValueTask<int> DeadLetterPendingAsync(string tenantId, string reason, CancellationToken ct = default)
        {
            var parked = await inner.DeadLetterPendingAsync(tenantId, reason, ct);
            var now = time.GetUtcNow();
            return parked + await context.OutboxMessages
                .Where(m => m.TenantId == tenantId && m.ClaimToken != null && !m.DeadLettered)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.Status, OutboxMessageStatus.Failed)
                    .SetProperty(m => m.DeadLettered, true)
                    .SetProperty(m => m.ErrorMessage, reason)
                    .SetProperty(m => m.ProcessedAtUtc, now), ct);
        }
    }

    private sealed class GreedyInboxAdmin(IInboxAdminStore inner, ConformanceDbContext context, TimeProvider time) : IInboxAdminStore
    {
        public ValueTask<IReadOnlyList<InboxMessage>> GetDeadLetteredAsync(int batchSize, string? tenantId = null, CancellationToken ct = default)
            => inner.GetDeadLetteredAsync(batchSize, tenantId, ct);

        public ValueTask<bool> RequeueAsync(InboxMessageKey key, CancellationToken ct = default) => inner.RequeueAsync(key, ct);

        public async ValueTask<int> DeadLetterPendingAsync(string tenantId, string reason, CancellationToken ct = default)
        {
            var parked = await inner.DeadLetterPendingAsync(tenantId, reason, ct);
            var now = time.GetUtcNow();
            return parked + await context.InboxMessages
                .Where(m => m.TenantId == tenantId && m.ClaimToken != null && !m.DeadLettered)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.Status, InboxMessageStatus.Failed)
                    .SetProperty(m => m.DeadLettered, true)
                    .SetProperty(m => m.ErrorMessage, reason)
                    .SetProperty(m => m.ProcessedAtUtc, now), ct);
        }
    }

    /// <summary>A writer the container must dispose asynchronously: a synchronous dispose of its scope throws.</summary>
    private sealed class AsyncOnlyWriter(IOutboxWriter inner) : IOutboxWriter, IAsyncDisposable
    {
        public ValueTask AddAsync(OutboxMessage message, CancellationToken ct = default) => inner.AddAsync(message, ct);

        public ValueTask AddBatchAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken ct = default) => inner.AddBatchAsync(messages, ct);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Signals the store's commit as soon as a row is enlisted, before anything is saved.</summary>
    private sealed class EarlySignalWriter(IOutboxWriter inner, IServiceProvider services, MessageStoreKey key) : IOutboxWriter
    {
        public async ValueTask AddAsync(OutboxMessage message, CancellationToken ct = default)
        {
            await inner.AddAsync(message, ct);
            services.GetService<IOutboxCommitSignal>()?.Committed(key);
        }

        public async ValueTask AddBatchAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken ct = default)
        {
            await inner.AddBatchAsync(messages, ct);
            services.GetService<IOutboxCommitSignal>()?.Committed(key);
        }
    }
}
