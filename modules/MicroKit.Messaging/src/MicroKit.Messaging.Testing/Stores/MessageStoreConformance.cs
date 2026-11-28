using System.Collections.Frozen;

namespace MicroKit.Messaging.Testing;

/// <summary>
/// The store conformance: what every message store owes the engine, checked against the provider's
/// <see cref="IMessageStoreFixture"/> under each variant it declares.
/// </summary>
/// <remarks>
/// <para>
/// The scenarios are grouped by obligation: the claim (atomic under concurrency, bounded, ordered, its lease
/// and its filters), fenced settlement, the inbox guard, the operator's exit, retention, disposal, the commit
/// signal, partitioned instances. Each scenario's <see cref="ConformanceScenario{TFixture}.Obligation"/> is
/// the sentence its failure quotes.
/// </para>
/// <para>
/// An adapter in any test framework runs <see cref="Scenarios"/> as a theory over variant × name. A
/// scenario needing a capability the fixture declares missing returns
/// <see cref="ConformanceResult.NotApplicable"/>; an adapter reports it, never as a pass.
/// </para>
/// </remarks>
public static class MessageStoreConformance
{
    private static readonly IReadOnlyList<ConformanceScenario<IMessageStoreFixture>> All =
        Array.AsReadOnly<ConformanceScenario<IMessageStoreFixture>>([.. OutboxScenarios.All(), .. InboxScenarios.All(), .. StoreWideScenarios.All()]);

    private static readonly FrozenDictionary<string, ConformanceScenario<IMessageStoreFixture>> ByName =
        All.ToFrozenDictionary(static s => s.Name, StringComparer.Ordinal);

    /// <summary>Every scenario of the store conformance, in a stable order.</summary>
    public static IReadOnlyList<ConformanceScenario<IMessageStoreFixture>> Scenarios => All;

    /// <summary>The scenario named <paramref name="name"/>.</summary>
    /// <param name="name">A scenario's <see cref="ConformanceScenario{TFixture}.Name"/>.</param>
    /// <returns>The scenario.</returns>
    /// <exception cref="KeyNotFoundException">No scenario has that name.</exception>
    public static ConformanceScenario<IMessageStoreFixture> Get(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return ByName.TryGetValue(name, out var scenario)
            ? scenario
            : throw new KeyNotFoundException($"The store conformance has no scenario named '{name}'.");
    }
}
