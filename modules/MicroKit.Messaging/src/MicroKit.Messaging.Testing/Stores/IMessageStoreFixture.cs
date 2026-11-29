namespace MicroKit.Messaging.Testing;

/// <summary>
/// Implemented by a store provider to run the store conformance (<see cref="MessageStoreConformance"/>):
/// it builds a clean host for each scenario, and names its variants and the capabilities it lacks.
/// </summary>
/// <remarks>
/// <para>
/// <b>A clean host per scenario.</b> <see cref="CreateHostAsync"/> returns a host whose store is empty —
/// a database of its own, say — built from what the suite hands it. The host registers the store the way
/// an application does (its <c>Use…</c> method over <see cref="MessageStoreRegistrationExtensions.AddMessageStore"/>);
/// it is never started: the suite drives the SPI itself and runs no loop.
/// </para>
/// <para>
/// <b>What the suite resolves.</b> The keyed SPI services of <see cref="IMessageStoreTestHost.Store"/>, in
/// one scope per operation, as the engine does: a claim and its settlement share the scope of the batch,
/// an inbox attempt has a scope of its own. It seeds rows through the SPI only, and reads them back through
/// <see cref="IMessageStoreTestHost.ReadOutboxAsync"/> and <see cref="IMessageStoreTestHost.ReadInboxAsync"/>.
/// </para>
/// </remarks>
public interface IMessageStoreFixture : IConformanceFixture
{
    /// <summary>
    /// Builds a clean host with an empty store from <paramref name="context"/>: its variant, its clock and,
    /// when the scenario needs a partitioned store, its instances.
    /// </summary>
    /// <param name="context">What the suite hands the fixture for this scenario.</param>
    /// <param name="ct">Cancels the build.</param>
    /// <returns>The host; the suite disposes it when the scenario ends.</returns>
    ValueTask<IMessageStoreTestHost> CreateHostAsync(MessageStoreTestContext context, CancellationToken ct = default);
}

/// <summary>One scenario's store host, built by <see cref="IMessageStoreFixture.CreateHostAsync"/>.</summary>
public interface IMessageStoreTestHost : IAsyncDisposable
{
    /// <summary>
    /// The host's root provider. The suite creates its scopes from it and resolves the keyed SPI services
    /// of <see cref="Store"/> there.
    /// </summary>
    IServiceProvider Services { get; }

    /// <summary>The key the store is registered under.</summary>
    MessageStoreKey Store { get; }

    /// <summary>
    /// Commits what <see cref="IOutboxWriter"/> enlisted in <paramref name="scope"/>: the writer stages and
    /// never saves, so committing is the host's own unit of work — <c>SaveChanges</c> for EF Core.
    /// </summary>
    /// <param name="scope">The scope whose writer enlisted the rows.</param>
    /// <param name="ct">Cancels the commit.</param>
    /// <returns>A task that completes once the rows are committed.</returns>
    ValueTask CommitAsync(IServiceProvider scope, CancellationToken ct = default);

    /// <summary>
    /// Every outbox row as the store holds it, read on a connection of its own, outside every scope the
    /// suite opened, so it sees only what was committed.
    /// </summary>
    /// <param name="instance">The instance to read, for a partitioned store; <see langword="null"/> otherwise.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The rows, in no particular order.</returns>
    ValueTask<IReadOnlyList<OutboxMessage>> ReadOutboxAsync(MessageStoreInstance? instance = null, CancellationToken ct = default);

    /// <summary>
    /// Every inbox row as the store holds it, read on a connection of its own, outside every scope the
    /// suite opened.
    /// </summary>
    /// <param name="instance">The instance to read, for a partitioned store; <see langword="null"/> otherwise.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The rows, in no particular order.</returns>
    ValueTask<IReadOnlyList<InboxMessage>> ReadInboxAsync(MessageStoreInstance? instance = null, CancellationToken ct = default);
}

/// <summary>The capabilities a store scenario may need, which a store fixture may declare missing.</summary>
public static class StoreCapabilities
{
    /// <summary>
    /// A partitioned store (#191): the fixture builds the store over the two instances of
    /// <see cref="MessageStoreTestContext.Instances"/>, registered with
    /// <see cref="MessageStoreBuilder.PartitionedBy{TSource, TInitializer}"/>.
    /// </summary>
    public static ConformanceCapability PartitionedStore { get; } = new(
        "partitioned-store",
        "The store is partitioned into instances, each its own database, prepared by the store's instance initializer.");

    /// <summary>
    /// A second write transaction can run while a first one is open on the same store. A database that
    /// takes one writer at a time (SQLite) lacks it: a second writer waits for the first transaction to end.
    /// </summary>
    public static ConformanceCapability ConcurrentWriteTransactions { get; } = new(
        "concurrent-write-transactions",
        "A second write transaction can proceed while a first one, on another connection, is still open.");
}
