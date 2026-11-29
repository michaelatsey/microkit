namespace MicroKit.Messaging.IntegrationTests.PostgreSql;

/// <summary>
/// The EF inbox claim matches a (consumer, tenant) pair on <c>ConsumerType + U+001F + TenantId</c> (#210 D6).
/// That the match is exact — a tenant id containing U+001F, pairs whose joins without a separator would
/// collide, an empty tenant id — is the store conformance's
/// (<c>InboxClaim_AListedPair_IsNeitherClaimedNorWritten_AndTheSameTenantOfAnotherConsumerIsClaimed</c>,
/// <c>InboxClaim_ARowWithNoTenantIsNeverLeftOut_AndAnEmptyTenantIdIsATenant</c>, #135); what stays here is
/// the EF store's own constant.
/// </summary>
public sealed class ConsumerTenantClaimTests
{
    private const string Separator = "\u001F";

    /// <summary>
    /// The EF store joins a pair with the character the consumer key refuses: the two cannot drift apart
    /// (commit 1 review of #210). The EF assembly cannot reference <c>MessageConsumerKey</c>'s constant.
    /// </summary>
    [Fact]
    public void TheClaimsSeparator_IsTheCharacterAConsumerKeyRefuses()
    {
        EfInboxStore<TestMessagingDbContext>.PairSeparator.ShouldBe(Separator);
        Should.Throw<ArgumentException>(() => new LocalConsumer(
            typeof(object), $"Tests.Consumer{EfInboxStore<TestMessagingDbContext>.PairSeparator}", typeof(object),
            static (_, _, _, _) => ValueTask.CompletedTask));
    }
}
