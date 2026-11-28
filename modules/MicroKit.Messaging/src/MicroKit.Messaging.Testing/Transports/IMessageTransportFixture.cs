using Microsoft.Extensions.Logging;

namespace MicroKit.Messaging.Testing;

/// <summary>
/// Implemented by a transport provider to run the transport conformance
/// (<see cref="MessageTransportConformance"/>): it builds, for each scenario, a host whose consume loop for one
/// endpoint calls the suite's <see cref="IEnvelopeReceiver"/>, and names its variants and the capabilities it
/// lacks.
/// </summary>
/// <remarks>
/// <para>
/// <b>One delivery in flight.</b> The consumed endpoint runs with one delivery in flight: the loop takes the
/// next message only once the receiver has returned for the previous one and the loop has settled it. The
/// scenario proving that nothing is settled while the receiver is outstanding relies on it — a broker client
/// with prefetch, or several consumers on the endpoint, would let a correct loop take the next message, and fail
/// it. Configure the endpoint so (prefetch 1, one consumer) for the run.
/// </para>
/// <para>
/// <b>The broker side.</b> <see cref="IMessageTransportTestHost.ObserveAsync"/> reports what the broker did with a
/// message — delivered, acknowledged, requeued, dead-lettered, still held — from the broker, not from what the
/// loop meant to do: a recording channel or the broker's management API, never the receiver's answers.
/// </para>
/// </remarks>
public interface IMessageTransportFixture : IConformanceFixture
{
    /// <summary>
    /// Builds a host from <paramref name="context"/>: its consume loop for one endpoint, bound to
    /// <see cref="MessageTransportTestContext.ContractName"/>, calls <see cref="MessageTransportTestContext.Receiver"/>;
    /// its logging goes to <see cref="MessageTransportTestContext.LoggerProvider"/>; its clock is
    /// <see cref="MessageTransportTestContext.Time"/>. The loop is not started.
    /// </summary>
    /// <param name="context">What the suite hands the fixture for this scenario.</param>
    /// <param name="ct">Cancels the build.</param>
    /// <returns>
    /// The host; the suite disposes it when the scenario ends, and disposing it stops its consume loop as
    /// <see cref="IMessageTransportTestHost.StopAsync"/> does, whether or not the scenario already stopped it.
    /// </returns>
    ValueTask<IMessageTransportTestHost> CreateHostAsync(MessageTransportTestContext context, CancellationToken ct = default);
}

/// <summary>One scenario's transport host, built by <see cref="IMessageTransportFixture.CreateHostAsync"/>.</summary>
public interface IMessageTransportTestHost : IAsyncDisposable
{
    /// <summary>The transport the suite sends through: what reaches the consumed endpoint is delivered to the receiver.</summary>
    IMessageTransport Transport { get; }

    /// <summary>Starts the consume loop. A message sent before is delivered once it runs.</summary>
    /// <param name="ct">Cancels the start.</param>
    /// <returns>A task that completes once the loop runs.</returns>
    ValueTask StartConsumingAsync(CancellationToken ct = default);

    /// <summary>
    /// Stops the host: the consume loop's token is cancelled — the receiver's own token — and the loop ends.
    /// </summary>
    /// <param name="ct">Cancels the stop.</param>
    /// <returns>A task that completes once the loop has ended.</returns>
    ValueTask StopAsync(CancellationToken ct = default);

    /// <summary>
    /// What the broker did with the message <paramref name="messageId"/>, once every settlement the loop started
    /// has completed. Called while a delivery of the endpoint is outstanding — its receiver not yet returned —
    /// it reports the broker side as it stands, at once, wherever the call comes from: the receiver itself, or the
    /// scenario while the receiver holds the delivery.
    /// </summary>
    /// <remarks>
    /// A scenario observes until the state it expects is reached, against its deadline: an observation taken
    /// between a receiver's return and the loop's settlement may show the message unsettled, and the next shows it
    /// settled.
    /// </remarks>
    /// <param name="messageId">The envelope's <see cref="MessageEnvelope.Id"/>.</param>
    /// <param name="ct">Cancels the observation.</param>
    /// <returns>The broker side of the message.</returns>
    ValueTask<BrokerObservation> ObserveAsync(string messageId, CancellationToken ct = default);

    /// <summary>
    /// The endpoint's delivery budget: how many failed delivery attempts — a <see cref="ReceiveDisposition.Redeliver"/>
    /// each — the transport makes before it dead-letters a message, between 1 and 100. A scenario pauses one time
    /// more than this, to prove a pause is not a delivery attempt.
    /// </summary>
    /// <remarks>
    /// The scenario is only as strong as this value: declare the budget the endpoint really runs with. One below it
    /// lets a transport that counts pauses finish its pauses before its limit. A transport with no limit on
    /// redeliveries declares any value in the range: it never dead-letters for attempts, and passes.
    /// The suite moves its clock one second per 20 ms poll through each pause, under a deadline of 10 s per delivery —
    /// some 500 seconds of the suite's clock on an idle machine, half of that on a loaded one: configure the
    /// endpoint's pause under 2 minutes of the suite's clock for the run.
    /// </remarks>
    int DeliveryBudget { get; }

    /// <summary>
    /// Makes the step that follows the next settlement of <paramref name="messageId"/> throw — the provider's
    /// own post-settlement step, a log or an acknowledgement callback (<see cref="TransportCapabilities.FaultAfterSettlement"/>).
    /// </summary>
    /// <param name="messageId">The message whose next settlement is followed by a fault.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task that completes once the fault is armed.</returns>
    /// <exception cref="NotSupportedException">The fixture declares the capability missing.</exception>
    ValueTask FailAfterNextSettlementAsync(string messageId, CancellationToken ct = default);
}

/// <summary>What the broker did with one message.</summary>
/// <remarks>
/// A provider's fixture builds it; members are <c>required init</c>, so a member added later breaks no fixture.
/// </remarks>
public sealed class BrokerObservation
{
    /// <summary>How many times the consume loop handed the message to the receiver.</summary>
    public required int Deliveries { get; init; }

    /// <summary>Whether the broker still holds it, unsettled: queued, or requeued and not yet delivered again.</summary>
    public required bool Held { get; init; }

    /// <summary>Whether its delivery was acknowledged: settled, never to be delivered again.</summary>
    public required bool Acknowledged { get; init; }

    /// <summary>How many times it was put back for a redelivery.</summary>
    public required int Requeues { get; init; }

    /// <summary>How many times it was moved to the dead-letter queue.</summary>
    public required int DeadLetters { get; init; }

    /// <summary>Whether nothing has settled the message: no acknowledgement, no requeue, no dead-letter.</summary>
    public bool Unsettled => !Acknowledged && Requeues == 0 && DeadLetters == 0;

    /// <inheritdoc />
    public override string ToString()
        => $"delivered {Deliveries}, held {Held}, acknowledged {Acknowledged}, requeued {Requeues}, dead-lettered {DeadLetters}";
}

/// <summary>What the transport conformance hands an <see cref="IMessageTransportFixture"/> for one scenario.</summary>
public sealed class MessageTransportTestContext
{
    /// <summary>The wire type of every envelope the suite sends: the consumed endpoint is bound to it.</summary>
    public const string ProbeContractName = "microkit.conformance.probe.v1";

    internal MessageTransportTestContext(
        ConformanceVariant variant, FakeTimeProvider time, IEnvelopeReceiver receiver, ILoggerProvider loggerProvider)
    {
        Variant = variant;
        Time = time;
        Receiver = receiver;
        LoggerProvider = loggerProvider;
    }

    /// <summary>The variant to build the host under: one of the fixture's own.</summary>
    public ConformanceVariant Variant { get; }

    /// <summary>The host's clock: the suite moves it, through a pause, say.</summary>
    public FakeTimeProvider Time { get; }

    /// <summary>The receiver the consume loop must call for every message of the endpoint. The scenario controls it.</summary>
    public IEnvelopeReceiver Receiver { get; }

    /// <summary>A logging provider for the host: the scenario can make every logger it creates throw.</summary>
    public ILoggerProvider LoggerProvider { get; }

    /// <summary>The wire type every envelope the suite sends carries: <see cref="ProbeContractName"/>.</summary>
    public string ContractName { get; } = ProbeContractName;
}

/// <summary>The capabilities a transport scenario may need, which a transport fixture may declare missing.</summary>
public static class TransportCapabilities
{
    /// <summary>
    /// The fixture can make the step that follows a settlement throw
    /// (<see cref="IMessageTransportTestHost.FailAfterNextSettlementAsync"/>), so the loop's at-most-once guard is
    /// exercised by a real fault rather than by logs that cannot throw.
    /// </summary>
    public static ConformanceCapability FaultAfterSettlement { get; } = new(
        "fault-after-settlement",
        "A step that follows a broker settlement can be made to throw.");
}
