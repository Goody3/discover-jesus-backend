using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using DiscoverJesus.Api;
using DiscoverJesus.Api.Contracts;
using DiscoverJesus.Api.Data;
using DiscoverJesus.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi.Models;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
const long maximumRequestBodySize = 1024 * 1024;
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
var relyingPartyId = builder.Configuration["WebAuthn:RPID"]
    ?? (builder.Environment.IsDevelopment() ? "localhost" : null);
var relyingPartyName = builder.Configuration["WebAuthn:RPName"] ?? "Discover Jesus Content Studio";
var webAuthnOrigins = builder.Configuration.GetSection("WebAuthn:Origins").Get<string[]>()
    ?? (builder.Environment.IsDevelopment() ? ["http://localhost:5173"] : []);

if (allowedOrigins.Any(origin =>
        !Uri.TryCreate(origin, UriKind.Absolute, out var parsedOrigin)
        || parsedOrigin.Scheme is not ("http" or "https")
        || parsedOrigin.UserInfo.Length != 0
        || parsedOrigin.AbsolutePath != "/"
        || parsedOrigin.Query.Length != 0
        || parsedOrigin.Fragment.Length != 0
        || !string.Equals(origin, parsedOrigin.GetLeftPart(UriPartial.Authority), StringComparison.Ordinal)))
{
    throw new InvalidOperationException(
        "Cors:AllowedOrigins entries must be exact http or https origins without paths, trailing slashes, or credentials.");
}

if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException(
        "Configure the SQL Server connection string with ConnectionStrings:DefaultConnection.");
}

if (string.IsNullOrWhiteSpace(relyingPartyId)
    || Uri.CheckHostName(relyingPartyId) == UriHostNameType.Unknown
    || webAuthnOrigins.Length == 0
    || webAuthnOrigins.Any(origin =>
        !Uri.TryCreate(origin, UriKind.Absolute, out var parsedOrigin)
        || parsedOrigin.Scheme is not ("http" or "https")
        || parsedOrigin.UserInfo.Length != 0
        || parsedOrigin.AbsolutePath != "/"
        || parsedOrigin.Query.Length != 0
        || parsedOrigin.Fragment.Length != 0
        || !string.Equals(origin, parsedOrigin.GetLeftPart(UriPartial.Authority), StringComparison.Ordinal)
        || !(string.Equals(parsedOrigin.Host, relyingPartyId, StringComparison.OrdinalIgnoreCase)
            || parsedOrigin.Host.EndsWith("." + relyingPartyId, StringComparison.OrdinalIgnoreCase))))
{
    throw new InvalidOperationException(
        "Configure WebAuthn:RPID and exact WebAuthn:Origins at or below that relying-party host.");
}

if (builder.Environment.IsProduction()
    && (allowedOrigins.Length != 1
        || !webAuthnOrigins.Contains(allowedOrigins[0], StringComparer.OrdinalIgnoreCase)))
{
    throw new InvalidOperationException(
        "Production must configure exactly one Cors:AllowedOrigins entry that is also a WebAuthn:Origins entry.");
}

builder.Services.AddDbContext<DiscoverJesusDbContext>(options =>
    options.UseSqlServer(connectionString));
builder.Services.AddScoped<IReusableContentService, ReusableContentService>();
builder.Services.AddScoped<PasskeyAuthenticationService>();
builder.Services.AddScoped<IRegistrationDuplicateService, RegistrationDuplicateService>();
builder.Services.AddScoped<ISelfRegistrationService, SelfRegistrationService>();
builder.Services.AddScoped<ISiteAdministrationService, SiteAdministrationService>();
RegistrationDataProtection.Configure(builder.Services, builder.Configuration, builder.Environment);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddFido2(options =>
{
    options.RPID = relyingPartyId;
    options.RPName = relyingPartyName;
    options.Origins = webAuthnOrigins.ToHashSet(StringComparer.OrdinalIgnoreCase);
});
builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = AuthorSessionDefaults.Scheme;
        options.DefaultChallengeScheme = AuthorSessionDefaults.Scheme;
        options.DefaultForbidScheme = AuthorSessionDefaults.Scheme;
    })
    .AddScheme<AuthenticationSchemeOptions, AuthorSessionAuthenticationHandler>(
        AuthorSessionDefaults.Scheme,
        _ => { });
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("Author", policy => policy.RequireRole("DraftEditor", "Publisher"));
    options.AddPolicy("Publisher", policy => policy.RequireRole("Publisher"));
    options.AddPolicy("StudioUser", policy =>
        policy.RequireRole("DraftEditor", "Publisher", AuthorSessionDefaults.SiteAdminRole));
    options.AddPolicy("SiteAdmin", policy => policy.RequireRole(AuthorSessionDefaults.SiteAdminRole));
});
builder.WebHost.ConfigureKestrel(options =>
    options.Limits.MaxRequestBodySize = maximumRequestBodySize);
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
{
    if (allowedOrigins.Length > 0)
    {
        policy.WithOrigins(allowedOrigins).AllowCredentials();
    }

    policy.AllowAnyHeader().AllowAnyMethod();
}));
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("published-reader", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            GetClientAddress(context),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 120,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy("authoring", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            GetClientAddress(context),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy("authentication", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            GetClientAddress(context),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy("registration-duplicate", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            GetClientAddress(context),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
});
builder.Services.AddProblemDetails();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SupportNonNullableReferenceTypes();
    options.SchemaFilter<RequestSchemaFilter>();
    options.SchemaFilter<ResponseSchemaFilter>();
    options.OperationFilter<AuthorSecurityOperationFilter>();
    options.AddSecurityDefinition(AuthorSessionDefaults.Scheme, new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.ApiKey,
        In = ParameterLocation.Cookie,
        Name = AuthorSessionDefaults.CookieName,
        Description = "Opaque, secure, HttpOnly author session cookie."
    });
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Discover Jesus Content API",
        Version = "v1",
        Description = "Serves and manages pages, reusable components, data bindings, and action definitions."
    });
});

var app = builder.Build();

app.UseExceptionHandler();
app.UseRouting();
app.UseCors();
app.UseRateLimiter();
app.Use(async (context, next) =>
{
    if (context.Request.ContentLength > maximumRequestBodySize)
    {
        await Results.Problem(
            title: "Request body exceeds the 1 MiB limit.",
            statusCode: StatusCodes.Status413PayloadTooLarge).ExecuteAsync(context);
        return;
    }

    await next();
});
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseAuthentication();
app.UseMiddleware<CsrfProtectionMiddleware>();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new HealthResponse("healthy")))
    .AllowAnonymous()
    .WithName("GetHealth")
    .WithTags("Health")
    .WithSummary("Check API availability")
    .Produces<HealthResponse>();
app.MapContentEndpoints();
app.MapReusableContentEndpoints();
app.MapAuthorAuthenticationEndpoints();
app.MapRegistrationEndpoints();
app.MapSiteAdministrationEndpoints();

app.Run();

static string GetClientAddress(HttpContext context) =>
    context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

public partial class Program;
