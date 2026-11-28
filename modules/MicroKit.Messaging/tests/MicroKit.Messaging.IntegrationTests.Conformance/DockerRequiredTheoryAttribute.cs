namespace MicroKit.Messaging.IntegrationTests.PostgreSql;

/// <summary>
/// A theory that needs a Docker daemon: the same gate as <see cref="DockerRequiredFactAttribute"/>, for the
/// conformance theories over scenario names.
/// </summary>
public sealed class DockerRequiredTheoryAttribute : TheoryAttribute
{
    public DockerRequiredTheoryAttribute()
    {
        if (!DockerEndpoint.ShouldRun)
        {
            Skip = "No Docker daemon answered Testcontainers' discovery within " +
                   $"{DockerEndpoint.DiscoveryDeadlineSeconds} seconds — skipping the PostgreSQL conformance. " +
                   "CI never skips: with CI=true or CI=1 these tests run, and fail without Docker.";
        }
    }
}
