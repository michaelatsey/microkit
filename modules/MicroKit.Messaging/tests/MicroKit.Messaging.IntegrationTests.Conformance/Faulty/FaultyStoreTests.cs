using MicroKit.Messaging.IntegrationTests.Conformance.Ef;
using Xunit.Abstractions;

namespace MicroKit.Messaging.IntegrationTests.Conformance.Faulty;

/// <summary>
/// The store conformance against its mutants (#135 V3): each faulty double fails, five runs in five, every
/// scenario that names its obligation, with that obligation in the failure; every other scenario it fails
/// is reported in the test's output.
/// </summary>
[Collection(PostgreSqlSuite.Name)]
public sealed class FaultyStoreTests(PostgreSqlFixture server, ITestOutputHelper output)
{
    private const int Runs = 5;

    /// <summary>A bound per scenario run, so a double that blocks fails its test instead of hanging the collection.</summary>
    private static async Task<ConformanceResult> RunBoundedAsync(ConformanceScenario<IMessageStoreFixture> scenario, EfStoreFixture fixture)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        return await scenario.RunAsync(fixture, EfPostgreSqlStoreFixture.Default, timeout.Token);
    }

    public static TheoryData<string> Faults => new(FaultyStores.All);

    [DockerRequiredTheory]
    [MemberData(nameof(Faults))]
    public async Task AFaultyStore_FailsEveryScenarioNamingItsObligation_FiveRunsInFive(string fault)
    {
        var fixture = new EfPostgreSqlStoreFixture(server) { Decorate = FaultyStores.Decoration(fault) };
        foreach (var name in FaultyStores.ScenariosOf(fault))
        {
            var scenario = MessageStoreConformance.Get(name);
            for (var run = 1; run <= Runs; run++)
            {
                var failure = await Should.ThrowAsync<ConformanceException>(
                    () => RunBoundedAsync(scenario, fixture),
                    $"{name} passed run {run} of {Runs} against a store that {fault}");
                failure.Scenario.ShouldBe(name);
                failure.Obligation.ShouldBe(scenario.Obligation);
                failure.Message.ShouldContain(scenario.Obligation);
            }
        }

        var alsoFails = new List<string>();
        foreach (var scenario in MessageStoreConformance.Scenarios.Where(s => !FaultyStores.ScenariosOf(fault).Contains(s.Name)))
        {
            try
            {
                await RunBoundedAsync(scenario, fixture);
            }
            catch (Exception ex)
            {
                alsoFails.Add($"{scenario.Name} ({ex.GetType().Name})");
            }
        }

        output.WriteLine($"A store that {fault} also fails {alsoFails.Count} other scenario(s):");
        foreach (var line in alsoFails)
        {
            output.WriteLine($"  {line}");
        }
    }

    [DockerRequiredFact]
    public async Task TheUndecoratedStore_PassesEveryScenarioTheDoublesFail()
    {
        // The control: the same fixture, no decoration. A double's failure is its own, not the fixture's.
        var fixture = new EfPostgreSqlStoreFixture(server);
        foreach (var name in FaultyStores.All.SelectMany(FaultyStores.ScenariosOf).Distinct())
        {
            (await RunBoundedAsync(MessageStoreConformance.Get(name), fixture)).IsPassed.ShouldBeTrue(name);
        }
    }
}
