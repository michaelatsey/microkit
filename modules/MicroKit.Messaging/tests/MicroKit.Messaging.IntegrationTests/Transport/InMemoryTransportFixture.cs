using System.Collections.Concurrent;
using MicroKit.Messaging.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MicroKit.Messaging.IntegrationTests.Transport;

/// <summary>The faults the transport conformance's doubles inject into the in-memory fixture (#135 D8).</summary>
public enum InMemoryTransportFault
{
    /// <summary>The in-memory transport as it ships.</summary>
    None,

    /// <summary>Settles before the receiver completes: dead-letters the delivery as it hands it over (autoAck).</summary>
    SettlesBeforeTheReceiverCompletes,

    /// <summary>Settles twice: a delivery answered DeadLetter is also requeued.</summary>
    SettlesTwice,

    /// <summary>Handles PauseAndRedeliver as Redeliver: each pause counts a delivery attempt against the budget.</summary>
    PausesAsRedeliveries,

    /// <summary>
    /// Settles again when the step after a settlement throws: armed by <c>FailAfterNextSettlementAsync</c>, a
    /// delivery answered DeadLetter is dead-lettered, the step after it throws, and the fault's handling requeues it.
    /// </summary>
    SettlesAgainWhenAStepAfterItThrows,

    /// <summary>Dead-letters at host stop: a delivery interrupted by the stop is dead-lettered as well.</summary>
    DeadLettersAtHostStop,

    /// <summary>SendAsync returns before the broker holds the message: the publish is deferred, never made.</summary>
    SendReturnsBeforeTheBrokerHoldsIt,
}

/// <summary>
/// The in-memory transport's conformance fixture: a host over <see cref="InMemoryBroker"/> and its consume loop,
/// <c>InMemoryTransportWorker</c>, as <c>UseInMemoryTransport()</c> registers them.
/// </summary>
/// <remarks>
/// <para>
/// <b>The bridge, a documented limit (#135 K3).</b> The in-memory consume loop does not call
/// <see cref="IEnvelopeReceiver"/>: it hands each envelope to the receive pipeline itself. The suite's receiver is
/// therefore called from a handler of the probe contract, whose outcome the pipeline turns back into the verdict
/// the worker settles on — Acknowledge returns, DeadLetter throws <see cref="PermanentMessageException"/>, Redeliver
/// throws, PauseAndRedeliver throws <see cref="InboxDependencyUnavailableException"/>, Unsettled ends with the host
/// stop's cancellation. This run proves the worker's settlement, not the <see cref="IEnvelopeReceiver"/> seam: a
/// broker transport (#134) is the first run through a real receiver. Why the worker cannot move onto the receiver
/// without a behaviour change is #222.
/// </para>
/// <para>
/// <b>The broker side, partly inferred — part of the bridge's limit (#135 K3).</b> The in-memory broker records
/// dead letters and holds its queue, but has no acknowledge operation and no record of a requeue. Dead letters are
/// the broker's own list, and a message still held is found, once the loop has stopped, by draining the endpoint's
/// queue and putting it back: both read from the broker. The rest is inferred: a message is acknowledged once the
/// loop has taken later envelopes — two probes the fixture deposits one after the other, so a requeue made while
/// the earlier delivery settled is behind the first and ahead of the second — with the message neither requeued
/// nor dead-lettered, and the receiver's last answer Acknowledge; its requeues are its deliveries past the first,
/// plus one while it is held. A broker transport's fixture reads all of it from the broker
/// (<c>IMessageTransportFixture</c>).
/// </para>
/// </remarks>
public sealed class InMemoryTransportFixture : IMessageTransportFixture
{
    public const string Endpoint = "microkit.conformance";

    public static readonly ConformanceVariant InMemory = new(
        "in-memory", "InMemoryBroker and InMemoryTransportWorker, the consume loop UseInMemoryTransport() registers.");

    public static readonly MissingCapability NoStepAfterSettlement = new(
        TransportCapabilities.FaultAfterSettlement,
        "The in-memory consume loop's only steps after a broker operation are logs through GuardedLoop.Log, which " +
        "swallows a throwing logger: nothing after the settlement can be made to throw without changing the worker.");

    public InMemoryTransportFault Fault { get; init; }

    public IReadOnlyList<ConformanceVariant> Variants { get; } = [InMemory];

    // The doubles that settle twice declare the capability: their own extra settlement is the step that follows.
    public IReadOnlyList<MissingCapability> MissingCapabilities
        => Fault is InMemoryTransportFault.SettlesTwice or InMemoryTransportFault.SettlesAgainWhenAStepAfterItThrows ? [] : [NoStepAfterSettlement];

    public ValueTask<IMessageTransportTestHost> CreateHostAsync(MessageTransportTestContext context, CancellationToken ct = default)
    {
        var broker = new InMemoryBroker();
        var state = new BridgeState(context.Receiver, broker, context.ContractName, Fault);
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.AddProvider(context.LoggerProvider);
        builder.Services.AddSingleton<TimeProvider>(context.Time);
        builder.Services.AddSingleton(state);
        builder.Services.AddMicroKitMessaging(bus =>
        {
            bus.ServiceName = Endpoint;
            bus.AddHandler<ConformanceBridge>();
            bus.UseInMemoryTransport(broker);
        });
        var host = builder.Build();

        // Resolving the transport binds the endpoint to the probe contract: a send before the loop starts is held.
        var transport = host.Services.GetRequiredService<IMessageTransport>();
        IMessageTransport sending = Fault is InMemoryTransportFault.SendReturnsBeforeTheBrokerHoldsIt
            ? new DeferredTransport()
            : transport;
        return ValueTask.FromResult<IMessageTransportTestHost>(new InMemoryTransportHost(host, state, sending));
    }

    private sealed class DeferredTransport : IMessageTransport
    {
        public ValueTask SendAsync(MessageEnvelope envelope, CancellationToken ct = default) => ValueTask.CompletedTask;
    }
}

/// <summary>The probe contract the endpoint is bound to: the suite sends every envelope under it.</summary>
[MessageContract("microkit.conformance.probe")]
public sealed record ConformanceProbe : IIntegrationEvent;

/// <summary>The handler that calls the suite's receiver, and turns its answer back into the pipeline's verdict.</summary>
internal sealed class ConformanceBridge(BridgeState state) : IMessageHandler<ConformanceProbe>
{
    public ValueTask HandleAsync(ConformanceProbe message, MessageContext context, CancellationToken ct = default)
        => state.DeliverAsync(context, ct);
}

/// <summary>Raised by the bridge for a Redeliver answer: any exception the pipeline does not classify is transient.</summary>
internal sealed class RedeliveryRequestedException(string message) : Exception(message);

/// <summary>What the fixture records of the loop's deliveries, and the broker side it reports.</summary>
internal sealed class BridgeState(IEnvelopeReceiver receiver, InMemoryBroker broker, string contractName, InMemoryTransportFault fault)
{
    private readonly ConcurrentDictionary<string, int> _deliveries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ReceiveDisposition> _lastAnswer = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _probes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _receiving = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _armed = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<(string Id, ReceiveDisposition Answer, bool Stopping)> _answers = new();

    /// <summary>Every answer of the receiver, in order, and whether the loop's token was cancelled when it came.</summary>
    public IReadOnlyCollection<(string Id, ReceiveDisposition Answer, bool Stopping)> Answers => _answers;

    public InMemoryBroker Broker => broker;

    public InMemoryTransportFault Fault => fault;

    public int Deliveries(string id) => _deliveries.GetValueOrDefault(id);

    /// <summary>Whether a receiver is running, for any message: the loop takes nothing else meanwhile.</summary>
    public bool Outstanding => !_receiving.IsEmpty;

    /// <summary>Whether the receiver is running for <paramref name="id"/>.</summary>
    public bool Receiving(string id) => _receiving.ContainsKey(id);

    public void Arm(string id) => _armed[id] = true;

    public ReceiveDisposition? LastAnswer(string id) => _lastAnswer.TryGetValue(id, out var answer) ? answer : null;

    public async ValueTask DeliverAsync(MessageContext context, CancellationToken ct = default)
    {
        var id = context.MessageId.Value.ToString();
        if (_probes.TryRemove(id, out var probe))
        {
            probe.TrySetResult();
            return;
        }

        var envelope = new MessageEnvelope
        {
            Id = id,
            Source = context.Source,
            Type = contractName,
            Time = context.OccurredOnUtc,
            DataContentType = "application/json",
            Headers = context.Headers,
            Body = "{}"u8.ToArray(),
        };
        _deliveries.AddOrUpdate(id, 1, static (_, n) => n + 1);
        if (fault is InMemoryTransportFault.SettlesBeforeTheReceiverCompletes)
        {
            broker.DeadLetter(InMemoryTransportFixture.Endpoint, envelope);
        }

        EnvelopeReceiveResult answer;
        _receiving.AddOrUpdate(id, 1, static (_, n) => n + 1);
        try
        {
            answer = await receiver.ReceiveAsync(envelope, ct).ConfigureAwait(false);
            _lastAnswer[id] = answer.Disposition;
            _answers.Enqueue((id, answer.Disposition, ct.IsCancellationRequested));
        }
        finally
        {
            if (_receiving.AddOrUpdate(id, 0, static (_, n) => n - 1) <= 0)
            {
                _receiving.TryRemove(id, out _);
            }
        }

        switch (answer.Disposition)
        {
            case ReceiveDisposition.Acknowledge:
                return;
            case ReceiveDisposition.DeadLetter:
                if (fault is InMemoryTransportFault.SettlesTwice
                    || (fault is InMemoryTransportFault.SettlesAgainWhenAStepAfterItThrows && _armed.TryRemove(id, out _)))
                {
                    // Settled again: SettlesTwice always; the other only when the step after its settlement threw.
                    broker.Requeue(InMemoryTransportFixture.Endpoint, envelope);
                }

                throw new PermanentMessageException(answer.Reason ?? "the receiver answered DeadLetter");
            case ReceiveDisposition.PauseAndRedeliver when fault is InMemoryTransportFault.PausesAsRedeliveries:
                // The double: a pause handled as a redelivery, so each one counts against the delivery budget.
                throw new RedeliveryRequestedException(answer.Reason ?? "the receiver answered PauseAndRedeliver");
            case ReceiveDisposition.PauseAndRedeliver:
                throw new InboxDependencyUnavailableException(answer.Reason ?? "the receiver answered PauseAndRedeliver");
            case ReceiveDisposition.Unsettled:
                if (fault is InMemoryTransportFault.DeadLettersAtHostStop && ct.IsCancellationRequested)
                {
                    broker.DeadLetter(InMemoryTransportFixture.Endpoint, envelope);
                }

                throw new OperationCanceledException(answer.Reason ?? "the receiver answered Unsettled", ct);
            default:
                throw new RedeliveryRequestedException(answer.Reason ?? "the receiver answered Redeliver");
        }
    }

    /// <summary>
    /// Waits until the loop has settled everything before now: a probe on the endpoint, taken; then a second one.
    /// The first is taken once the delivery in progress is settled — but a requeue that settlement made can sit
    /// behind it; it is ahead of the second, so once the second is taken, every redelivery has been delivered.
    /// </summary>
    public async Task QuiesceAsync(CancellationToken ct = default)
    {
        await ProbeAsync(ct).ConfigureAwait(false);
        await ProbeAsync(ct).ConfigureAwait(false);
    }

    private async Task ProbeAsync(CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString();
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _probes[id] = taken;
        broker.Deposit(InMemoryTransportFixture.Endpoint, new MessageEnvelope
        {
            Id = id,
            Source = "microkit.conformance.fixture",
            Type = contractName,
            Time = DateTimeOffset.UnixEpoch,
            DataContentType = "application/json",
            Body = "{}"u8.ToArray(),
        });
        await taken.Task.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
    }

    /// <summary>The ids in the endpoint's queue, read with the loop stopped: drained, then put back in order.</summary>
    public async Task<IReadOnlyList<string>> HeldAsync()
    {
        var held = new List<MessageEnvelope>();
        while (true)
        {
            using var none = new CancellationTokenSource();
            var next = broker.DequeueAsync(InMemoryTransportFixture.Endpoint, none.Token);
            if (!next.IsCompleted)
            {
                await none.CancelAsync().ConfigureAwait(false);
                try
                {
                    await next.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }

                break;
            }

            held.Add(next.Result);
        }

        foreach (var envelope in held)
        {
            broker.Deposit(InMemoryTransportFixture.Endpoint, envelope);
        }

        return [.. held.Select(static e => e.Id)];
    }
}

/// <summary>One scenario's host over the in-memory transport.</summary>
internal sealed class InMemoryTransportHost(IHost host, BridgeState state, IMessageTransport transport) : IMessageTransportTestHost
{
    private bool _consuming;

    /// <summary>What the fixture records of the loop: a decorating fixture's tests read it.</summary>
    internal BridgeState State => state;

    public IMessageTransport Transport => transport;

    public int DeliveryBudget => state.Broker.MaxDeliveryAttempts;

    public async ValueTask StartConsumingAsync(CancellationToken ct = default)
    {
        await host.StartAsync(ct);
        _consuming = true;
    }

    public async ValueTask StopAsync(CancellationToken ct = default)
    {
        _consuming = false;
        await host.StopAsync(ct);
    }

    public async ValueTask<BrokerObservation> ObserveAsync(string messageId, CancellationToken ct = default)
    {
        var held = false;
        if (!_consuming)
        {
            held = (await state.HeldAsync()).Contains(messageId, StringComparer.Ordinal);
        }
        else if (!state.Outstanding)
        {
            await state.QuiesceAsync(ct);
        }

        var deliveries = state.Deliveries(messageId);
        var deadLetters = state.Broker.GetDeadLetters(InMemoryTransportFixture.Endpoint).Count(e => e.Id == messageId);
        var requeues = Math.Max(0, deliveries - 1) + (held && deliveries > 0 ? 1 : 0);
        var acknowledged = deliveries > 0 && !held && deadLetters == 0 && !state.Receiving(messageId)
            && state.LastAnswer(messageId) is ReceiveDisposition.Acknowledge;
        return new BrokerObservation { Deliveries = deliveries, Held = held, Acknowledged = acknowledged, Requeues = requeues, DeadLetters = deadLetters };
    }

    // Only the doubles that settle twice declare the capability; arming it is what makes the second one misbehave.
    public ValueTask FailAfterNextSettlementAsync(string messageId, CancellationToken ct = default)
    {
        if (state.Fault is not (InMemoryTransportFault.SettlesTwice or InMemoryTransportFault.SettlesAgainWhenAStepAfterItThrows))
        {
            throw new NotSupportedException(InMemoryTransportFixture.NoStepAfterSettlement.Reason);
        }

        state.Arm(messageId);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_consuming)
        {
            await StopAsync();
        }

        host.Dispose();
    }
}
