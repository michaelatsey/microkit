namespace MicroKit.Messaging.Testing;

/// <summary>The transport conformance: what every transport's consume loop and send owe the engine.</summary>
internal static class TransportScenarios
{
    public static IEnumerable<ConformanceScenario<IMessageTransportFixture>> All()
    {
        yield return Create(
            "Consume_NothingIsSettledWhileTheReceiverIsOutstanding",
            "Nothing settles a message at the broker — no acknowledgement, no requeue, no dead-letter — while the receiver's task for it is outstanding, and the loop takes no other delivery meanwhile.",
            NothingSettledWhileOutstandingAsync);
        yield return Create(
            "Consume_Acknowledge_AcknowledgesTheMessage",
            "A delivery the receiver answers Acknowledge is acknowledged at the broker, once, and never delivered again.",
            AcknowledgeAsync);
        yield return Create(
            "Consume_DeadLetter_DeadLettersTheMessage",
            "A delivery the receiver answers DeadLetter is moved to the dead-letter queue, not acknowledged and not redelivered.",
            DeadLetterAsync);
        yield return Create(
            "Consume_Redeliver_RedeliversTheMessage",
            "A delivery the receiver answers Redeliver is put back and delivered again; acknowledged then, it is settled.",
            RedeliverAsync);
        yield return Create(
            "Consume_PauseAndRedeliver_PausesThenRedelivers",
            "A pause is not a delivery attempt: a delivery the receiver answers PauseAndRedeliver is put back and delivered again once the endpoint's pause has passed, more times than the endpoint's delivery budget, and is never dead-lettered for it.",
            PauseAndRedeliverAsync);
        yield return Create(
            "Consume_UnsettledAtHostStop_LeavesTheMessageHeldForTheNextHost",
            "A delivery the receiver answers Unsettled because the host stops is left held by the broker, for the next host: never acknowledged, never dead-lettered.",
            UnsettledAtHostStopAsync);
        yield return Create(
            "Consume_ADeliveryIsSettledAtMostOnce",
            "A delivery is settled once at the broker: dead-lettered, it is neither requeued nor delivered again.",
            AtMostOnceAsync);
        yield return Create(
            "Consume_ADeliveryIsSettledAtMostOnce_EvenWhenAStepAfterTheSettlementThrows",
            "A delivery is settled once at the broker even when the step that follows its settlement throws.",
            AtMostOnceAfterAFaultAsync,
            TransportCapabilities.FaultAfterSettlement);
        yield return Create(
            "Consume_ADeliveryInterruptedByHostStop_IsRequeued_EvenWhenALoggingProviderThrows",
            "A delivery interrupted by a host stop is left held for the next host, not dead-lettered, even when every logger — the module's and a broker client's, all but the generic host's own (Microsoft.Extensions.Hosting*, Microsoft.Hosting.Lifetime) — throws during the stop.",
            InterruptedWithAThrowingLoggerAsync);
        yield return Create(
            "Send_ReturnsOnlyOnceTheBrokerHoldsTheMessage",
            "SendAsync returns only once the broker holds the message: held as soon as it returns, and delivered to a consume loop started afterwards.",
            SendHoldsAsync);
        yield return Create(
            "Consume_AMessageSentBeforeTheLoopStarts_IsDeliveredOnceItStarts",
            "A message sent to the bound endpoint before its consume loop starts is delivered, once, when the loop starts.",
            SentBeforeStartAsync);
    }

    private static ConformanceScenario<IMessageTransportFixture> Create(
        string name, string obligation, Func<TransportRun, CancellationToken, Task> body, params ConformanceCapability[] requires)
        => new(name, obligation, requires, (fixture, variant, scenario, ct) => TransportRun.RunAsync(fixture, variant, scenario, body, ct));

    private static Task<EnvelopeReceiveResult> Answer(ReceiveDisposition disposition)
        => Task.FromResult(EnvelopeReceiveResult.From(disposition, $"the conformance scenario answered {disposition}"));

    private static async Task NothingSettledWhileOutstandingAsync(TransportRun run, CancellationToken ct)
    {
        // Both messages are on the endpoint before the loop starts: a loop that takes the next one while the
        // receiver holds the first — prefetch, concurrent consumers, a settlement before the receiver returned —
        // has it to take. The fixture runs one delivery in flight (IMessageTransportFixture).
        var first = run.Envelope();
        var second = run.Envelope();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookedFromOutside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerObservation? atEntry = null;
        BrokerObservation? beforeReturn = null;
        var secondTakenMeanwhile = -1;
        run.Receiver.Script = async (envelope, _, token, released) =>
        {
            if (envelope.Id == first.Id)
            {
                atEntry = await run.Host.ObserveAsync(first.Id, token).ConfigureAwait(false);
                entered.TrySetResult();

                // Released once the scenario has looked at the broker from outside the loop.
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, released);
                await lookedFromOutside.Task.WaitAsync(linked.Token).ConfigureAwait(false);
                beforeReturn = await run.Host.ObserveAsync(first.Id, token).ConfigureAwait(false);
                secondTakenMeanwhile = run.Receiver.EntriesOf(second.Id);
            }

            return EnvelopeReceiveResult.Acknowledged;
        };

        await run.Host.Transport.SendAsync(first, ct).ConfigureAwait(false);
        await run.Host.Transport.SendAsync(second, ct).ConfigureAwait(false);
        await run.Host.StartConsumingAsync(ct).ConfigureAwait(false);
        await run.WaitAsync(entered.Task, "the receiver entered for the first message", ct).ConfigureAwait(false);
        var outside = await run.ObserveOnceAsync(first.Id, "the first message observed while its receiver is outstanding", ct).ConfigureAwait(false);
        var secondOutside = await run.ObserveOnceAsync(second.Id, "the second message observed while the first's receiver is outstanding", ct).ConfigureAwait(false);
        lookedFromOutside.TrySetResult();

        run.Expect(atEntry is { Unsettled: true }, "the first message unsettled when the receiver is entered", $"{atEntry}");
        run.Expect(outside.Unsettled, "the first message unsettled, seen from outside the loop while the receiver is outstanding", $"{outside}");
        run.Expect(secondOutside.Deliveries == 0, "the second message not taken while the receiver is outstanding for the first", $"{secondOutside}");
        var settled = await run.ObservedAsync(first.Id, static o => o.Acknowledged, "the first message acknowledged once the receiver has returned Acknowledge", ct).ConfigureAwait(false);
        run.Expect(beforeReturn is { Unsettled: true }, "the first message unsettled just before the receiver returns", $"{beforeReturn}");
        run.Expect(secondTakenMeanwhile == 0, "the second message not taken before the first's receiver returned", $"taken {secondTakenMeanwhile} time(s)");
        run.Expect(settled.Deliveries == 1, "the first message delivered once", $"{settled}");
    }

    private static async Task AcknowledgeAsync(TransportRun run, CancellationToken ct)
    {
        var message = run.Envelope();
        run.Receiver.Script = static (_, _, _, _) => Answer(ReceiveDisposition.Acknowledge);
        await run.Host.StartConsumingAsync(ct).ConfigureAwait(false);
        await run.Host.Transport.SendAsync(message, ct).ConfigureAwait(false);
        var observed = await run.ObservedAsync(message.Id, static o => o.Acknowledged, "the delivery acknowledged", ct).ConfigureAwait(false);
        run.Expect(
            observed is { Acknowledged: true, Deliveries: 1, Requeues: 0, DeadLetters: 0, Held: false },
            "acknowledged, delivered once, neither requeued nor dead-lettered",
            $"{observed}");
    }

    private static async Task DeadLetterAsync(TransportRun run, CancellationToken ct)
    {
        var message = run.Envelope();
        run.Receiver.Script = static (_, _, _, _) => Answer(ReceiveDisposition.DeadLetter);
        await run.Host.StartConsumingAsync(ct).ConfigureAwait(false);
        await run.Host.Transport.SendAsync(message, ct).ConfigureAwait(false);
        var observed = await run.ObservedAsync(message.Id, static o => o.DeadLetters > 0, "the delivery dead-lettered", ct).ConfigureAwait(false);
        run.Expect(
            observed is { DeadLetters: 1, Deliveries: 1, Requeues: 0, Acknowledged: false, Held: false },
            "dead-lettered, delivered once, neither requeued nor acknowledged",
            $"{observed}");
    }

    private static async Task RedeliverAsync(TransportRun run, CancellationToken ct)
    {
        var message = run.Envelope();
        run.Receiver.Script = static (_, delivery, _, _) => Answer(delivery == 1 ? ReceiveDisposition.Redeliver : ReceiveDisposition.Acknowledge);
        await run.Host.StartConsumingAsync(ct).ConfigureAwait(false);
        await run.Host.Transport.SendAsync(message, ct).ConfigureAwait(false);
        await run.DeliveredAsync(message.Id, 2, "the message delivered again after Redeliver", ct: ct).ConfigureAwait(false);
        var observed = await run.ObservedAsync(message.Id, static o => o.Acknowledged, "the redelivery acknowledged", ct).ConfigureAwait(false);
        run.Expect(
            observed is { Deliveries: 2, Requeues: 1, Acknowledged: true, DeadLetters: 0 },
            "requeued once, delivered twice, then acknowledged, never dead-lettered",
            $"{observed}");
    }

    /// <summary>The largest delivery budget a fixture may declare: the scenario pauses one time more than it.</summary>
    private const int MaxDeliveryBudget = 1000;

    private static async Task PauseAndRedeliverAsync(TransportRun run, CancellationToken ct)
    {
        // One pause more than the delivery budget: a transport that counted a pause as an attempt dead-letters the
        // message before the receiver ever answers Acknowledge.
        var budget = run.Host.DeliveryBudget;
        if (budget is < 1 or > MaxDeliveryBudget)
        {
            throw run.Fail(
                $"the fixture's DeliveryBudget between 1 and {MaxDeliveryBudget}",
                $"{budget}: the scenario pauses one time more than the budget, so it must be the endpoint's real one");
        }

        var pauses = budget + 1;
        var message = run.Envelope();
        run.Receiver.Script = (_, delivery, _, _) => Answer(delivery <= pauses ? ReceiveDisposition.PauseAndRedeliver : ReceiveDisposition.Acknowledge);
        await run.Host.StartConsumingAsync(ct).ConfigureAwait(false);
        await run.Host.Transport.SendAsync(message, ct).ConfigureAwait(false);
        await run.ReturnedAsync(message.Id, 1, "the receiver answered the delivery", ct).ConfigureAwait(false);

        // The pause is the transport's own: the clock is moved until the message comes back, never waited out.
        var what = $"the message delivered again after each of {pauses} pauses — one more than the delivery budget of {budget}: a pause is not a delivery attempt";
        try
        {
            await run.DeliveredAsync(message.Id, pauses + 1, what, () => run.Time.Advance(TimeSpan.FromSeconds(1)), ct).ConfigureAwait(false);
        }
        catch (ConformanceException missing)
        {
            // The report names what the broker did: a transport that counts pauses has dead-lettered the message.
            var side = await run.ObserveOnceAsync(message.Id, what, ct).ConfigureAwait(false);
            throw run.Fail(what, $"{missing.Observed}; the broker side: {side}");
        }

        var observed = await run.ObservedAsync(message.Id, static o => o.Acknowledged || o.DeadLetters > 0, "the last delivery acknowledged", ct).ConfigureAwait(false);
        run.Expect(
            observed.DeadLetters == 0 && observed.Acknowledged && observed.Deliveries == pauses + 1 && observed.Requeues == pauses,
            $"requeued after each of {pauses} pauses, delivered {pauses + 1} times, then acknowledged, never dead-lettered: a pause is not a delivery attempt",
            $"{observed}");
    }

    /// <summary>A receiver that holds the delivery until the host stops, then answers Unsettled.</summary>
    private static Func<MessageEnvelope, int, CancellationToken, CancellationToken, Task<EnvelopeReceiveResult>> UntilTheHostStops(TaskCompletionSource entered)
        => async (_, _, token, released) =>
        {
            entered.TrySetResult();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, released);
            try
            {
                await Task.Delay(Timeout.Infinite, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            return EnvelopeReceiveResult.From(ReceiveDisposition.Unsettled, "the host is stopping");
        };

    private static async Task UnsettledAtHostStopAsync(TransportRun run, CancellationToken ct)
    {
        var message = run.Envelope();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Receiver.Script = UntilTheHostStops(entered);
        await run.Host.StartConsumingAsync(ct).ConfigureAwait(false);
        await run.Host.Transport.SendAsync(message, ct).ConfigureAwait(false);
        await run.WaitAsync(entered.Task, "the receiver entered", ct).ConfigureAwait(false);
        await run.Host.StopAsync(ct).ConfigureAwait(false);
        var observed = await run.ObserveOnceAsync(message.Id, "the interrupted message observed after the stop", ct).ConfigureAwait(false);
        run.Expect(
            observed is { Held: true, DeadLetters: 0, Acknowledged: false },
            "held by the broker for the next host, neither dead-lettered nor acknowledged",
            $"{observed}");
    }

    private static async Task AtMostOnceAsync(TransportRun run, CancellationToken ct)
    {
        var message = run.Envelope();
        run.Receiver.Script = static (_, _, _, _) => Answer(ReceiveDisposition.DeadLetter);
        await run.Host.StartConsumingAsync(ct).ConfigureAwait(false);
        await run.Host.Transport.SendAsync(message, ct).ConfigureAwait(false);
        var observed = await run.ObservedAsync(message.Id, static o => o.DeadLetters > 0, "the delivery dead-lettered", ct).ConfigureAwait(false);
        run.Expect(
            observed is { DeadLetters: 1, Requeues: 0, Deliveries: 1, Held: false },
            "one settlement: dead-lettered once, never requeued, never delivered again",
            $"{observed}");
    }

    private static async Task AtMostOnceAfterAFaultAsync(TransportRun run, CancellationToken ct)
    {
        var message = run.Envelope();
        run.Receiver.Script = static (_, _, _, _) => Answer(ReceiveDisposition.DeadLetter);
        await run.Host.FailAfterNextSettlementAsync(message.Id, ct).ConfigureAwait(false);
        await run.Host.StartConsumingAsync(ct).ConfigureAwait(false);
        await run.Host.Transport.SendAsync(message, ct).ConfigureAwait(false);
        var observed = await run.ObservedAsync(message.Id, static o => o.DeadLetters > 0, "the delivery dead-lettered", ct).ConfigureAwait(false);
        run.Expect(
            observed is { DeadLetters: 1, Requeues: 0, Deliveries: 1, Held: false },
            "one settlement despite the fault after it: dead-lettered once, never requeued, never delivered again",
            $"{observed}");
    }

    /// <summary>
    /// Case 2 of #135's 2026-11-10 comment. The generic host's own categories are spared
    /// (<see cref="ArmableLoggerProvider"/>): a host whose lifetime logger throws fails its <c>StopAsync</c> itself,
    /// which is the host's behaviour, not the transport's.
    /// </summary>
    private static async Task InterruptedWithAThrowingLoggerAsync(TransportRun run, CancellationToken ct)
    {
        var message = run.Envelope();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Receiver.Script = UntilTheHostStops(entered);
        await run.Host.StartConsumingAsync(ct).ConfigureAwait(false);
        await run.Host.Transport.SendAsync(message, ct).ConfigureAwait(false);
        await run.WaitAsync(entered.Task, "the receiver entered", ct).ConfigureAwait(false);
        run.Logging.Arm();
        try
        {
            await run.Host.StopAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            run.Logging.Disarm();
        }

        var observed = await run.ObserveOnceAsync(message.Id, "the interrupted message observed after the stop", ct).ConfigureAwait(false);
        run.Expect(
            observed is { Held: true, DeadLetters: 0, Acknowledged: false },
            "held by the broker for the next host, not dead-lettered, although every logger but the generic host's own threw during the stop",
            $"{observed}");
    }

    private static async Task SendHoldsAsync(TransportRun run, CancellationToken ct)
    {
        var message = run.Envelope();
        run.Receiver.Script = static (_, _, _, _) => Answer(ReceiveDisposition.Acknowledge);
        await run.Host.Transport.SendAsync(message, ct).ConfigureAwait(false);
        var held = await run.ObserveOnceAsync(message.Id, "the message observed as soon as SendAsync returned", ct).ConfigureAwait(false);
        run.Expect(held is { Held: true, Deliveries: 0 }, "held by the broker as soon as SendAsync has returned", $"{held}");

        await run.Host.StartConsumingAsync(ct).ConfigureAwait(false);
        await run.DeliveredAsync(message.Id, 1, "the message delivered to the consume loop started after the send", ct: ct).ConfigureAwait(false);
    }

    private static async Task SentBeforeStartAsync(TransportRun run, CancellationToken ct)
    {
        var message = run.Envelope();
        run.Receiver.Script = static (_, _, _, _) => Answer(ReceiveDisposition.Acknowledge);
        await run.Host.Transport.SendAsync(message, ct).ConfigureAwait(false);
        await run.Host.StartConsumingAsync(ct).ConfigureAwait(false);
        await run.DeliveredAsync(message.Id, 1, "the message sent before the loop started, delivered once it started", ct: ct).ConfigureAwait(false);
        var observed = await run.ObservedAsync(message.Id, static o => o.Acknowledged, "the delivery acknowledged", ct).ConfigureAwait(false);
        run.Expect(observed is { Deliveries: 1, Acknowledged: true }, "delivered once and acknowledged", $"{observed}");
    }
}
