namespace MicroKit.Messaging.Testing;

/// <summary>
/// Thrown by a conformance scenario whose obligation the provider broke. Its message names the
/// scenario, the obligation, what was expected and what was observed.
/// </summary>
/// <remarks>
/// The one failure type of both suites, so an adapter in any test framework needs no assertion
/// library: an unhandled exception fails the test, and its message is the report.
/// </remarks>
public sealed class ConformanceException : Exception
{
    /// <summary>Initializes an instance with a default message.</summary>
    public ConformanceException()
        : this("A conformance scenario failed.")
    {
    }

    /// <summary>Initializes an instance with <paramref name="message"/>.</summary>
    /// <param name="message">The failure.</param>
    public ConformanceException(string message)
        : base(message)
    {
        Scenario = string.Empty;
        Obligation = string.Empty;
        Expected = string.Empty;
        Observed = string.Empty;
    }

    /// <summary>Initializes an instance with <paramref name="message"/> and its cause.</summary>
    /// <param name="message">The failure.</param>
    /// <param name="innerException">The exception the provider raised.</param>
    public ConformanceException(string message, Exception innerException)
        : base(message, innerException)
    {
        Scenario = string.Empty;
        Obligation = string.Empty;
        Expected = string.Empty;
        Observed = string.Empty;
    }

    /// <summary>Initializes an instance for a scenario whose obligation failed.</summary>
    /// <param name="scenario">The scenario's name.</param>
    /// <param name="obligation">The obligation it proves.</param>
    /// <param name="expected">What the obligation requires.</param>
    /// <param name="observed">What the provider did.</param>
    /// <param name="innerException">The exception the provider raised, if any.</param>
    public ConformanceException(
        string scenario, string obligation, string expected, string observed, Exception? innerException = null)
        : base(Format(scenario, obligation, expected, observed), innerException)
    {
        Scenario = scenario;
        Obligation = obligation;
        Expected = expected;
        Observed = observed;
    }

    /// <summary>The name of the scenario that failed.</summary>
    public string Scenario { get; }

    /// <summary>The obligation the scenario proves, in one sentence.</summary>
    public string Obligation { get; }

    /// <summary>What the obligation requires.</summary>
    public string Expected { get; }

    /// <summary>What the provider did.</summary>
    public string Observed { get; }

    private static string Format(string scenario, string obligation, string expected, string observed)
        => $"{scenario} failed. Obligation: {obligation} Expected: {expected}. Observed: {observed}.";
}
