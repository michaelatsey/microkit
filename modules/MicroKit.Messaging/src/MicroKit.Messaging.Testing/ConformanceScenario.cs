namespace MicroKit.Messaging.Testing;

/// <summary>
/// A named, framework-neutral check of one obligation a store or a transport provider owes.
/// </summary>
/// <typeparam name="TFixture">The fixture the provider implements for the suite this scenario belongs to.</typeparam>
/// <remarks>
/// <para>
/// A scenario uses only the fixture and the public SPI. It waits for a condition against a deadline on a
/// monotonic clock, never for a fixed delay, and any time that decides an outcome — a lease, a next
/// attempt — moves on the <see cref="FakeTimeProvider"/> the suite hands the fixture.
/// </para>
/// <para>
/// A broken obligation throws <see cref="ConformanceException"/>. So does a provider's exception during a race
/// of concurrent calls, as the failure of the obligation the race proves, with the provider's exception as its
/// inner exception. Anything else the provider throws that the scenario did not expect propagates as is.
/// </para>
/// </remarks>
public sealed class ConformanceScenario<TFixture>
    where TFixture : class, IConformanceFixture
{
    private readonly Func<TFixture, ConformanceVariant, ConformanceScenario<TFixture>, CancellationToken, Task> _run;

    internal ConformanceScenario(
        string name,
        string obligation,
        IReadOnlyList<ConformanceCapability> requires,
        Func<TFixture, ConformanceVariant, ConformanceScenario<TFixture>, CancellationToken, Task> run)
    {
        Name = name;
        Obligation = obligation;
        Requires = Array.AsReadOnly([.. requires]);
        _run = run;
    }

    /// <summary>The stable name: an adapter's theory data, and the key of the suite's lookup.</summary>
    public string Name { get; }

    /// <summary>The obligation the scenario proves, in one sentence; quoted in its failure.</summary>
    public string Obligation { get; }

    /// <summary>
    /// The capabilities the scenario needs. A fixture that declares one of them missing gets
    /// <see cref="ConformanceResult.NotApplicable"/>, never a pass.
    /// </summary>
    public IReadOnlyList<ConformanceCapability> Requires { get; }

    /// <summary>Runs the scenario against <paramref name="fixture"/> under <paramref name="variant"/>.</summary>
    /// <param name="fixture">The provider's fixture.</param>
    /// <param name="variant">One of <see cref="IConformanceFixture.Variants"/>.</param>
    /// <param name="ct">Cancels the run.</param>
    /// <returns>
    /// <see cref="ConformanceResult.Passed"/>, or a not-applicable result naming the missing capability and
    /// the fixture's reason.
    /// </returns>
    /// <exception cref="ConformanceException">The provider broke the obligation.</exception>
    /// <exception cref="ArgumentException"><paramref name="variant"/> is not one the fixture declares.</exception>
    public async Task<ConformanceResult> RunAsync(TFixture fixture, ConformanceVariant variant, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        ArgumentNullException.ThrowIfNull(variant);

        var declared = false;
        foreach (var candidate in fixture.Variants)
        {
            declared |= candidate == variant;
        }

        if (!declared)
        {
            throw new ArgumentException(
                $"Variant '{variant.Name}' is not one the fixture declares ({string.Join(", ", fixture.Variants)}).",
                nameof(variant));
        }

        foreach (var missing in fixture.MissingCapabilities)
        {
            foreach (var needed in Requires)
            {
                if (missing.Capability == needed)
                {
                    return ConformanceResult.NotApplicableFor(missing);
                }
            }
        }

        await _run(fixture, variant, this, ct).ConfigureAwait(false);
        return ConformanceResult.Passed;
    }

    /// <inheritdoc />
    public override string ToString() => Name;

    /// <summary>The failure of this scenario's obligation.</summary>
    internal ConformanceException Failure(string expected, string observed, Exception? inner = null)
        => new(Name, Obligation, expected, observed, inner);
}
