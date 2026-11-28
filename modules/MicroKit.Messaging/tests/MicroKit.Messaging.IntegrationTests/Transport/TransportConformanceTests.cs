using MicroKit.Messaging.Testing;
using Xunit.Abstractions;

namespace MicroKit.Messaging.IntegrationTests.Transport;

/// <summary>The xUnit adapter of the transport conformance, run against the in-memory transport (#135 V2).</summary>
public sealed class InMemoryTransportConformanceTests
{
    public static TheoryData<string> Cases
    {
        get
        {
            var fixture = new InMemoryTransportFixture();
            var data = new TheoryData<string>();
            foreach (var scenario in MessageTransportConformance.Scenarios)
            {
                if (!scenario.Requires.Any(r => fixture.MissingCapabilities.Any(m => m.Capability == r)))
                {
                    data.Add(scenario.Name);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Scenario(string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var result = await MessageTransportConformance.Get(scenario).RunAsync(new InMemoryTransportFixture(), InMemoryTransportFixture.InMemory, timeout.Token);
        result.IsPassed.ShouldBeTrue(result.ToString());
    }

    /// <summary>The scenarios the theory leaves out are reported here, never as passes, each with the fixture's reason.</summary>
    [Fact]
    public async Task TheScenariosNotRun_AreThoseNeedingACapabilityItDeclaresMissing_AndReportItsReason()
    {
        var fixture = new InMemoryTransportFixture();
        var notApplicable = new List<string>();
        foreach (var scenario in MessageTransportConformance.Scenarios.Where(s => s.Requires.Any(r => fixture.MissingCapabilities.Any(m => m.Capability == r))))
        {
            var result = await scenario.RunAsync(fixture, InMemoryTransportFixture.InMemory);
            result.NotApplicable.ShouldNotBeNull(scenario.Name);
            fixture.MissingCapabilities.ShouldContain(result.NotApplicable, scenario.Name);
            notApplicable.Add($"{scenario.Name}: {result.NotApplicable.Capability.Name}");
        }

        notApplicable.ShouldBe(["Consume_ADeliveryIsSettledAtMostOnce_EvenWhenAStepAfterTheSettlementThrows: fault-after-settlement"]);
    }

    [Fact]
    public void EveryScenario_HasAUniqueNameAndAnObligation_AndIsFoundByName()
    {
        var names = MessageTransportConformance.Scenarios.Select(static s => s.Name).ToList();
        names.Distinct(StringComparer.Ordinal).Count().ShouldBe(names.Count);
        foreach (var scenario in MessageTransportConformance.Scenarios)
        {
            scenario.Obligation.ShouldNotBeNullOrWhiteSpace();
            MessageTransportConformance.Get(scenario.Name).ShouldBeSameAs(scenario);
        }

        Should.Throw<KeyNotFoundException>(() => MessageTransportConformance.Get("NoSuchScenario"));
    }
}

/// <summary>
/// The transport conformance against its mutants (#135 V4): each faulty in-memory fixture fails, five runs in five,
/// every scenario naming its obligation; every other scenario it fails is reported in the test's output.
/// </summary>
public sealed class FaultyTransportTests(ITestOutputHelper output)
{
    private const int Runs = 5;

    private static readonly InMemoryTransportFault[] All =
    [
        InMemoryTransportFault.SettlesBeforeTheReceiverCompletes,
        InMemoryTransportFault.SettlesTwice,
        InMemoryTransportFault.PausesAsRedeliveries,
        InMemoryTransportFault.SettlesAgainWhenAStepAfterItThrows,
        InMemoryTransportFault.DeadLettersAtHostStop,
        InMemoryTransportFault.SendReturnsBeforeTheBrokerHoldsIt,
    ];

    public static TheoryData<InMemoryTransportFault> Faults => new(All);

    public static IReadOnlyList<string> ScenariosOf(InMemoryTransportFault fault) => fault switch
    {
        InMemoryTransportFault.SettlesBeforeTheReceiverCompletes => ["Consume_NothingIsSettledWhileTheReceiverIsOutstanding"],
        InMemoryTransportFault.SettlesTwice =>
            ["Consume_ADeliveryIsSettledAtMostOnce", "Consume_ADeliveryIsSettledAtMostOnce_EvenWhenAStepAfterTheSettlementThrows"],
        InMemoryTransportFault.PausesAsRedeliveries =>
            ["Consume_PauseAndRedeliver_PausesThenRedelivers"],
        InMemoryTransportFault.SettlesAgainWhenAStepAfterItThrows =>
            ["Consume_ADeliveryIsSettledAtMostOnce_EvenWhenAStepAfterTheSettlementThrows"],
        InMemoryTransportFault.DeadLettersAtHostStop =>
            ["Consume_UnsettledAtHostStop_LeavesTheMessageHeldForTheNextHost", "Consume_ADeliveryInterruptedByHostStop_IsRequeued_EvenWhenALoggingProviderThrows"],
        InMemoryTransportFault.SendReturnsBeforeTheBrokerHoldsIt =>
            ["Send_ReturnsOnlyOnceTheBrokerHoldsTheMessage", "Consume_AMessageSentBeforeTheLoopStarts_IsDeliveredOnceItStarts"],
        _ => throw new ArgumentOutOfRangeException(nameof(fault), fault, null),
    };

    private static async Task<ConformanceResult> RunBoundedAsync(ConformanceScenario<IMessageTransportFixture> scenario, InMemoryTransportFixture fixture)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        return await scenario.RunAsync(fixture, InMemoryTransportFixture.InMemory, timeout.Token);
    }

    [Theory]
    [MemberData(nameof(Faults))]
    public async Task AFaultyTransport_FailsEveryScenarioNamingItsObligation_FiveRunsInFive(InMemoryTransportFault fault)
    {
        var fixture = new InMemoryTransportFixture { Fault = fault };
        foreach (var name in ScenariosOf(fault))
        {
            var scenario = MessageTransportConformance.Get(name);
            for (var run = 1; run <= Runs; run++)
            {
                var failure = await Should.ThrowAsync<ConformanceException>(
                    () => RunBoundedAsync(scenario, fixture),
                    $"{name} passed run {run} of {Runs} against a transport that {fault}");
                failure.Scenario.ShouldBe(name);
                failure.Obligation.ShouldBe(scenario.Obligation);
                failure.Message.ShouldContain(scenario.Obligation);
                if (fault is InMemoryTransportFault.PausesAsRedeliveries)
                {
                    // Failed for its reason: the message dead-lettered once the budget's attempts were spent on pauses.
                    failure.Observed.ShouldContain("dead-lettered 1");
                }
            }
        }
    }

    /// <summary>
    /// Every other scenario the double fails, written to the test's output. Its own test: a double that never
    /// delivers makes each scenario wait out its deadline, and the two together would outlast a hang bound.
    /// </summary>
    [Theory]
    [MemberData(nameof(Faults))]
    public async Task AFaultyTransport_TheOtherScenariosItFails_AreReported(InMemoryTransportFault fault)
    {
        var fixture = new InMemoryTransportFixture { Fault = fault };
        var alsoFails = new List<string>();
        var notApplicable = new List<string>();
        foreach (var scenario in MessageTransportConformance.Scenarios.Where(s => !ScenariosOf(fault).Contains(s.Name)))
        {
            try
            {
                var result = await RunBoundedAsync(scenario, fixture);
                if (result.NotApplicable is { } missing)
                {
                    notApplicable.Add($"{scenario.Name} ({missing.Capability.Name})");
                }
            }
            catch (Exception ex)
            {
                alsoFails.Add($"{scenario.Name} ({ex.GetType().Name})");
            }
        }

        output.WriteLine($"A transport that {fault} also fails {alsoFails.Count} other scenario(s):");
        foreach (var line in alsoFails)
        {
            output.WriteLine($"  {line}");
        }

        output.WriteLine($"Not applicable to it: {(notApplicable.Count == 0 ? "none" : string.Join(", ", notApplicable))}.");
    }

    [Fact]
    public async Task TheInMemoryTransport_PassesEveryApplicableScenarioTheDoublesFail()
    {
        // The control: the same fixture, no fault. A double's failure is its own, not the fixture's. Every scenario a
        // double fails passes here, except those needing a capability the plain fixture declares missing: they have
        // no control in this module (FaultAfterSettlement; #134's broker fixture is the first to run them), and are
        // pinned by name.
        var fixture = new InMemoryTransportFixture();
        var notApplicable = new List<string>();
        foreach (var name in All.SelectMany(ScenariosOf).Distinct())
        {
            var scenario = MessageTransportConformance.Get(name);
            var result = await RunBoundedAsync(scenario, fixture);
            if (scenario.Requires.Any(r => fixture.MissingCapabilities.Any(m => m.Capability == r)))
            {
                result.NotApplicable.ShouldNotBeNull(name);
                notApplicable.Add(name);
            }
            else
            {
                result.IsPassed.ShouldBeTrue(name);
            }
        }

        notApplicable.ShouldBe(["Consume_ADeliveryIsSettledAtMostOnce_EvenWhenAStepAfterTheSettlementThrows"]);
    }
}
