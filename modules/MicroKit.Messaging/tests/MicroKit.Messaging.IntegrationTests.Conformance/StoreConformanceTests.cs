using MicroKit.Messaging.IntegrationTests.Conformance.Ef;

namespace MicroKit.Messaging.IntegrationTests.Conformance;

/// <summary>The xUnit adapter of the store conformance: a theory over variant × scenario, per fixture.</summary>
internal static class StoreConformanceCases
{
    /// <summary>Every scenario that applies to a fixture declaring <paramref name="missing"/>, under each variant.</summary>
    public static TheoryData<string, string> Of(IReadOnlyList<ConformanceVariant> variants, IReadOnlyList<MissingCapability> missing)
    {
        var data = new TheoryData<string, string>();
        foreach (var variant in variants)
        {
            foreach (var scenario in MessageStoreConformance.Scenarios)
            {
                if (!scenario.Requires.Any(r => missing.Any(m => m.Capability == r)))
                {
                    data.Add(variant.Name, scenario.Name);
                }
            }
        }

        return data;
    }

    public static async Task PassesAsync(EfStoreFixture fixture, string variant, string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var result = await MessageStoreConformance.Get(scenario).RunAsync(fixture, fixture.Variant(variant), timeout.Token);
        result.IsPassed.ShouldBeTrue(result.ToString());
    }
}

[Collection(PostgreSqlSuite.Name)]
public sealed class EfPostgreSqlStoreConformanceTests(PostgreSqlFixture server)
{
    public static TheoryData<string, string> Cases => StoreConformanceCases.Of(EfPostgreSqlStoreFixture.AllVariants, []);

    [DockerRequiredTheory]
    [MemberData(nameof(Cases))]
    public Task Scenario(string variant, string scenario)
        => StoreConformanceCases.PassesAsync(new EfPostgreSqlStoreFixture(server), variant, scenario);
}

public sealed class EfSqliteStoreConformanceTests
{
    public static TheoryData<string, string> Cases => StoreConformanceCases.Of(EfSqliteStoreFixture.AllVariants, EfSqliteStoreFixture.Missing);

    [Theory]
    [MemberData(nameof(Cases))]
    public Task Scenario(string variant, string scenario)
        => StoreConformanceCases.PassesAsync(new EfSqliteStoreFixture(), variant, scenario);

    /// <summary>
    /// The scenarios the theory leaves out are reported here, never as passes: each one needing a capability the
    /// fixture declares missing returns NotApplicable with the fixture's reason, and the list is pinned.
    /// </summary>
    [Fact]
    public async Task TheScenariosNotRun_AreThoseNeedingACapabilityItDeclaresMissing_AndReportItsReason()
    {
        var fixture = new EfSqliteStoreFixture();
        var notApplicable = new List<string>();
        foreach (var scenario in MessageStoreConformance.Scenarios.Where(s => s.Requires.Any(r => fixture.MissingCapabilities.Any(m => m.Capability == r))))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var result = await scenario.RunAsync(fixture, EfSqliteStoreFixture.Default, timeout.Token);
            result.NotApplicable.ShouldNotBeNull(scenario.Name);
            fixture.MissingCapabilities.ShouldContain(result.NotApplicable, scenario.Name);
            notApplicable.Add($"{scenario.Name}: {result.NotApplicable.Capability.Name}");
        }

        notApplicable.ShouldBe(["InboxGuard_ARetryWhoseLeaseExpiredMidAttempt_RollsBackEntirely_AndTheWinnerStands: concurrent-write-transactions"]);
    }
}

public sealed class MessageStoreConformanceSurfaceTests
{
    [Fact]
    public void EveryScenario_HasAUniqueNameAndAnObligation_AndIsFoundByName()
    {
        var names = MessageStoreConformance.Scenarios.Select(static s => s.Name).ToList();
        names.Distinct(StringComparer.Ordinal).Count().ShouldBe(names.Count);
        foreach (var scenario in MessageStoreConformance.Scenarios)
        {
            scenario.Obligation.ShouldNotBeNullOrWhiteSpace();
            MessageStoreConformance.Get(scenario.Name).ShouldBeSameAs(scenario);
        }

        Should.Throw<KeyNotFoundException>(() => MessageStoreConformance.Get("NoSuchScenario"));
    }

    [Fact]
    public async Task AVariantTheFixtureDoesNotDeclare_IsRefused()
    {
        var scenario = MessageStoreConformance.Scenarios[0];
        await Should.ThrowAsync<ArgumentException>(() => scenario.RunAsync(new EfSqliteStoreFixture(), EfPostgreSqlStoreFixture.Default));
    }
}
