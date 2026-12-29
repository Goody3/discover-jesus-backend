using System.Security.Claims;
using DiscoverJesus.Api.Contracts;
using DiscoverJesus.Api.Models;
using DiscoverJesus.Api.Services;

namespace DiscoverJesus.Api;

public static class SiteAdministrationEndpoints
{
    public static IEndpointRouteBuilder MapSiteAdministrationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var admin = endpoints.MapGroup("/api/site-admin")
            .WithTags("Site administration")
            .RequireRateLimiting("authoring")
            .RequireAuthorization("SiteAdmin")
            .RequireCsrfProtection();

        admin.MapGet("/accounts", ListAccounts)
            .WithName("ListSiteAdminAccounts")
            .WithSummary("List accounts for authoring grant management")
            .Produces<SiteAdminAccountsResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);
        admin.MapPut("/accounts/{accountId:guid}/grants/{role}", SetGrant)
            .WithName("SetSiteAdminAuthoringGrant")
            .WithSummary("Grant or revoke an authoring role")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        return endpoints;
    }

    private static async Task<IResult> ListAccounts(
        int? offset,
        HttpContext context,
        ISiteAdministrationService service,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (offset is < 0)
        {
            return Results.Problem(title: "Offset must not be negative.", statusCode: StatusCodes.Status400BadRequest);
        }
        return Results.Ok(await service.ListAccountsAsync(offset ?? 0, cancellationToken));
    }

    private static async Task<IResult> SetGrant(
        Guid accountId,
        string role,
        SetAuthoringGrantRequest request,
        ClaimsPrincipal user,
        ISiteAdministrationService service,
        CancellationToken cancellationToken)
    {
        var authorRole = role switch
        {
            nameof(AuthorRole.DraftEditor) => AuthorRole.DraftEditor,
            nameof(AuthorRole.Publisher) => AuthorRole.Publisher,
            _ => (AuthorRole?)null
        };
        if (accountId == Guid.Empty || authorRole is null || request.Granted is null)
        {
            return Results.Problem(title: "A valid account, authoring role, and grant state are required.",
                statusCode: StatusCodes.Status400BadRequest);
        }
        if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var actorId) || actorId == Guid.Empty)
        {
            return Results.Problem(title: "The current account is unavailable.",
                statusCode: StatusCodes.Status401Unauthorized);
        }
        var result = await service.SetGrantAsync(
            actorId, accountId, authorRole.Value, request.Granted.Value, cancellationToken);
        return result switch
        {
            GrantChangeResult.Changed or GrantChangeResult.Unchanged => Results.NoContent(),
            GrantChangeResult.Forbidden => Results.Problem(
                title: "Site administrator access is required.", statusCode: StatusCodes.Status403Forbidden),
            GrantChangeResult.AccountNotFound => Results.Problem(
                title: "The account was not found.", statusCode: StatusCodes.Status404NotFound),
            GrantChangeResult.AccountDisabled => Results.Problem(
                title: "Cannot grant access to a disabled account.", statusCode: StatusCodes.Status409Conflict),
            _ => Results.Problem(title: "The grant request is invalid.", statusCode: StatusCodes.Status400BadRequest)
        };
    }
}
