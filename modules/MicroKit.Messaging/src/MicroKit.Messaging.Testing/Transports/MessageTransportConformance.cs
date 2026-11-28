using System.Collections.Frozen;

namespace MicroKit.Messaging.Testing;

/// <summary>
/// The transport conformance: what every transport's consume loop and send owe the engine, checked against the
/// provider's <see cref="IMessageTransportFixture"/> under each variant it declares.
/// </summary>
/// <remarks>
/// <para>
/// The scenarios: nothing settled while the receiver is outstanding; each <see cref="ReceiveDisposition"/> mapped to
/// its broker operation, a pause never counted as a delivery attempt; a delivery settled at most once, even when a step after the settlement throws; a delivery
/// interrupted by a host stop held for the next host, even when the logging throws — every category but the generic
/// host's own (<c>Microsoft.Extensions.Hosting*</c>, <c>Microsoft.Hosting.Lifetime</c>), whose <c>StopAsync</c> is the
/// stop the scenario drives; a send that returns only once
/// the broker holds the message; a message sent before the loop starts delivered once it does.
/// </para>
/// <para>
/// The consumed endpoint runs with one delivery in flight (<see cref="IMessageTransportFixture"/>). A scenario
/// needing a capability the fixture declares missing returns <see cref="ConformanceResult.NotApplicable"/>; an
/// adapter reports it, never as a pass.
/// </para>
/// </remarks>
public static class MessageTransportConformance
{
    private static readonly IReadOnlyList<ConformanceScenario<IMessageTransportFixture>> All =
        Array.AsReadOnly<ConformanceScenario<IMessageTransportFixture>>([.. TransportScenarios.All()]);

    private static readonly FrozenDictionary<string, ConformanceScenario<IMessageTransportFixture>> ByName =
        All.ToFrozenDictionary(static s => s.Name, StringComparer.Ordinal);

    /// <summary>Every scenario of the transport conformance, in a stable order.</summary>
    public static IReadOnlyList<ConformanceScenario<IMessageTransportFixture>> Scenarios => All;

    /// <summary>The scenario named <paramref name="name"/>.</summary>
    /// <param name="name">A scenario's <see cref="ConformanceScenario{TFixture}.Name"/>.</param>
    /// <returns>The scenario.</returns>
    /// <exception cref="KeyNotFoundException">No scenario has that name.</exception>
    public static ConformanceScenario<IMessageTransportFixture> Get(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return ByName.TryGetValue(name, out var scenario)
            ? scenario
            : throw new KeyNotFoundException($"The transport conformance has no scenario named '{name}'.");
    }
}
