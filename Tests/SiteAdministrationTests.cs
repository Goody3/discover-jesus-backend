using System.Net;
using System.Net.Http.Json;
using DiscoverJesus.Api.Contracts;
using DiscoverJesus.Api.Data;
using DiscoverJesus.Api.Models;
using DiscoverJesus.Api.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace DiscoverJesus.Api.Tests;

public sealed class SiteAdministrationTests
{
    [Fact]
    public async Task OnlySiteAdminCanManageAuthoringRolesAndMutationsRequireCsrf()
    {
        await using var factory = new SiteAdministrationTestApplication();
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/site-admin/accounts")).StatusCode);

        foreach (var role in new[] { "DraftEditor", "Publisher" })
        {
            using var author = factory.CreateAuthenticatedClient(role);
            Assert.Equal(HttpStatusCode.Forbidden, (await author.GetAsync("/api/site-admin/accounts")).StatusCode);
        }

        using var admin = factory.CreateAuthenticatedClient("SiteAdmin");
        var target = Guid.NewGuid();
        var endpoint = $"/api/site-admin/accounts/{target:D}/grants/Publisher";
        using var noCsrf = new HttpRequestMessage(HttpMethod.Put, endpoint)
        {
            Content = JsonContent.Create(new SetAuthoringGrantRequest(true))
        };
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.SendAsync(noCsrf)).StatusCode);
        Assert.Empty(factory.GrantChanges);

        admin.DefaultRequestHeaders.Add("X-CSRF-Token", TestAuthenticationHandler.CsrfToken);
        using var forbiddenRole = await admin.PutAsJsonAsync(
            $"/api/site-admin/accounts/{target:D}/grants/SiteAdmin", new SetAuthoringGrantRequest(true));
        Assert.Equal(HttpStatusCode.BadRequest, forbiddenRole.StatusCode);
        using var missingState = await admin.PutAsJsonAsync(endpoint, new { });
        Assert.Equal(HttpStatusCode.BadRequest, missingState.StatusCode);
        using var nullState = await admin.PutAsJsonAsync(endpoint, new SetAuthoringGrantRequest(null));
        Assert.Equal(HttpStatusCode.BadRequest, nullState.StatusCode);
        Assert.Empty(factory.GrantChanges);

        using var changed = await admin.PutAsJsonAsync(endpoint, new SetAuthoringGrantRequest(true));
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        var change = Assert.Single(factory.GrantChanges);
        Assert.Equal(TestAuthenticationHandler.AccountId, change.ActorId);
        Assert.Equal(target, change.AccountId);
        Assert.Equal(AuthorRole.Publisher, change.Role);
        Assert.True(change.Granted);
    }

    [Fact]
    public async Task AccountListExcludesContactDetailsAndPagesResults()
    {
        await using var factory = new SiteAdministrationTestApplication();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
            for (var index = 0; index < 51; index++)
            {
                var id = Guid.NewGuid();
                db.AuthorAccounts.Add(new AuthorAccount
                {
                    Id = id, CreatedAt = DateTimeOffset.UtcNow, Version = Guid.NewGuid()
                });
                db.RegisteredAccountProfiles.Add(new RegisteredAccountProfile
                {
                    AccountId = id, Name = "Example", Email = "private@example.test", Mobile = "5550100"
                });
            }
            await db.SaveChangesAsync();
        }

        using var admin = factory.CreateAuthenticatedClient("SiteAdmin");
        using var response = await admin.GetAsync("/api/site-admin/accounts");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("private@example.test", body);
        Assert.DoesNotContain("5550100", body);
        var page = await response.Content.ReadFromJsonAsync<SiteAdminAccountsResponse>();
        Assert.NotNull(page);
        Assert.Equal(50, page.Accounts.Length);
        Assert.True(page.HasMore);
        var lastPage = await admin.GetFromJsonAsync<SiteAdminAccountsResponse>("/api/site-admin/accounts?offset=50");
        Assert.Single(lastPage!.Accounts);
        Assert.False(lastPage.HasMore);
    }

    [Fact]
    public async Task RevokingLastAuthoringGrantDoesNotRevokeSiteAdminSession()
    {
        var options = new DbContextOptionsBuilder<DiscoverJesusDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new DiscoverJesusDbContext(options);
        var accountId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var session = new AuthorWebSession
        {
            Id = Guid.NewGuid(), AccountId = accountId, CredentialId = Guid.NewGuid(),
            SessionTokenHash = new string('A', 64), CsrfTokenHash = new string('B', 64),
            CreatedAt = now, LastActivityAt = now, ExpiresAt = now.AddHours(1)
        };
        db.AuthorAccounts.Add(new AuthorAccount { Id = accountId, CreatedAt = now, Version = Guid.NewGuid() });
        db.SiteAdministrators.Add(new SiteAdministrator { AccountId = accountId, CreatedAt = now });
        db.AuthorGrants.Add(new AuthorGrant { AccountId = accountId, Role = AuthorRole.Publisher });
        db.AuthorWebSessions.Add(session);
        await db.SaveChangesAsync();

        var service = new AuthorAccountService(db, TimeProvider.System);
        Assert.True(await service.SetGrantAsync(
            accountId, AuthorRole.Publisher, false, "test-operator", CancellationToken.None));
        Assert.Null(session.RevokedAt);
    }

    [Fact]
    public async Task BootstrapRequiresAnEnabledAccountWithAPasskeyAndCanOnlyRunOnce()
    {
        var options = new DbContextOptionsBuilder<DiscoverJesusDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        await using var db = new DiscoverJesusDbContext(options);
        var now = DateTimeOffset.UtcNow;
        var accountId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        db.AuthorAccounts.AddRange(
            new AuthorAccount { Id = accountId, CreatedAt = now, Version = Guid.NewGuid() },
            new AuthorAccount { Id = secondId, CreatedAt = now, Version = Guid.NewGuid() });
        await db.SaveChangesAsync();
        var service = new SiteAdministratorBootstrapService(db, TimeProvider.System);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.BootstrapAsync(accountId, "database-operator", CancellationToken.None));
        Assert.Empty(db.SiteAdministrators);
        Assert.Empty(db.AuthorAccountAudits);

        db.AuthorPasskeys.Add(new AuthorPasskey
        {
            Id = Guid.NewGuid(), AccountId = accountId, CredentialId = [1, 2, 3],
            CredentialIdHash = AuthorAuthenticationPrimitives.HashCredentialId([1, 2, 3]),
            PublicKey = [4, 5, 6], Name = "Test passkey", CreatedAt = now
        });
        var account = await db.AuthorAccounts.SingleAsync(item => item.Id == accountId);
        account.DisabledAt = now;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.BootstrapAsync(accountId, "database-operator", CancellationToken.None));
        account.DisabledAt = null;
        await db.SaveChangesAsync();
        await service.BootstrapAsync(accountId, "database-operator", CancellationToken.None);
        Assert.Equal(accountId, (await db.SiteAdministrators.SingleAsync()).AccountId);
        var audit = await db.AuthorAccountAudits.SingleAsync();
        Assert.Equal(accountId, audit.AccountId);
        Assert.Equal("database-operator", audit.Actor);
        Assert.Equal(AuthorAccountAction.SiteAdministratorBootstrapped, audit.Action);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.BootstrapAsync(secondId, "database-operator", CancellationToken.None));
        Assert.Single(db.SiteAdministrators);
        Assert.Single(db.AuthorAccountAudits);

        db.SiteAdministrators.Remove(await db.SiteAdministrators.SingleAsync());
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.BootstrapAsync(accountId, "database-operator", CancellationToken.None));
        Assert.Empty(db.SiteAdministrators);
        Assert.Single(db.AuthorAccountAudits);
    }

    [Fact]
    public async Task SqlServerMigrationBootstrapsAndRevokesSessionsWhenGrantsChange()
    {
        await using var application = await SqlServerIntegrationTestApplication.StartAsync(allowEmptyCatalog: true);
        await using var scope = application.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
        var now = DateTimeOffset.UtcNow;
        var adminId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var adminPasskey = Guid.NewGuid();
        var targetPasskey = Guid.NewGuid();
        var adminSession = Guid.NewGuid();
        var targetSession = Guid.NewGuid();
        db.AuthorAccounts.AddRange(
            new AuthorAccount { Id = adminId, CreatedAt = now, Version = Guid.NewGuid() },
            new AuthorAccount { Id = targetId, CreatedAt = now, Version = Guid.NewGuid() });
        db.AuthorPasskeys.AddRange(
            new AuthorPasskey
            {
                Id = adminPasskey, AccountId = adminId, CredentialId = [1], CredentialIdHash = new string('A', 64),
                PublicKey = [1], Name = "Admin", CreatedAt = now
            },
            new AuthorPasskey
            {
                Id = targetPasskey, AccountId = targetId, CredentialId = [2], CredentialIdHash = new string('B', 64),
                PublicKey = [2], Name = "Target", CreatedAt = now
            });
        db.AuthorWebSessions.AddRange(
            new AuthorWebSession
            {
                Id = adminSession, AccountId = adminId, CredentialId = adminPasskey,
                SessionTokenHash = new string('C', 64), CsrfTokenHash = new string('D', 64),
                CreatedAt = now, LastActivityAt = now, ExpiresAt = now.AddHours(1)
            },
            new AuthorWebSession
            {
                Id = targetSession, AccountId = targetId, CredentialId = targetPasskey,
                SessionTokenHash = new string('E', 64), CsrfTokenHash = new string('F', 64),
                CreatedAt = now, LastActivityAt = now, ExpiresAt = now.AddHours(1)
            });
        await db.SaveChangesAsync();

        var bootstrap = new SiteAdministratorBootstrapService(db, TimeProvider.System);
        await bootstrap.BootstrapAsync(adminId, "integration-operator", CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => bootstrap.BootstrapAsync(targetId, "integration-operator", CancellationToken.None));

        var service = new SiteAdministrationService(db);
        Assert.Equal(GrantChangeResult.Forbidden, await service.SetGrantAsync(
            targetId, targetId, AuthorRole.DraftEditor, true, CancellationToken.None));
        Assert.Equal(GrantChangeResult.Changed, await service.SetGrantAsync(
            adminId, targetId, AuthorRole.DraftEditor, true, CancellationToken.None));
        Assert.Equal(GrantChangeResult.Unchanged, await service.SetGrantAsync(
            adminId, targetId, AuthorRole.DraftEditor, true, CancellationToken.None));
        Assert.Equal(GrantChangeResult.Changed, await service.SetGrantAsync(
            adminId, targetId, AuthorRole.DraftEditor, false, CancellationToken.None));
        Assert.Equal(GrantChangeResult.Changed, await service.SetGrantAsync(
            adminId, adminId, AuthorRole.Publisher, true, CancellationToken.None));
        Assert.Equal(GrantChangeResult.Changed, await service.SetGrantAsync(
            adminId, adminId, AuthorRole.Publisher, false, CancellationToken.None));

        var sessions = await db.AuthorWebSessions.AsNoTracking()
            .Where(session => session.Id == adminSession || session.Id == targetSession)
            .ToDictionaryAsync(session => session.Id);
        Assert.Null(sessions[adminSession].RevokedAt);
        Assert.NotNull(sessions[targetSession].RevokedAt);
        var audits = await db.AuthorAccountAudits.AsNoTracking()
            .Where(audit => audit.AccountId == targetId).OrderBy(audit => audit.Id).ToArrayAsync();
        Assert.Equal(new[] { AuthorAccountAction.Granted, AuthorAccountAction.Revoked },
            audits.Select(audit => audit.Action));
        Assert.All(audits, audit => Assert.Equal(adminId, Guid.Parse(audit.Actor)));
    }

    private sealed class SiteAdministrationTestApplication : WebApplicationFactory<Program>
    {
        private readonly string databaseName = Guid.NewGuid().ToString();
        public List<(Guid ActorId, Guid AccountId, AuthorRole Role, bool Granted)> GrantChanges { get; } = [];

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] =
                        "Server=localhost;Database=SiteAdministrationTests;Integrated Security=True;TrustServerCertificate=True",
                    ["WebAuthn:RPID"] = "localhost",
                    ["WebAuthn:Origins:0"] = "http://localhost:5173"
                }));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<DiscoverJesusDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<DiscoverJesusDbContext>>();
                services.RemoveAll<DiscoverJesusDbContext>();
                services.AddDbContext<DiscoverJesusDbContext>(
                    options => options.UseInMemoryDatabase(databaseName));
                services.RemoveAll<ISiteAdministrationService>();
                services.AddScoped<ISiteAdministrationService>(provider =>
                    new TestSiteAdministrationService(provider.GetRequiredService<DiscoverJesusDbContext>(), GrantChanges));
            });
            builder.ConfigureTestServices(services =>
                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = TestAuthenticationHandler.SchemeName;
                    options.DefaultChallengeScheme = TestAuthenticationHandler.SchemeName;
                    options.DefaultForbidScheme = TestAuthenticationHandler.SchemeName;
                }).AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(
                    TestAuthenticationHandler.SchemeName, _ => { }));
        }

        public HttpClient CreateAuthenticatedClient(string role)
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Add("X-Test-Auth", "enabled");
            client.DefaultRequestHeaders.Add("X-Test-Roles", role);
            return client;
        }
    }

    private sealed class TestSiteAdministrationService(
        DiscoverJesusDbContext db,
        List<(Guid ActorId, Guid AccountId, AuthorRole Role, bool Granted)> changes)
        : ISiteAdministrationService
    {
        public Task<SiteAdminAccountsResponse> ListAccountsAsync(int offset, CancellationToken cancellationToken) =>
            new SiteAdministrationService(db).ListAccountsAsync(offset, cancellationToken);

        public Task<GrantChangeResult> SetGrantAsync(
            Guid actorId, Guid accountId, AuthorRole role, bool granted, CancellationToken cancellationToken)
        {
            changes.Add((actorId, accountId, role, granted));
            return Task.FromResult(GrantChangeResult.Changed);
        }
    }
}
