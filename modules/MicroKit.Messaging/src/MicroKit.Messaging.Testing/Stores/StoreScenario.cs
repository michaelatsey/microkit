namespace MicroKit.Messaging.Testing;

/// <summary>Builds the store conformance's scenarios.</summary>
internal static class StoreScenario
{
    public static ConformanceScenario<IMessageStoreFixture> Create(
        string name,
        string obligation,
        Func<StoreRun, CancellationToken, Task> body,
        params ConformanceCapability[] requires)
    {
        var partitioned = requires.Contains(StoreCapabilities.PartitionedStore);
        return new ConformanceScenario<IMessageStoreFixture>(
            name,
            obligation,
            requires,
            (fixture, variant, scenario, ct) => StoreRun.RunAsync(fixture, variant, scenario, partitioned, body, ct));
    }
}
