using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace MicroKit.Messaging.IntegrationTests.Conformance.Ef;

/// <summary>A host's own context, as an application writes it: the messaging model and nothing else.</summary>
public sealed class ConformanceDbContext(DbContextOptions<ConformanceDbContext> options) : DbContext(options)
{
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public DbSet<InboxMessage> InboxMessages => Set<InboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyMessagingConfiguration();

    // SQLite has no DateTimeOffset type: stored as binary ticks, so range comparisons translate. PostgreSQL
    // keeps its native timestamptz, the column a deployment ships.
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        if (Database.ProviderName?.Contains("Sqlite", StringComparison.Ordinal) != true)
        {
            return;
        }

        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<DateTimeOffsetToBinaryConverter>();
        configurationBuilder.Properties<DateTimeOffset?>().HaveConversion<DateTimeOffsetToBinaryConverter>();
    }
}
