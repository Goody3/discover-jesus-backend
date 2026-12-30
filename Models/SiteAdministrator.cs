namespace DiscoverJesus.Api.Models;

public sealed class SiteAdministrator
{
    public Guid AccountId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}
