namespace DiscoverJesus.Api.Contracts;

/// <summary>One account visible to a site administrator.</summary>
public sealed record SiteAdminAccountResponse(Guid AccountId, string? Name, bool Disabled, string[] Roles);

/// <summary>A page of accounts visible to a site administrator.</summary>
public sealed record SiteAdminAccountsResponse(SiteAdminAccountResponse[] Accounts, bool HasMore);

/// <summary>The desired state of an authoring grant.</summary>
public sealed record SetAuthoringGrantRequest(bool? Granted);
