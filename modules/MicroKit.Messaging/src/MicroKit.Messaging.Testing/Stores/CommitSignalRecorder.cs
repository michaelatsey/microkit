namespace MicroKit.Messaging.Testing;

/// <summary>
/// The <see cref="IOutboxCommitSignal"/> the store conformance registers: it records each call and, while a
/// scenario arms it, what another scope could read at the moment of the call.
/// </summary>
/// <remarks>
/// <see cref="IOutboxCommitSignal.Committed"/> is called from a store's end of scope and must never throw
/// or block it: the recorder runs one read — <see cref="IMessageStoreTestHost.ReadOutboxAsync"/>, on a connection of its own,
/// outside every scope — bounded by
/// <see cref="ReadTimeout"/>, records its outcome — the rows found, or the read's failure — and returns.
/// It never rethrows.
/// </remarks>
internal sealed class CommitSignalRecorder : IOutboxCommitSignal
{
    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private readonly List<CommitSignalCall> _calls = [];
    private Func<CancellationToken, ValueTask<IReadOnlyList<OutboxMessage>>>? _read;

    /// <summary>Every call so far.</summary>
    public IReadOnlyList<CommitSignalCall> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    /// <summary>From now on, each call reads the store's outbox rows through <paramref name="read"/>.</summary>
    public void Arm(Func<CancellationToken, ValueTask<IReadOnlyList<OutboxMessage>>> read)
        => Volatile.Write(ref _read, read);

    /// <inheritdoc />
    public void Committed(MessageStoreKey store)
    {
        var read = Volatile.Read(ref _read);
        IReadOnlyList<MessageId>? readable = null;
        string? failure = null;

        if (read is not null)
        {
            try
            {
                using var timeout = new CancellationTokenSource(ReadTimeout);

                // On the pool, so a provider calling this from a context with a synchronization context
                // cannot deadlock the read; bounded by the timeout either way.
                var rows = Task.Run(() => read(timeout.Token).AsTask(), timeout.Token)
                    .WaitAsync(ReadTimeout)
                    .GetAwaiter()
                    .GetResult();
                readable = [.. rows.Select(static r => r.Id)];
            }
#pragma warning disable CA1031 // the signal never throws into the store's end of scope: the failure is recorded
            catch (Exception ex)
#pragma warning restore CA1031
            {
                failure = $"{ex.GetType().Name}: {ex.Message}";
            }
        }

        lock (_gate)
        {
            _calls.Add(new CommitSignalCall(store, readable, failure));
        }
    }
}

/// <summary>One call of <see cref="IOutboxCommitSignal.Committed"/>, and what could be read at that moment.</summary>
/// <param name="Store">The store the call named.</param>
/// <param name="Readable">The outbox rows another scope read during the call; null when the recorder was not armed or the read failed.</param>
/// <param name="ReadFailure">Why the read failed, if it did.</param>
internal sealed record CommitSignalCall(MessageStoreKey Store, IReadOnlyList<MessageId>? Readable, string? ReadFailure);
