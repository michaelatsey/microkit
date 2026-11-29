namespace MicroKit.Messaging.Testing;

/// <summary>What the store conformance hands an <see cref="IMessageStoreFixture"/> for one scenario.</summary>
public sealed class MessageStoreTestContext
{
    internal MessageStoreTestContext(
        ConformanceVariant variant, FakeTimeProvider time, IReadOnlyList<MessageStoreInstance> instances)
    {
        Variant = variant;
        Time = time;
        Instances = instances;
        Signals = new CommitSignalRecorder();
    }

    /// <summary>The variant to build the host under: one of the fixture's own.</summary>
    public ConformanceVariant Variant { get; }

    /// <summary>
    /// The clock the store must read for every instant it stamps or compares — a lease, a next attempt, a
    /// processing time. The suite moves it; <see cref="AddSuiteServices"/> registers it.
    /// </summary>
    public FakeTimeProvider Time { get; }

    /// <summary>
    /// Empty for a single store. Two instances when the scenario needs a partitioned store
    /// (<see cref="StoreCapabilities.PartitionedStore"/>): the host then partitions the store into exactly
    /// these, each with a database of its own, and its <see cref="IMessageStoreInstanceSource"/> reports them.
    /// </summary>
    public IReadOnlyList<MessageStoreInstance> Instances { get; }

    internal CommitSignalRecorder Signals { get; }

    /// <summary>
    /// Registers what the suite observes the store through: <see cref="Time"/> as the host's
    /// <see cref="TimeProvider"/>, and a recorder as its <see cref="IOutboxCommitSignal"/>.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <remarks>
    /// Before or after <c>AddMicroKitMessaging</c>: this method adds both registrations, the engine only
    /// <c>TryAdd</c>s its own, and the last registration of a service is the one resolved.
    /// </remarks>
    public void AddSuiteServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<TimeProvider>(Time);
        services.AddSingleton(Signals);
        services.AddScoped<IOutboxCommitSignal>(static sp => sp.GetRequiredService<CommitSignalRecorder>());
    }
}
