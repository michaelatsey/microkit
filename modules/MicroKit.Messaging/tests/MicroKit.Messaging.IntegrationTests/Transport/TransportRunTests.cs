using MicroKit.Messaging.Testing;

namespace MicroKit.Messaging.IntegrationTests.Transport;

/// <summary>
/// The transport conformance's own run, through its public surface and a decorated in-memory fixture: a script's
/// fault is the report and never an exception out of the receiver, teardown stops the host before it releases the
/// scripts and fails a host that never stops, and the pause scenario refuses a delivery budget it cannot run.
/// </summary>
public sealed class TransportRunTests
{
    private const string NothingSettled = "Consume_NothingIsSettledWhileTheReceiverIsOutstanding";

    [Fact]
    public async Task AScriptFault_IsTheReport_AndTheReceiverAnswersRedeliver_EvenWhenTheScenarioThenFails()
    {
        // The first observation is the script's own, inside the receiver: it throws. The Redeliver the receiver
        // answers makes the transport deliver again, and the scenario's body then fails on what it sees.
        var fixture = new DecoratedTransportFixture { ObserveFault = static call => call == 1 };

        var failure = await Should.ThrowAsync<ConformanceException>(() => RunBoundedAsync(NothingSettled, fixture));

        failure.Expected.ShouldBe("the suite's receiver ran its script", "the script's fault is the report, not the body's failure after it");
        failure.Observed.ShouldContain(InjectedObservationFault.Text);
        failure.Observed.ShouldContain("the scenario then failed", Case.Sensitive, "the body's own failure is kept beside it");
        failure.InnerException.ShouldBeOfType<AggregateException>().InnerExceptions[0].ShouldBeOfType<InjectedObservationFault>();
        var answers = fixture.Host!.Inner.State.Answers;
        answers.ShouldNotBeEmpty("the control: the receiver returned");
        answers.First().Answer.ShouldBe(ReceiveDisposition.Redeliver, "the receiver answered the fault, and threw nothing");
    }

    [Fact]
    public async Task ATeardownWithADeliveryHeld_StopsTheHostBeforeItReleasesTheScripts()
    {
        // The second observation is the scenario's, while the receiver holds the first message: it throws, and the
        // body ends with the delivery still held. Teardown must stop the host first, so the held delivery answers
        // Unsettled because the host stops — never while the loop still runs, which redelivers and counts it.
        var fixture = new DecoratedTransportFixture { ObserveFault = static call => call == 2 };

        await Should.ThrowAsync<InjectedObservationFault>(() => RunBoundedAsync(NothingSettled, fixture));

        var answers = fixture.Host!.Inner.State.Answers.ToList();
        var held = answers.ShouldHaveSingleItem("the held delivery returned once, and nothing was delivered again");
        held.Answer.ShouldBe(ReceiveDisposition.Unsettled);
        held.Stopping.ShouldBeTrue("Unsettled because the host stops: the loop's token was cancelled when it came");
        fixture.Host.Inner.State.Broker.GetDeadLetters(InMemoryTransportFixture.Endpoint).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public async Task ThePauseScenario_RefusesADeliveryBudgetOutsideOneToAHundred(int budget)
    {
        var fixture = new DecoratedTransportFixture { DeclaredBudget = budget };

        var failure = await Should.ThrowAsync<ConformanceException>(() => RunBoundedAsync("Consume_PauseAndRedeliver_PausesThenRedelivers", fixture));

        failure.Expected.ShouldBe("the fixture's DeliveryBudget between 1 and 100");
        failure.Observed.ShouldStartWith($"{budget}:");
        fixture.Host!.Inner.State.Answers.ShouldBeEmpty("refused before anything was sent");
    }

    [Fact]
    public async Task AHostWhoseDisposalNeverEnds_FailsTheRun_NamingWhatIsPending()
    {
        await using var fixture = new DecoratedTransportFixture { DisposalNeverEnds = true };

        var run = RunBoundedAsync("Consume_Acknowledge_AcknowledgesTheMessage", fixture);
        var failure = await Should.ThrowAsync<ConformanceException>(() => run.WaitAsync(TimeSpan.FromSeconds(45)));

        failure.Expected.ShouldBe("disposing the host stops its consume loop");
        failure.Observed.ShouldContain("the host's disposal still pending");
        failure.Observed.ShouldContain("deliveries still in the receiver: none");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void ACapability_NeedsAName(string? name)
        => Should.Throw<ArgumentException>(() => new ConformanceCapability(name!, "a capability")).ParamName.ShouldBe("Name");

    private static async Task<ConformanceResult> RunBoundedAsync(string scenario, DecoratedTransportFixture fixture)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        return await MessageTransportConformance.Get(scenario).RunAsync(fixture, InMemoryTransportFixture.InMemory, timeout.Token);
    }

    private sealed class InjectedObservationFault() : Exception(Text)
    {
        public const string Text = "the provider's observation failed (injected)";
    }

    /// <summary>The in-memory fixture, with the faults these tests inject into its host.</summary>
    private sealed class DecoratedTransportFixture : IMessageTransportFixture, IAsyncDisposable
    {
        private readonly InMemoryTransportFixture _inner = new();
        private readonly CancellationTokenSource _disposalReleased = new();

        /// <summary>Which observation, counted from 1 across the run, throws.</summary>
        public Func<int, bool>? ObserveFault { get; init; }

        public int? DeclaredBudget { get; init; }

        /// <summary>The host's disposal stops its loop, then never completes until this fixture is disposed.</summary>
        public bool DisposalNeverEnds { get; init; }

        public DecoratedHost? Host { get; private set; }

        public IReadOnlyList<ConformanceVariant> Variants => _inner.Variants;

        public IReadOnlyList<MissingCapability> MissingCapabilities => _inner.MissingCapabilities;

        public async ValueTask<IMessageTransportTestHost> CreateHostAsync(MessageTransportTestContext context, CancellationToken ct = default)
        {
            var inner = (InMemoryTransportHost)await _inner.CreateHostAsync(context, ct);
            Host = new DecoratedHost(inner, this, _disposalReleased.Token);
            return Host;
        }

        public async ValueTask DisposeAsync()
        {
            await _disposalReleased.CancelAsync();
            _disposalReleased.Dispose();
        }

        internal sealed class DecoratedHost(InMemoryTransportHost inner, DecoratedTransportFixture fixture, CancellationToken disposalReleased)
            : IMessageTransportTestHost
        {
            private int _observations;

            public InMemoryTransportHost Inner => inner;

            public IMessageTransport Transport => inner.Transport;

            public int DeliveryBudget => fixture.DeclaredBudget ?? inner.DeliveryBudget;

            public ValueTask StartConsumingAsync(CancellationToken ct = default) => inner.StartConsumingAsync(ct);

            public ValueTask StopAsync(CancellationToken ct = default) => inner.StopAsync(ct);

            public ValueTask<BrokerObservation> ObserveAsync(string messageId, CancellationToken ct = default)
                => fixture.ObserveFault?.Invoke(Interlocked.Increment(ref _observations)) is true
                    ? throw new InjectedObservationFault()
                    : inner.ObserveAsync(messageId, ct);

            public ValueTask FailAfterNextSettlementAsync(string messageId, CancellationToken ct = default)
                => inner.FailAfterNextSettlementAsync(messageId, ct);

            public async ValueTask DisposeAsync()
            {
                await inner.DisposeAsync();
                if (fixture.DisposalNeverEnds)
                {
                    try
                    {
                        await Task.Delay(Timeout.Infinite, disposalReleased);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            }
        }
    }
}
