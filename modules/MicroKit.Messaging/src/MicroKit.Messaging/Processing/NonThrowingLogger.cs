namespace MicroKit.Messaging.Processing;

/// <summary>
/// An <see cref="ILogger"/> that cannot throw: a logging provider's fault is swallowed, as
/// <see cref="GuardedLoop.Log"/> swallows a loop's (#135).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a logger, not a guard at each call.</b> The receive pipeline logs through
/// <c>[LoggerMessage]</c> methods at some twenty sites, on every delivery. Wrapping its logger once guards every
/// one of them, and any added later, with no allocation per call: the generated methods hand a struct state to
/// <see cref="Log{TState}"/>, which this logger passes on as it is. <see cref="GuardedLoop.Log"/> takes an
/// <see cref="Action"/>, a closure per call on that path.
/// </para>
/// <para>
/// <b>Why swallowed.</b> There is nowhere left to report it, and a log is never the message's outcome: a
/// logging fault that escaped the pipeline would reach the consume loop as a delivery that failed — a message
/// dead-lettered because a logger threw, or interrupted by a host stop and dead-lettered instead of being left
/// for the next host.
/// </para>
/// </remarks>
internal sealed class NonThrowingLogger : ILogger
{
    private readonly ILogger _inner;

    private NonThrowingLogger(ILogger inner) => _inner = inner;

    /// <summary>A logger over <paramref name="inner"/> that cannot throw.</summary>
    /// <param name="inner">The logger to guard.</param>
    /// <returns>The guarded logger.</returns>
    public static ILogger Over(ILogger inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        return inner as NonThrowingLogger ?? new NonThrowingLogger(inner);
    }

    /// <inheritdoc />
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A logging provider's fault is never the message's outcome.")]
    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
    {
        try
        {
            return _inner.BeginScope(state) is { } scope ? new GuardedScope(scope) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <inheritdoc />
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A logging provider's fault is never the message's outcome.")]
    public bool IsEnabled(LogLevel logLevel)
    {
        try
        {
            return _inner.IsEnabled(logLevel);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <inheritdoc />
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A logging provider's fault is never the message's outcome.")]
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        try
        {
            _inner.Log(logLevel, eventId, state, exception, formatter);
        }
        catch (Exception)
        {
            // Deliberately swallowed: see the remarks.
        }
    }

    /// <summary>A provider's scope whose end cannot throw either.</summary>
    private sealed class GuardedScope(IDisposable inner) : IDisposable
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Design",
            "CA1031:Do not catch general exception types",
            Justification = "A logging provider's fault is never the message's outcome.")]
        public void Dispose()
        {
            try
            {
                inner.Dispose();
            }
            catch (Exception)
            {
                // Deliberately swallowed, as every fault of this logger.
            }
        }
    }
}
