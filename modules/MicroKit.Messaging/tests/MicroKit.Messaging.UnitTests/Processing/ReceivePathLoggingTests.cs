namespace MicroKit.Messaging.UnitTests.Processing;

using MicroKit.Messaging.Bus;
using MicroKit.Messaging.Transport;
using MicroKit.Messaging.UnitTests.Publishing;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// A logging provider that throws never decides a message's outcome (#135, case 2 of its 2026-11-10 comment): the
/// receive pipeline's log calls cannot throw, and the in-memory consume loop leaves a delivery a host stop
/// interrupted for the next host, whatever escaped.
/// </summary>
public sealed class ReceivePathLoggingTests
{
    private const string ContractName = "partner.billing.invoice-settled.v1";
    private static readonly string Consumer = MessageConsumerKey.Of(typeof(ProbedConsumer));

    [Fact]
    public async Task DeliverAsync_WhenTheHostStopsMidHandler_WithAThrowingLogger_IsUnsettled_OnTheUnguardedPath()
    {
        // No store: the handler runs unguarded, and the stop is logged where the handler's shutdown is caught.
        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();
        var (pipeline, probe, _, logger) = Build(withStore: false);
        probe.Throw[Consumer] = new OperationCanceledException(stopping.Token);

        var outcome = await pipeline.DeliverAsync(Envelope(), stopping.Token);

        outcome.Verdict.ShouldBe(DeliveryVerdict.Unsettled, "a stop is never the message's failure, whatever the logger does");
        probe.Calls(Consumer).ShouldBe(1, "CONTROL: the handler ran, and the stop interrupted it");
        logger.Thrown.ShouldBeGreaterThan(0, "CONTROL: the logger really did throw");
    }

    [Fact]
    public async Task DeliverAsync_WhenTheHostStopsDuringTheGuardsRead_WithAThrowingLogger_IsUnsettled_OnTheGuardedPath()
    {
        // With a store, the stop interrupts the guard's read: logged where a guarded delivery's shutdown is caught.
        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();
        var (pipeline, probe, guard, logger) = Build(withStore: true);
        guard.Database.FailReadsWith = new OperationCanceledException(stopping.Token);

        var outcome = await pipeline.DeliverAsync(Envelope(), stopping.Token);

        outcome.Verdict.ShouldBe(DeliveryVerdict.Unsettled, "a stop is never the message's failure, whatever the logger does");
        probe.Calls(Consumer).ShouldBe(0, "CONTROL: the stop came before the handler");
        logger.Thrown.ShouldBeGreaterThan(0, "CONTROL: the logger really did throw, logging the stop");
    }

    [Fact]
    public async Task ReceiveAsync_WhenAnUnguardedHandlerFailsTransiently_WithAThrowingLogger_AsksForARedelivery_NeverADeadLetter()
    {
        var (pipeline, probe, _, logger) = Build(withStore: false);
        probe.Throw[Consumer] = new InvalidOperationException("the handler failed");

        var result = await new EnvelopeReceiver(pipeline).ReceiveAsync(Envelope());

        result.Disposition.ShouldBe(ReceiveDisposition.Redeliver, "a transient failure is redelivered; the logger's fault is not the message's");
        result.Error.ShouldBeOfType<InvalidOperationException>();
        logger.Thrown.ShouldBeGreaterThan(0, "CONTROL: the logger really did throw");
    }

    [Fact]
    public async Task ReceiveAsync_WithAThrowingLogger_NeverThrows_OnASuccess()
    {
        // No handler: a success that logs (3001, Warning).
        var (pipeline, _, _, logger) = Build(withStore: false, consumers: 0);

        var result = await new EnvelopeReceiver(pipeline).ReceiveAsync(Envelope());

        result.Disposition.ShouldBe(ReceiveDisposition.Acknowledge);
        logger.Thrown.ShouldBeGreaterThan(0, "CONTROL: the logger really did throw, on the success's warning (3001)");
    }

    [Fact]
    public async Task ReceiveAsync_WithAThrowingLogger_NeverThrows_OnAFailure()
    {
        var (pipeline, probe, _, logger) = Build(withStore: false);
        probe.Throw[Consumer] = new PermanentMessageException("contract violated");

        var result = await new EnvelopeReceiver(pipeline).ReceiveAsync(Envelope());

        result.Disposition.ShouldBe(ReceiveDisposition.DeadLetter);
        logger.Thrown.ShouldBeGreaterThan(0, "CONTROL: the logger really did throw");
    }

    [Fact]
    public async Task ProcessOneAsync_WhenADeliveryThrowsAnythingWhileTheHostStops_RequeuesIt_NeverDeadLetters()
    {
        // The worker's own clause, alone: the delivery itself throws a fault that is not a cancellation.
        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();
        var broker = new InMemoryBroker();
        await using var root = new ServiceCollection().BuildServiceProvider();
        var worker = new InMemoryTransportWorker(broker, root.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<InMemoryTransportWorker>.Instance);
        var envelope = Envelope();

        var next = await worker.ProcessOneAsync(
            static (_, _) => throw new InvalidOperationException("a fault escaped the delivery"), "tests.endpoint", envelope, stopping.Token);

        next.ShouldBeNull("the loop ends with the host");
        broker.GetDeadLetters("tests.endpoint").ShouldBeEmpty("a host stop is never the message's failure");
        using var none = new CancellationTokenSource();
        var held = broker.DequeueAsync("tests.endpoint", none.Token);
        held.IsCompleted.ShouldBeTrue("the envelope is requeued, for the next host");
        (await held).Id.ShouldBe(envelope.Id);
    }

    [Fact]
    public async Task ProcessOneAsync_WhenADeliveryThrowsWhileTheHostRuns_DeadLettersItOnce_AndTheLoopGoesOn()
    {
        // The safety net while the host runs: an escape is permanent, settled once, and its log cannot throw.
        var broker = new InMemoryBroker();
        await using var root = new ServiceCollection().BuildServiceProvider();
        var logger = new ThrowingLogger<InMemoryTransportWorker>();
        var worker = new InMemoryTransportWorker(broker, root.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, logger);
        var envelope = Envelope();

        var next = await worker.ProcessOneAsync(
            static (_, _) => throw new InvalidOperationException("a fault escaped the delivery"), "tests.endpoint", envelope, CancellationToken.None);

        next.ShouldBe(TimeSpan.Zero, "the loop goes on at once");
        broker.GetDeadLetters("tests.endpoint").ShouldHaveSingleItem().Id.ShouldBe(envelope.Id);
        using var none = new CancellationTokenSource();
        var requeued = broker.DequeueAsync("tests.endpoint", none.Token);
        requeued.IsCompleted.ShouldBeFalse("dead-lettered, not requeued as well");
        await none.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(async () => await requeued);
        logger.Thrown.ShouldBeGreaterThan(0, "CONTROL: the worker's own log threw, and was swallowed");
    }

    [Fact]
    public async Task LocalQueue_ProcessOneAsync_WhenADeliveryThrowsAnythingWhileTheHostStops_RequeuesIt_NeverDeadLetters()
    {
        // The local queue's loop has the same clause as the in-memory transport's.
        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();
        var queue = new MicroKit.Messaging.Local.LocalQueue();
        await using var root = new ServiceCollection().BuildServiceProvider();
        var logger = new CapturingLogger<MicroKit.Messaging.Local.LocalQueueWorker>();
        var worker = new MicroKit.Messaging.Local.LocalQueueWorker(queue, root.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, logger);
        var entry = new MicroKit.Messaging.Local.LocalEntry(OutboxFixtures.Message(), Consumer);

        var next = await worker.ProcessOneAsync(
            static (_, _) => throw new InvalidOperationException("a fault escaped the delivery"), entry, stopping.Token);

        next.ShouldBeNull("the loop ends with the host");
        queue.DeadLettered.ShouldBe(0, "a host stop is never the message's failure");
        using var none = new CancellationTokenSource();
        var held = queue.DequeueAsync(none.Token);
        held.IsCompleted.ShouldBeTrue("the entry is requeued");
        (await held).ShouldBe(entry);
        var reported = logger.Records.ShouldHaveSingleItem("the escaped fault is reported, as the in-memory loop reports it");
        reported.EventId.ShouldBe(3013);
        reported.Exception.ShouldBeOfType<InvalidOperationException>();
        reported.Message.ShouldContain("requeued in memory, with no store behind it: it is lost when the process ends");
    }

    private static (MessageReceivePipeline Pipeline, HandlerProbe Probe, GuardHarness Guard, ThrowingLogger<MessageReceivePipeline> Logger) Build(bool withStore, int consumers = 1)
    {
        var logger = new ThrowingLogger<MessageReceivePipeline>();
        var probe = new HandlerProbe();
        var contracts = IntegrationEventContractFixtures.Registry(bus => bus.AddHandler<InvoiceSettledHandler>());
        var handlers = new MessageHandlerRegistry();
        if (consumers > 0)
        {
            handlers.RegisterGeneric<InvoiceSettled>(Consumer, typeof(ProbedConsumer));
        }

        var guard = GuardHarness.Build(
            services =>
            {
                services.AddSingleton(probe);
                services.AddScoped<ProbedConsumer>();
            },
            handlers,
            contracts,
            withStore,
            logger: logger);
        return (guard.Pipeline, probe, guard, logger);
    }

    private static MessageEnvelope Envelope() => new()
    {
        Id = Guid.NewGuid().ToString(),
        Type = ContractName,
        Source = "/partner/billing",
        Time = DateTimeOffset.UnixEpoch,
        DataContentType = "application/json",
        Headers = new Dictionary<string, string>(StringComparer.Ordinal) { [MessageHeaders.TenantId] = "tenant-a" },
        Body = """{"invoiceId":"22222222-2222-4222-8222-222222222222"}"""u8.ToArray(),
    };

    private sealed class ProbedConsumer(HandlerProbe probe, IServiceProvider services) : IMessageHandler<InvoiceSettled>
    {
        public ValueTask HandleAsync(InvoiceSettled message, MessageContext context, CancellationToken ct = default)
        {
            probe.Hit(Consumer, context, services);
            return ValueTask.CompletedTask;
        }
    }
}
