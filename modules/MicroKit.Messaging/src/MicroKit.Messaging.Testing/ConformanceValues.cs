namespace MicroKit.Messaging.Testing;

/// <summary>A configuration of the provider under which a suite runs every scenario.</summary>
/// <param name="Name">Stable and unique within its fixture: an adapter's theory data.</param>
/// <param name="Description">What the variant configures, for a reader of a failure.</param>
public sealed record ConformanceVariant(string Name, string Description)
{
    /// <summary>Stable and unique within its fixture: an adapter's theory data.</summary>
    public string Name { get; } = !string.IsNullOrWhiteSpace(Name)
        ? Name
        : throw new ArgumentException("A variant needs a name.", nameof(Name));

    /// <inheritdoc />
    public override string ToString() => Name;
}

/// <summary>Something a scenario may need and a provider may lack.</summary>
/// <param name="Name">Stable: what a fixture declares missing.</param>
/// <param name="Description">What the capability is.</param>
public sealed record ConformanceCapability(string Name, string Description)
{
    /// <summary>Stable: what a fixture declares missing.</summary>
    public string Name { get; } = !string.IsNullOrWhiteSpace(Name)
        ? Name
        : throw new ArgumentException("A capability needs a name.", nameof(Name));

    /// <summary>Whether <paramref name="other"/> is the same capability: compared by <see cref="Name"/>, ordinally.</summary>
    /// <param name="other">The capability to compare with.</param>
    /// <returns><see langword="true"/> when both carry the same name, whatever their descriptions.</returns>
    public bool Equals(ConformanceCapability? other)
        => other is not null && string.Equals(Name, other.Name, StringComparison.Ordinal);

    /// <inheritdoc />
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Name);

    /// <inheritdoc />
    public override string ToString() => Name;
}

/// <summary>
/// A capability a fixture declares missing, and why: every scenario that needs it reports
/// <see cref="ConformanceResult.NotApplicable"/> with this reason.
/// </summary>
/// <param name="Capability">The capability the provider lacks.</param>
/// <param name="Reason">Why it lacks it — a design property, not a test that was too hard to write.</param>
public sealed record MissingCapability(ConformanceCapability Capability, string Reason)
{
    /// <summary>Why the provider lacks the capability.</summary>
    public string Reason { get; } = !string.IsNullOrWhiteSpace(Reason)
        ? Reason
        : throw new ArgumentException("A missing capability is declared with its reason.", nameof(Reason));
}

/// <summary>
/// What a scenario that did not fail reports: it passed, or it was not applicable to the fixture.
/// </summary>
/// <remarks>A scenario whose obligation the provider broke throws <see cref="ConformanceException"/>.</remarks>
public sealed record ConformanceResult
{
    private ConformanceResult(MissingCapability? notApplicable) => NotApplicable = notApplicable;

    /// <summary>The scenario ran and the obligation held.</summary>
    public static ConformanceResult Passed { get; } = new((MissingCapability?)null);

    /// <summary>
    /// The capability the fixture declared missing, with its reason; <see langword="null"/> when the
    /// scenario ran and passed.
    /// </summary>
    public MissingCapability? NotApplicable { get; }

    /// <summary>Whether the scenario ran and passed.</summary>
    public bool IsPassed => NotApplicable is null;

    /// <summary>A scenario that did not run because the fixture lacks <paramref name="missing"/>.</summary>
    /// <param name="missing">The capability declared missing.</param>
    /// <returns>A not-applicable result naming it.</returns>
    public static ConformanceResult NotApplicableFor(MissingCapability missing)
    {
        ArgumentNullException.ThrowIfNull(missing);
        return new ConformanceResult(missing);
    }

    /// <inheritdoc />
    public override string ToString() => NotApplicable is { } missing
        ? $"not applicable: {missing.Capability.Name} — {missing.Reason}"
        : "passed";
}
