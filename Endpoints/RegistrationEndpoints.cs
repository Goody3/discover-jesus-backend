using DiscoverJesus.Api.Contracts;
using DiscoverJesus.Api.Services;
using Microsoft.AspNetCore.RateLimiting;

namespace DiscoverJesus.Api;

public static class RegistrationEndpoints
{
    public static IEndpointRouteBuilder MapRegistrationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/registration/duplicate-check", CheckDuplicate)
            .AllowAnonymous()
            .RequireRateLimiting("registration-duplicate")
            .WithTags("Registration")
            .WithName("CheckDuplicateRegistration")
            .WithSummary("Check whether all registration details match an existing account")
            .WithDescription(
                "Only available when explicitly enabled. A match requires all three details, ignoring " +
                "case and surrounding whitespace in name and email and spaces, parentheses, dashes, " +
                "and periods in mobile numbers. No country code is assumed. The result does not verify " +
                "contact ownership. Responses are not cached; requests are rate limited.")
            .Produces<DuplicateRegistrationCheckResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        endpoints.MapPost("/api/registration/passkey/options", StartSelfRegistration)
            .AllowAnonymous()
            .RequireRateLimiting("authentication")
            .WithTags("Registration")
            .WithName("StartSelfRegistration")
            .WithSummary("Start passkey self-registration")
            .WithDescription(
                "Disabled by default. Rejects a matching profile, including when a legacy client sends " +
                "confirmDuplicate. The continuation contains encrypted registration details; " +
                "do not log or cache it. No account is created until the passkey is verified.")
            .Produces<SelfRegistrationOptionsResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        endpoints.MapPost("/api/registration/passkey", CompleteSelfRegistration)
            .AllowAnonymous()
            .RequireRateLimiting("authentication")
            .WithTags("Registration")
            .WithName("CompleteSelfRegistration")
            .WithSummary("Complete passkey self-registration")
            .WithDescription(
                "Disabled by default. Verifies and consumes the pending challenge, then creates a standard " +
                "account with unverified contact details and no authoring grants. A matching profile is " +
                "rejected at completion. While the challenge is " +
                "valid, retrying the same verified credential returns the existing account; no session is issued.")
            .Produces<SelfRegistrationResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return endpoints;
    }

    private static async Task<IResult> StartSelfRegistration(
        StartSelfRegistrationRequest request,
        HttpContext context,
        IConfiguration configuration,
        ISelfRegistrationService registration,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!configuration.GetValue<bool>("Registration:EnableSelfRegistration"))
        {
            return Results.Problem(title: "Self-registration is unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        try
        {
            return Results.Ok(await registration.StartAsync(
                new RegistrationDetails(request.Name, request.Email, request.Mobile),
                cancellationToken));
        }
        catch (PasskeyRequestException error)
        {
            return Results.Problem(title: error.Message, statusCode: error.StatusCode);
        }
    }

    private static async Task<IResult> CompleteSelfRegistration(
        CompleteSelfRegistrationRequest request,
        HttpContext context,
        IConfiguration configuration,
        ISelfRegistrationService registration,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!configuration.GetValue<bool>("Registration:EnableSelfRegistration"))
        {
            return Results.Problem(title: "Self-registration is unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        if (request.ChallengeId == Guid.Empty || string.IsNullOrEmpty(request.Continuation) || request.Credential is null)
        {
            return Results.Problem(title: "Registration response is invalid.", statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            return Results.Ok(await registration.CompleteAsync(
                request.ChallengeId, request.Continuation, request.Credential, cancellationToken));
        }
        catch (PasskeyRequestException error)
        {
            return Results.Problem(title: error.Message, statusCode: error.StatusCode);
        }
    }

    private static async Task<IResult> CheckDuplicate(
        DuplicateRegistrationCheckRequest request,
        HttpContext context,
        IConfiguration configuration,
        IRegistrationDuplicateService duplicates,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!configuration.GetValue<bool>("Registration:EnableDuplicateCheck"))
        {
            return Results.Problem(
                title: "Registration duplicate checking is unavailable.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (string.IsNullOrWhiteSpace(request.Name)
            || string.IsNullOrWhiteSpace(request.Email)
            || string.IsNullOrWhiteSpace(request.Mobile)
            || request.Name.Length > 256
            || request.Email.Length > 320
            || request.Mobile.Length > 64)
        {
            return Results.Problem(title: "Registration details are invalid.", statusCode: StatusCodes.Status400BadRequest);
        }

        var details = new RegistrationDetails(request.Name, request.Email, request.Mobile);
        try
        {
            RegistrationDuplicateMatcher.Validate(details);
        }
        catch (ArgumentException)
        {
            return Results.Problem(title: "Registration details are invalid.", statusCode: StatusCodes.Status400BadRequest);
        }

        var isDuplicate = await duplicates.HasDuplicateAsync(details, cancellationToken);
        return Results.Ok(new DuplicateRegistrationCheckResponse(isDuplicate));
    }
}
