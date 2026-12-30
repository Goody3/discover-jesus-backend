using System.Net;
using System.Net.Http.Json;
using System.Formats.Cbor;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Data.Common;
using DiscoverJesus.Api.Contracts;
using DiscoverJesus.Api.Data;
using DiscoverJesus.Api.Models;
using DiscoverJesus.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace DiscoverJesus.Api.Tests;

public sealed class RegistrationEndpointTests
{
    private static readonly DuplicateRegistrationCheckRequest Details =
        new("Alex Example", "alex@example.com", "+1 555 0100");

    [Fact]
    public async Task DuplicateCheckIsDisabledByDefault()
    {
        await using var factory = new RegistrationTestApplication(null);
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/registration/duplicate-check", Details);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task AnonymousDuplicateCheckReturnsOnlyWhetherAllDetailsMatch()
    {
        await using var factory = new RegistrationTestApplication(true);
        using var client = factory.CreateClient();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
            var accountId = Guid.NewGuid();
            db.AuthorAccounts.Add(new AuthorAccount
            {
                Id = accountId,
                CreatedAt = DateTimeOffset.UtcNow,
                Version = Guid.NewGuid()
            });
            db.RegisteredAccountProfiles.Add(new RegisteredAccountProfile
            {
                AccountId = accountId,
                Name = Details.Name,
                Email = Details.Email,
                Mobile = Details.Mobile
            });
            await db.SaveChangesAsync();
        }

        using var match = await client.PostAsJsonAsync(
            "/api/registration/duplicate-check",
            new DuplicateRegistrationCheckRequest(" ALEX EXAMPLE ", "ALEX@example.com", "+1 (555) 01-00"));
        Assert.Equal(HttpStatusCode.OK, match.StatusCode);
        Assert.Equal("no-store", match.Headers.CacheControl?.ToString());
        Assert.Equal("""{"isDuplicate":true}""", await match.Content.ReadAsStringAsync());

        using var partial = await client.PostAsJsonAsync(
            "/api/registration/duplicate-check", Details with { Name = "Another Name" });
        Assert.Equal(HttpStatusCode.OK, partial.StatusCode);
        Assert.Equal("""{"isDuplicate":false}""", await partial.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("", "alex@example.com", "+1 555 0100")]
    [InlineData("Alex", " ", "+1 555 0100")]
    [InlineData("Alex", "alex@example.com", "( - . )")]
    public async Task InvalidDetailsReturnBadRequest(string name, string email, string mobile)
    {
        await using var factory = new RegistrationTestApplication(true);
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync(
            "/api/registration/duplicate-check", new DuplicateRegistrationCheckRequest(name, email, mobile));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task NullAndOversizedDetailsReturnBadRequest()
    {
        await using var factory = new RegistrationTestApplication(true);
        using var client = factory.CreateClient();
        using var missing = await client.PostAsJsonAsync(
            "/api/registration/duplicate-check", new { name = (string?)null, email = Details.Email, mobile = Details.Mobile });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        using var oversized = await client.PostAsJsonAsync(
            "/api/registration/duplicate-check", Details with { Mobile = new string('1', 65) });
        Assert.Equal(HttpStatusCode.BadRequest, oversized.StatusCode);
    }

    [Fact]
    public async Task DuplicateChecksHaveASeparateRateLimit()
    {
        await using var factory = new RegistrationTestApplication(true);
        using var client = factory.CreateClient();
        for (var index = 0; index < 10; index++)
        {
            using var response = await client.PostAsJsonAsync("/api/registration/duplicate-check", Details);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using var limited = await client.PostAsJsonAsync("/api/registration/duplicate-check", Details);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        using var signIn = await client.PostAsync("/api/auth/sign-in/options", null);
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.Unauthorized)]
    [InlineData(true, HttpStatusCode.OK)]
    public async Task RegisteredProfilesDoNotBypassAuthorGrantChecks(bool hasGrant, HttpStatusCode expectedStatus)
    {
        await using var factory = new RegistrationTestApplication(true);
        using var client = factory.CreateClient();
        var accountId = Guid.NewGuid();
        var passkeyId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var token = AuthorAuthenticationPrimitives.CreateToken();
        var now = DateTimeOffset.UtcNow;

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
            db.AuthorAccounts.Add(new AuthorAccount { Id = accountId, CreatedAt = now, Version = Guid.NewGuid() });
            db.RegisteredAccountProfiles.Add(new RegisteredAccountProfile
            {
                AccountId = accountId,
                Name = Details.Name,
                Email = Details.Email,
                Mobile = Details.Mobile
            });
            db.AuthorPasskeys.Add(new AuthorPasskey
            {
                Id = passkeyId,
                AccountId = accountId,
                CredentialId = [1, 2, 3],
                CredentialIdHash = AuthorAuthenticationPrimitives.HashCredentialId([1, 2, 3]),
                PublicKey = [4, 5, 6],
                Name = "Test passkey",
                CreatedAt = now
            });
            db.AuthorWebSessions.Add(new AuthorWebSession
            {
                Id = sessionId,
                AccountId = accountId,
                CredentialId = passkeyId,
                SessionTokenHash = AuthorAuthenticationPrimitives.HashToken(token),
                CsrfTokenHash = AuthorAuthenticationPrimitives.HashToken(AuthorAuthenticationPrimitives.CreateToken()),
                CreatedAt = now,
                LastActivityAt = now,
                ExpiresAt = now.AddHours(1)
            });
            if (hasGrant)
            {
                db.AuthorGrants.Add(new AuthorGrant { AccountId = accountId, Role = AuthorRole.DraftEditor });
            }
            await db.SaveChangesAsync();
        }

        client.DefaultRequestHeaders.Add("Cookie", $"{AuthorSessionDefaults.CookieName}={token}");
        using var authoring = await client.GetAsync("/api/pages/");
        Assert.Equal(expectedStatus, authoring.StatusCode);
        using var anonymous = factory.CreateClient();
        using var published = await anonymous.GetAsync("/api/content/pages?locale=en-US");
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        await using var verification = factory.Services.CreateAsyncScope();
        var storedSession = await verification.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>()
            .AuthorWebSessions.SingleAsync(item => item.Id == sessionId);
        Assert.Equal(!hasGrant, storedSession.RevokedAt is not null);
    }

    [Fact]
    public async Task SiteAdminOnlySessionCanManageOwnSessionButNotAuthorContent()
    {
        await using var factory = new RegistrationTestApplication(true);
        using var client = factory.CreateClient();
        var accountId = Guid.NewGuid();
        var passkeyId = Guid.NewGuid();
        var token = AuthorAuthenticationPrimitives.CreateToken();
        var now = DateTimeOffset.UtcNow;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
            db.AuthorAccounts.Add(new AuthorAccount { Id = accountId, CreatedAt = now, Version = Guid.NewGuid() });
            db.SiteAdministrators.Add(new SiteAdministrator { AccountId = accountId, CreatedAt = now });
            db.AuthorPasskeys.Add(new AuthorPasskey
            {
                Id = passkeyId, AccountId = accountId, CredentialId = [1, 2, 3],
                CredentialIdHash = AuthorAuthenticationPrimitives.HashCredentialId([1, 2, 3]),
                PublicKey = [4, 5, 6], Name = "Test passkey", CreatedAt = now
            });
            db.AuthorWebSessions.Add(new AuthorWebSession
            {
                Id = Guid.NewGuid(), AccountId = accountId, CredentialId = passkeyId,
                SessionTokenHash = AuthorAuthenticationPrimitives.HashToken(token),
                CsrfTokenHash = AuthorAuthenticationPrimitives.HashToken(AuthorAuthenticationPrimitives.CreateToken()),
                CreatedAt = now, LastActivityAt = now, ExpiresAt = now.AddHours(1)
            });
            await db.SaveChangesAsync();
        }

        client.DefaultRequestHeaders.Add("Cookie", $"{AuthorSessionDefaults.CookieName}={token}");
        using var session = await client.GetAsync("/api/auth/session");
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        var result = await session.Content.ReadFromJsonAsync<AuthorSessionResponse>();
        Assert.Equal(new[] { "SiteAdmin" }, result!.Roles);
        using var authoring = await client.GetAsync("/api/pages/");
        Assert.Equal(HttpStatusCode.Forbidden, authoring.StatusCode);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
            db.SiteAdministrators.Remove(await db.SiteAdministrators.SingleAsync(item => item.AccountId == accountId));
            await db.SaveChangesAsync();
        }
        using var revoked = await client.GetAsync("/api/auth/session");
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    [Fact]
    public async Task SelfRegistrationIsDisabledByDefault()
    {
        await using var factory = new RegistrationTestApplication(true);
        using var client = factory.CreateClient();
        using var start = await client.PostAsJsonAsync("/api/registration/passkey/options",
            new StartSelfRegistrationRequest(Details.Name, Details.Email, Details.Mobile, false));
        using var complete = await client.PostAsJsonAsync("/api/registration/passkey",
            new { challengeId = Guid.NewGuid(), continuation = "unused", credential = new { } });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, start.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, complete.StatusCode);
        Assert.Equal("no-store", start.Headers.CacheControl?.ToString());
        Assert.Equal("no-store", complete.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task SelfRegistrationAcceptsOnlyExplicitWebAuthnOrigins()
    {
        await using var factory = new RegistrationTestApplication(
            true, true, additionalWebAuthnOrigin: "http://localhost:5174");
        using var client = factory.CreateClient();
        var pending = await StartRegistration(client, false);

        using var unlisted = await CompleteRegistration(client, pending, origin: "http://localhost:5175");
        Assert.Equal(HttpStatusCode.Unauthorized, unlisted.StatusCode);
        using var listed = await CompleteRegistration(client, pending, origin: "http://localhost:5174");
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
    }

    [Fact]
    public async Task SqlServerSelfRegistrationCreatesGrantlessAccountsAndSupportsRetry()
    {
        await using var application = await SqlServerIntegrationTestApplication.StartAsync(
            allowEmptyCatalog: true, enableSelfRegistration: true);
        var client = application.Client;
        client.DefaultRequestHeaders.Remove("X-Test-Auth");
        client.DefaultRequestHeaders.Remove("X-CSRF-Token");
        await AssertGrantlessRegistrationAndRetry(client, application.CreateScope, existingAccounts: 1);
    }

    [Fact]
    public async Task SqlServerConcurrentCompletionAndFailedSaveRemainAtomic()
    {
        var barrier = new RegistrationSaveBarrier();
        var failure = new RegistrationSaveFailure();
        var lockProbe = new RegistrationLockProbe();
        await using var application = await SqlServerIntegrationTestApplication.StartAsync(
            true, true, interceptors: [barrier, failure, lockProbe]);
        var client = application.Client;
        client.DefaultRequestHeaders.Remove("X-Test-Auth");
        client.DefaultRequestHeaders.Remove("X-CSRF-Token");

        var firstPending = await StartRegistration(client, false);
        var secondPending = await StartRegistration(client, false);
        var firstRequest = CreateRegistrationRequest(firstPending);
        var secondRequest = CreateRegistrationRequest(secondPending);
        barrier.Enabled = true;
        var firstCompletion = client.PostAsJsonAsync("/api/registration/passkey", firstRequest);
        await barrier.FirstArrival.WaitAsync(TimeSpan.FromSeconds(10));
        var secondCompletion = client.PostAsJsonAsync("/api/registration/passkey", secondRequest);
        try
        {
            await lockProbe.SecondQuery.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(500);
            Assert.False(secondCompletion.IsCompleted);
            Assert.Equal(1, barrier.Arrivals);
        }
        finally
        {
            barrier.Release();
        }
        var completions = await Task.WhenAll(firstCompletion, secondCompletion);
        using var first = completions[0];
        using var second = completions[1];
        Assert.Equal(1, barrier.Arrivals);
        Assert.Single(completions, response => response.StatusCode == HttpStatusCode.OK);
        Assert.Single(completions, response => response.StatusCode == HttpStatusCode.Conflict);
        var winner = completions.Single(response => response.StatusCode == HttpStatusCode.OK);
        var accountId = (await winner.Content.ReadFromJsonAsync<SelfRegistrationResponse>())!.AccountId;
        barrier.Enabled = false;

        using var retry = await client.PostAsJsonAsync("/api/registration/passkey",
            winner == first ? firstRequest : secondRequest);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(accountId, (await retry.Content.ReadFromJsonAsync<SelfRegistrationResponse>())!.AccountId);

        var failedPending = await StartRegistration(client, false, Details with { Name = "Another Name" });
        var failedChallengeId = Guid.Parse(failedPending["challengeId"]!.ToString());
        var failedRequest = CreateRegistrationRequest(failedPending);
        failure.Enabled = true;
        using var failed = await client.PostAsJsonAsync("/api/registration/passkey", failedRequest);
        failure.Enabled = false;
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.True(failure.Injected);
        Assert.True(failure.HadTransaction);

        await using (var scope = application.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
            Assert.Equal(2, await db.AuthorAccounts.CountAsync());
            Assert.Single(await db.RegisteredAccountProfiles.ToListAsync());
            Assert.Single(await db.AuthorPasskeys.ToListAsync());
            Assert.Single(await db.AuthorAccountAudits.ToListAsync());
            var challenge = await db.AuthorWebAuthnChallenges.SingleAsync(item => item.Id == failedChallengeId);
            Assert.Null(challenge.ConsumedAt);
            Assert.Null(challenge.AccountId);
        }

        using var recovered = await client.PostAsJsonAsync("/api/registration/passkey", failedRequest);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        var recoveredId = (await recovered.Content.ReadFromJsonAsync<SelfRegistrationResponse>())!.AccountId;
        Assert.NotEqual(accountId, recoveredId);
        await using var verification = application.CreateScope();
        var stored = verification.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
        Assert.Equal(3, await stored.AuthorAccounts.CountAsync());
        Assert.Equal(2, await stored.RegisteredAccountProfiles.CountAsync());
        Assert.Equal(2, await stored.AuthorPasskeys.CountAsync());
        Assert.Equal(2, await stored.AuthorAccountAudits.CountAsync());
        Assert.Equal(2, await stored.AuthorWebAuthnChallenges.CountAsync(item => item.ConsumedAt != null));
        Assert.False(await stored.AuthorGrants.AnyAsync(
            grant => grant.AccountId == accountId || grant.AccountId == recoveredId));
        Assert.Empty(await stored.AuthorWebSessions.ToListAsync());
    }

    [Fact]
    public async Task RegistrationSaveBarrierHoldsAndReleasesWriter()
    {
        var barrier = new RegistrationSaveBarrier { Enabled = true };
        var options = new DbContextOptionsBuilder<DiscoverJesusDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).AddInterceptors(barrier).Options;
        await using var first = new DiscoverJesusDbContext(options);
        first.RegisteredAccountProfiles.Add(new RegisteredAccountProfile
            { AccountId = Guid.NewGuid(), Name = "One", Email = "one@example.com", Mobile = "111" });

        var firstSave = first.SaveChangesAsync();
        await barrier.FirstArrival.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(firstSave.IsCompleted);
        barrier.Release();
        await firstSave.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, barrier.Arrivals);
    }

    [Fact]
    public async Task SelfRegistrationCreatesGrantlessAccountsAndSupportsRetry()
    {
        await using var factory = new RegistrationTestApplication(true, true);
        using var client = factory.CreateClient();
        await AssertGrantlessRegistrationAndRetry(
            client, () => factory.Services.CreateAsyncScope(), existingAccounts: 0);
    }

    private static async Task AssertGrantlessRegistrationAndRetry(
        HttpClient client, Func<AsyncServiceScope> createScope, int existingAccounts)
    {
        var pending = await StartRegistration(client, false);

        using var invalid = await CompleteRegistration(client, pending, origin: "https://attacker.example");
        Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);
        await using (var scope = createScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
            Assert.Empty(await db.RegisteredAccountProfiles.ToListAsync());
            Assert.Empty(await db.AuthorPasskeys.ToListAsync());
            Assert.Equal(existingAccounts, await db.AuthorAccounts.CountAsync());
            Assert.Null((await db.AuthorWebAuthnChallenges.SingleAsync()).ConsumedAt);
        }

        var request = CreateRegistrationRequest(pending);
        using var completed = await client.PostAsJsonAsync("/api/registration/passkey", request);
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        Assert.Equal("no-store", completed.Headers.CacheControl?.ToString());
        Assert.False(completed.Headers.Contains("Set-Cookie"));
        var accountId = (await completed.Content.ReadFromJsonAsync<SelfRegistrationResponse>())!.AccountId;

        using var retry = await client.PostAsJsonAsync("/api/registration/passkey", request);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(accountId, (await retry.Content.ReadFromJsonAsync<SelfRegistrationResponse>())!.AccountId);

        using var duplicate = await client.PostAsJsonAsync("/api/registration/passkey/options",
            new StartSelfRegistrationRequest(Details.Name, Details.Email, Details.Mobile, false));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        using var legacyConfirmation = await client.PostAsJsonAsync("/api/registration/passkey/options",
            new StartSelfRegistrationRequest(Details.Name, Details.Email, Details.Mobile, true));
        Assert.Equal(HttpStatusCode.Conflict, legacyConfirmation.StatusCode);

        using var substituted = await CompleteRegistration(client, pending);
        Assert.Equal(HttpStatusCode.Unauthorized, substituted.StatusCode);
        using var authoring = await client.GetAsync("/api/pages/");
        Assert.Equal(HttpStatusCode.Unauthorized, authoring.StatusCode);

        await using var verification = createScope();
        var storedDb = verification.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
        Assert.Equal(existingAccounts + 1, await storedDb.AuthorAccounts.CountAsync());
        var profiles = await storedDb.RegisteredAccountProfiles.ToListAsync();
        Assert.Single(profiles);
        Assert.All(profiles, profile =>
        {
            Assert.Equal(accountId, profile.AccountId);
            Assert.Equal(Details.Name, profile.Name);
            Assert.Equal(Details.Email, profile.Email);
            Assert.Equal(Details.Mobile, profile.Mobile);
            Assert.Null(profile.EmailVerifiedAt);
            Assert.Null(profile.MobileVerifiedAt);
        });
        var passkeys = await storedDb.AuthorPasskeys.ToListAsync();
        Assert.Single(passkeys);
        Assert.Contains(passkeys, passkey => passkey.AccountId == accountId);
        Assert.False(await storedDb.AuthorGrants.AnyAsync(grant => grant.AccountId == accountId));
        Assert.Empty(await storedDb.AuthorWebSessions.ToListAsync());
        Assert.Equal(1, await storedDb.AuthorAccountAudits.CountAsync(audit => audit.AccountId == accountId));
        Assert.Equal(1, await storedDb.AuthorWebAuthnChallenges.CountAsync(
            challenge => challenge.ConsumedAt != null && challenge.AccountId == accountId));
    }

    [Fact]
    public async Task SelfRegistrationRejectsDuplicateArisingAfterOptions()
    {
        await using var factory = new RegistrationTestApplication(true, true);
        using var client = factory.CreateClient();
        var first = await StartRegistration(client, false);
        var second = await StartRegistration(client, false);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
            var stored = (await db.AuthorWebAuthnChallenges.ToListAsync())[0];
            Assert.DoesNotContain(Details.Name, stored.OptionsJson);
            Assert.DoesNotContain(Details.Email, stored.OptionsJson);
            Assert.DoesNotContain(Details.Mobile, stored.OptionsJson);
            Assert.Empty(await db.AuthorAccounts.ToListAsync());
        }

        using var completed = await CompleteRegistration(client, first);
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        Assert.Equal("no-store", completed.Headers.CacheControl?.ToString());
        using var duplicate = await client.PostAsJsonAsync("/api/registration/passkey/options",
            new StartSelfRegistrationRequest($" {Details.Name.ToUpperInvariant()} ", $" {Details.Email.ToUpperInvariant()} ",
                Details.Mobile.Replace(" ", "").Replace("-", ""), true));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        using var secondCompleted = await CompleteRegistration(client, second);
        Assert.Equal(HttpStatusCode.Conflict, secondCompleted.StatusCode);

        await using var verification = factory.Services.CreateAsyncScope();
        var storedDb = verification.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
        Assert.Equal(1, await storedDb.AuthorAccounts.CountAsync());
        Assert.Equal(1, await storedDb.AuthorPasskeys.CountAsync());
        Assert.Empty(await storedDb.AuthorGrants.ToListAsync());
        Assert.Empty(await storedDb.AuthorWebSessions.ToListAsync());
        var profiles = await storedDb.RegisteredAccountProfiles.ToListAsync();
        Assert.Single(profiles);
        Assert.All(profiles, profile =>
        {
            Assert.Equal(Details.Name, profile.Name);
            Assert.Equal(Details.Email, profile.Email);
            Assert.Equal(Details.Mobile, profile.Mobile);
            Assert.Null(profile.EmailVerifiedAt);
            Assert.Null(profile.MobileVerifiedAt);
        });
        Assert.Equal(1, await storedDb.AuthorWebAuthnChallenges.CountAsync(item => item.ConsumedAt != null));
    }

    [Theory]
    [InlineData("Other Name", null, null)]
    [InlineData(null, "other@example.com", null)]
    [InlineData(null, null, "5551234567")]
    public async Task SelfRegistrationAllowsEachPartialMatch(string? name, string? email, string? mobile)
    {
        await using var factory = new RegistrationTestApplication(true, true);
        using var client = factory.CreateClient();
        var first = await StartRegistration(client, false);
        using var completed = await CompleteRegistration(client, first);
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var changed = Details with
        {
            Name = name ?? Details.Name,
            Email = email ?? Details.Email,
            Mobile = mobile ?? Details.Mobile
        };
        var second = await StartRegistration(client, false, changed);
        using var secondCompleted = await CompleteRegistration(client, second);
        Assert.Equal(HttpStatusCode.OK, secondCompleted.StatusCode);
    }

    [Fact]
    public async Task SelfRegistrationRejectsWrongBindingInvalidAttestationAndDifferentCredential()
    {
        await using var factory = new RegistrationTestApplication(true, true);
        using var client = factory.CreateClient();
        var pending = await StartRegistration(client, false);
        using var wrongContinuation = await CompleteRegistration(client, pending, continuation: "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, wrongContinuation.StatusCode);
        using var malformed = await client.PostAsJsonAsync("/api/registration/passkey", new
        {
            challengeId = pending["challengeId"]!.ToString(),
            continuation = pending["continuation"]!.ToString(),
            credential = new { id = "AQ", rawId = "AQ", type = "public-key", response = (object?)null, clientExtensionResults = new { } }
        });
        Assert.True(malformed.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized);
        using var wrongOrigin = await CompleteRegistration(client, pending, origin: "https://attacker.example");
        Assert.Equal(HttpStatusCode.Unauthorized, wrongOrigin.StatusCode);
        using var wrongChallenge = await CompleteRegistration(client, pending, alterChallenge: true);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongChallenge.StatusCode);
        using var unverifiedUser = await CompleteRegistration(client, pending, userVerified: false);
        Assert.Equal(HttpStatusCode.Unauthorized, unverifiedUser.StatusCode);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
            Assert.Empty(await db.AuthorAccounts.ToListAsync());
        }

        var credentialId = RandomNumberGenerator.GetBytes(32);
        using var completed = await CompleteRegistration(client, pending, credentialId: credentialId);
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        using var replay = await CompleteRegistration(client, pending, credentialId: credentialId);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        var another = await StartRegistration(client, false, Details with { Name = "Another Name" });
        using var duplicateCredential = await CompleteRegistration(client, another, credentialId: credentialId);
        Assert.Equal(HttpStatusCode.Unauthorized, duplicateCredential.StatusCode);

        await using var verification = factory.Services.CreateAsyncScope();
        Assert.Single(await verification.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>().AuthorAccounts.ToListAsync());
    }

    [Fact]
    public async Task CompletedSelfRegistrationCanBeRetriedWithTheSameCredentialBeforeExpiry()
    {
        var clock = new AdjustableClock(DateTimeOffset.UtcNow);
        await using var factory = new RegistrationTestApplication(true, true, clock);
        using var client = factory.CreateClient();
        var pending = await StartRegistration(client, false);
        var credentialId = RandomNumberGenerator.GetBytes(32);
        var originalRequest = CreateRegistrationRequest(pending, credentialId: credentialId);

        using var completed = await client.PostAsJsonAsync("/api/registration/passkey", originalRequest);
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var accountId = (await completed.Content.ReadFromJsonAsync<SelfRegistrationResponse>())!.AccountId;
        using var retry = await client.PostAsJsonAsync("/api/registration/passkey", originalRequest);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(accountId, (await retry.Content.ReadFromJsonAsync<SelfRegistrationResponse>())!.AccountId);

        using var differentKey = await CompleteRegistration(client, pending, credentialId: credentialId);
        Assert.Equal(HttpStatusCode.Unauthorized, differentKey.StatusCode);
        using var differentCredential = await CompleteRegistration(client, pending);
        Assert.Equal(HttpStatusCode.Unauthorized, differentCredential.StatusCode);
        using var wrongContinuation = await CompleteRegistration(client, pending, continuation: "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, wrongContinuation.StatusCode);
        using var wrongOrigin = await CompleteRegistration(client, pending,
            origin: "https://attacker.example", credentialId: credentialId);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongOrigin.StatusCode);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
            Assert.Single(await db.AuthorAccounts.ToListAsync());
            Assert.Single(await db.RegisteredAccountProfiles.ToListAsync());
            Assert.Single(await db.AuthorPasskeys.ToListAsync());
            Assert.Single(await db.AuthorAccountAudits.ToListAsync());
            Assert.Empty(await db.AuthorGrants.ToListAsync());
            Assert.Empty(await db.AuthorWebSessions.ToListAsync());
            Assert.Equal(accountId, (await db.AuthorWebAuthnChallenges.SingleAsync()).AccountId);
        }

        clock.Now = clock.Now.AddMinutes(5);
        using var expired = await client.PostAsJsonAsync("/api/registration/passkey", originalRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
    }

    [Fact]
    public async Task ExpiredSelfRegistrationCreatesNoAccount()
    {
        var clock = new AdjustableClock(DateTimeOffset.UtcNow);
        await using var factory = new RegistrationTestApplication(true, true, clock);
        using var client = factory.CreateClient();
        var pending = await StartRegistration(client, false);
        clock.Now = clock.Now.AddMinutes(5);

        using var completed = await CompleteRegistration(client, pending);
        Assert.Equal(HttpStatusCode.Unauthorized, completed.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>().AuthorAccounts.ToListAsync());
    }

    [Fact]
    public async Task RevokedCredentialCannotConfirmAnEarlierRegistration()
    {
        await using var factory = new RegistrationTestApplication(true, true);
        using var client = factory.CreateClient();
        var pending = await StartRegistration(client, false);
        var originalRequest = CreateRegistrationRequest(pending);
        using var completed = await client.PostAsJsonAsync("/api/registration/passkey", originalRequest);
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
            (await db.AuthorPasskeys.SingleAsync()).RevokedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        using var retry = await client.PostAsJsonAsync("/api/registration/passkey", originalRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, retry.StatusCode);
    }

    [Fact]
    public async Task ASecondPasskeyOnTheSameAccountCannotConfirmTheFirstRegistration()
    {
        await using var factory = new RegistrationTestApplication(true, true);
        using var client = factory.CreateClient();
        var pending = await StartRegistration(client, false);
        var originalRequest = CreateRegistrationRequest(pending);
        using var completed = await client.PostAsJsonAsync("/api/registration/passkey", originalRequest);
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var accountId = (await completed.Content.ReadFromJsonAsync<SelfRegistrationResponse>())!.AccountId;

        var secondId = RandomNumberGenerator.GetBytes(32);
        byte[] secondPublicKey = [];
        var secondRequest = CreateRegistrationRequest(
            pending, credentialId: secondId, capturePublicKey: key => secondPublicKey = key);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
            db.AuthorPasskeys.Add(new AuthorPasskey
            {
                Id = Guid.NewGuid(),
                AccountId = accountId,
                CredentialId = secondId,
                CredentialIdHash = AuthorAuthenticationPrimitives.HashCredentialId(secondId),
                PublicKey = secondPublicKey,
                Name = "Another passkey",
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var substituted = await client.PostAsJsonAsync("/api/registration/passkey", secondRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, substituted.StatusCode);
        using var retry = await client.PostAsJsonAsync("/api/registration/passkey", originalRequest);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
    }

    [Fact]
    public async Task RegistrationOptionsMatchTheNativeClientRequestMapping()
    {
        await using var factory = new RegistrationTestApplication(true, true);
        using var client = factory.CreateClient();
        var pending = await StartRegistration(client, false);
        var options = pending["options"]!;

        Assert.Equal("none", options["attestation"]?.GetValue<string>());
        Assert.Contains(options["pubKeyCredParams"]!.AsArray(), parameter =>
            parameter?["type"]?.GetValue<string>() == "public-key"
            && parameter["alg"]?.GetValue<int>() == -7);
        Assert.True(options["excludeCredentials"] is null || options["excludeCredentials"]!.AsArray().Count == 0);
        Assert.True(options["extensions"] is null || options["extensions"]!.AsObject().Count == 0);
        Assert.True(options["authenticatorSelection"]!["authenticatorAttachment"] is null
            || options["authenticatorSelection"]!["authenticatorAttachment"]!.GetValue<string>() == "platform");
    }

    [Fact]
    public async Task SelfRegisteredPasskeyCanSignInToStudioOnlyAfterAuthoringGrant()
    {
        await using var factory = new RegistrationTestApplication(
            true, true, additionalWebAuthnOrigin: "http://localhost:5174");
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        await AssertSelfRegisteredPasskeyCanSignInToStudio(
            client, () => factory.Services.CreateAsyncScope());
    }

    [Fact]
    public async Task SqlServerSelfRegisteredPasskeyCanSignInToStudioOnlyAfterAuthoringGrant()
    {
        await using var application = await SqlServerIntegrationTestApplication.StartAsync(
            allowEmptyCatalog: true, enableSelfRegistration: true, useRealAuthentication: true,
            additionalWebAuthnOrigin: "http://localhost:5174");
        await AssertSelfRegisteredPasskeyCanSignInToStudio(application.Client, application.CreateScope);
    }

    [Fact]
    public async Task SelfRegisteredAuthorCanRecoverWithOperatorInvitation()
    {
        await using var factory = new RegistrationTestApplication(true, true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        await AssertSelfRegisteredAuthorCanRecover(client, () => factory.Services.CreateAsyncScope());
    }

    [Fact]
    public async Task SqlServerSelfRegisteredAuthorCanRecoverWithOperatorInvitation()
    {
        await using var application = await SqlServerIntegrationTestApplication.StartAsync(
            allowEmptyCatalog: true, enableSelfRegistration: true, useRealAuthentication: true);
        await AssertSelfRegisteredAuthorCanRecover(application.Client, application.CreateScope);
    }

    private static async Task AssertSelfRegisteredAuthorCanRecover(
        HttpClient client, Func<AsyncServiceScope> createScope)
    {
        var pending = await StartRegistration(client, false);
        using var completed = await CompleteRegistration(client, pending);
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var accountId = (await completed.Content.ReadFromJsonAsync<SelfRegistrationResponse>())!.AccountId;

        string invitation;
        await using (var scope = createScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
            var accountService = new AuthorAccountService(db, TimeProvider.System);
            Assert.True(await accountService.SetGrantAsync(
                accountId, AuthorRole.DraftEditor, true, "test-operator", CancellationToken.None));
            var passkeyService = scope.ServiceProvider.GetRequiredService<PasskeyAuthenticationService>();
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => passkeyService.IssueInvitationAsync(accountId, "test-operator", CancellationToken.None));
            var original = await db.AuthorPasskeys.SingleAsync(passkey => passkey.AccountId == accountId);
            Assert.True(await passkeyService.RevokePasskeyForOperatorAsync(
                accountId, original.Id, "test-operator", CancellationToken.None));
            invitation = await passkeyService.IssueInvitationAsync(accountId, "test-operator", CancellationToken.None);
            Assert.True(await db.AuthorAccountAudits.AnyAsync(audit =>
                audit.AccountId == accountId && audit.Action == AuthorAccountAction.CredentialRevoked
                && audit.Actor == "test-operator"));
            Assert.True(await db.AuthorAccountAudits.AnyAsync(audit =>
                audit.AccountId == accountId && audit.Action == AuthorAccountAction.InvitationIssued
                && audit.Actor == "test-operator"));
        }

        using var optionsResponse = await client.PostAsJsonAsync(
            "/api/auth/invitations/registration-options", new InvitationRegistrationOptionsRequest(invitation));
        Assert.Equal(HttpStatusCode.OK, optionsResponse.StatusCode);
        var recoveryOptions = JsonNode.Parse(await optionsResponse.Content.ReadAsStringAsync())!;
        var recoveryRequest = JsonSerializer.SerializeToNode(
            CreateRegistrationRequest(recoveryOptions, continuation: "unused"))!;
        recoveryRequest.AsObject().Remove("continuation");
        recoveryRequest["invitationToken"] = invitation;
        recoveryRequest["name"] = "Recovered test passkey";
        using var recovered = await client.PostAsJsonAsync("/api/auth/invitations/registration", recoveryRequest);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        var session = (await recovered.Content.ReadFromJsonAsync<AuthorSessionResponse>())!;
        Assert.Equal(accountId, session.AccountId);
        Assert.Contains("DraftEditor", session.Roles);

        using var replayed = await client.PostAsJsonAsync("/api/auth/invitations/registration", recoveryRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, replayed.StatusCode);
        await using var verification = createScope();
        var stored = verification.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
        var passkeys = await stored.AuthorPasskeys.Where(passkey => passkey.AccountId == accountId).ToListAsync();
        Assert.Equal(2, passkeys.Count);
        Assert.Single(passkeys, passkey => passkey.RevokedAt is null);
        Assert.Single(passkeys, passkey => passkey.RevokedAt is not null);
        Assert.True(await stored.AuthorGrants.AnyAsync(
            grant => grant.AccountId == accountId && grant.Role == AuthorRole.DraftEditor));
    }

    private static async Task AssertSelfRegisteredPasskeyCanSignInToStudio(
        HttpClient client, Func<AsyncServiceScope> createScope)
    {
        var pending = await StartRegistration(client, false);
        var credentialId = RandomNumberGenerator.GetBytes(32);
        ECParameters privateKey = default;
        var registration = CreateRegistrationRequest(
            pending, origin: "http://localhost:5174", credentialId: credentialId,
            captureKey: parameters => privateKey = parameters);
        using var completed = await client.PostAsJsonAsync("/api/registration/passkey", registration);
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var accountId = (await completed.Content.ReadFromJsonAsync<SelfRegistrationResponse>())!.AccountId;

        using var optionsResponse = await client.PostAsync("/api/auth/sign-in/options", null);
        Assert.Equal(HttpStatusCode.OK, optionsResponse.StatusCode);
        var options = JsonNode.Parse(await optionsResponse.Content.ReadAsStringAsync())!;
        using var key = ECDsa.Create(privateKey);
        object Assertion(Guid userAccountId, byte[] assertionCredentialId, ECDsa signingKey)
        {
            var clientData = JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = "webauthn.get",
                challenge = options["options"]!["challenge"]!.ToString(),
                origin = "http://localhost:5173",
                crossOrigin = false
            });
            var authData = new List<byte>(SHA256.HashData(Encoding.UTF8.GetBytes("localhost")))
                { 0x05, 0, 0, 0, 1 };
            var signed = authData.Concat(SHA256.HashData(clientData)).ToArray();
            var signature = signingKey.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return new
            {
                challengeId = options["challengeId"]!.ToString(),
                credential = new
                {
                    id = Base64Url(assertionCredentialId),
                    rawId = Base64Url(assertionCredentialId),
                    type = "public-key",
                    response = new
                    {
                        authenticatorData = Base64Url(authData.ToArray()),
                        clientDataJSON = Base64Url(clientData),
                        signature = Base64Url(signature),
                        userHandle = Base64Url(Encoding.UTF8.GetBytes(userAccountId.ToString("N")))
                    },
                    clientExtensionResults = new { }
                }
            };
        }

        using var noGrant = await client.PostAsJsonAsync("/api/auth/sign-in", Assertion(accountId, credentialId, key));
        Assert.Equal(HttpStatusCode.Forbidden, noGrant.StatusCode);
        Assert.False(noGrant.Headers.Contains("Set-Cookie"));

        await using (var scope = createScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
            var service = new AuthorAccountService(db, TimeProvider.System);
            Assert.True(await service.SetGrantAsync(
                accountId, AuthorRole.DraftEditor, true, "test-operator", CancellationToken.None));
            Assert.True(await db.AuthorAccountAudits.AnyAsync(audit =>
                audit.AccountId == accountId && audit.Action == AuthorAccountAction.Granted
                && audit.Role == AuthorRole.DraftEditor && audit.Actor == "test-operator"));
        }

        using var wrongAccount = await client.PostAsJsonAsync("/api/auth/sign-in", Assertion(Guid.NewGuid(), credentialId, key));
        Assert.Equal(HttpStatusCode.Unauthorized, wrongAccount.StatusCode);
        Assert.False(wrongAccount.Headers.Contains("Set-Cookie"));
        using var signedIn = await client.PostAsJsonAsync("/api/auth/sign-in", Assertion(accountId, credentialId, key));
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        var session = (await signedIn.Content.ReadFromJsonAsync<AuthorSessionResponse>())!;
        Assert.Equal(accountId, session.AccountId);
        Assert.Contains("DraftEditor", session.Roles);
        Assert.True(signedIn.Headers.Contains("Set-Cookie"));
        using var currentSession = await client.GetAsync("/api/auth/session");
        Assert.Equal(HttpStatusCode.OK, currentSession.StatusCode);
        var refreshedSession = (await currentSession.Content.ReadFromJsonAsync<AuthorSessionResponse>())!;
        Assert.Equal(accountId, refreshedSession.AccountId);

        using var additionalOptions = new HttpRequestMessage(HttpMethod.Post, "/api/auth/passkeys/registration-options");
        additionalOptions.Headers.Add("X-CSRF-Token", refreshedSession.CsrfToken);
        using var allowedOptions = await client.SendAsync(additionalOptions);
        Assert.Equal(HttpStatusCode.OK, allowedOptions.StatusCode);

        var originalPasskeys = await client.GetFromJsonAsync<List<AuthorPasskeyResponse>>("/api/auth/passkeys");
        var originalPasskey = Assert.Single(originalPasskeys!);
        using var removeLast = new HttpRequestMessage(HttpMethod.Delete, $"/api/auth/passkeys/{originalPasskey.Id}");
        removeLast.Headers.Add("X-CSRF-Token", refreshedSession.CsrfToken);
        using var lastRemoval = await client.SendAsync(removeLast);
        Assert.Equal(HttpStatusCode.Conflict, lastRemoval.StatusCode);

        var additionalPending = JsonNode.Parse(await allowedOptions.Content.ReadAsStringAsync())!;
        var additionalCredentialId = RandomNumberGenerator.GetBytes(32);
        ECParameters additionalPrivateKey = default;
        var additionalRequest = JsonSerializer.SerializeToNode(CreateRegistrationRequest(
            additionalPending, continuation: "unused", credentialId: additionalCredentialId,
            captureKey: parameters => additionalPrivateKey = parameters))!;
        additionalRequest.AsObject().Remove("continuation");
        additionalRequest["name"] = "Additional test passkey";
        using var addPasskey = new HttpRequestMessage(HttpMethod.Post, "/api/auth/passkeys")
        {
            Content = JsonContent.Create(additionalRequest)
        };
        addPasskey.Headers.Add("X-CSRF-Token", refreshedSession.CsrfToken);
        using var addedPasskey = await client.SendAsync(addPasskey);
        Assert.Equal(HttpStatusCode.NoContent, addedPasskey.StatusCode);

        var passkeys = await client.GetFromJsonAsync<List<AuthorPasskeyResponse>>("/api/auth/passkeys");
        Assert.Equal(2, passkeys!.Count);
        var additionalPasskey = Assert.Single(passkeys, passkey => passkey.Name == "Additional test passkey");
        Assert.NotEqual(originalPasskey.Id, additionalPasskey.Id);
        using var removeOriginal = new HttpRequestMessage(HttpMethod.Delete, $"/api/auth/passkeys/{originalPasskey.Id}");
        removeOriginal.Headers.Add("X-CSRF-Token", refreshedSession.CsrfToken);
        using var removedOriginal = await client.SendAsync(removeOriginal);
        Assert.Equal(HttpStatusCode.NoContent, removedOriginal.StatusCode);
        using var removedCredentialSession = await client.GetAsync("/api/auth/session");
        Assert.Equal(HttpStatusCode.Unauthorized, removedCredentialSession.StatusCode);

        using var newOptionsResponse = await client.PostAsync("/api/auth/sign-in/options", null);
        Assert.Equal(HttpStatusCode.OK, newOptionsResponse.StatusCode);
        options = JsonNode.Parse(await newOptionsResponse.Content.ReadAsStringAsync())!;
        using var rejectedOriginal = await client.PostAsJsonAsync(
            "/api/auth/sign-in", Assertion(accountId, credentialId, key));
        Assert.Equal(HttpStatusCode.Unauthorized, rejectedOriginal.StatusCode);
        using var additionalKey = ECDsa.Create(additionalPrivateKey);
        using var signedInWithAdditional = await client.PostAsJsonAsync(
            "/api/auth/sign-in", Assertion(accountId, additionalCredentialId, additionalKey));
        Assert.Equal(HttpStatusCode.OK, signedInWithAdditional.StatusCode);
        refreshedSession = (await signedInWithAdditional.Content.ReadFromJsonAsync<AuthorSessionResponse>())!;
        Assert.Equal(accountId, refreshedSession.AccountId);
        Assert.Contains("DraftEditor", refreshedSession.Roles);
        var remainingPasskeys = await client.GetFromJsonAsync<List<AuthorPasskeyResponse>>("/api/auth/passkeys");
        Assert.Equal(additionalPasskey.Id, Assert.Single(remainingPasskeys!).Id);

        using var publish = new HttpRequestMessage(HttpMethod.Post, $"/api/content/pages/{Guid.NewGuid()}/publish?locale=en");
        publish.Headers.Add("X-CSRF-Token", refreshedSession.CsrfToken);
        using var forbiddenPublish = await client.SendAsync(publish);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenPublish.StatusCode);

        await using (var scope = createScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
            var service = new AuthorAccountService(db, TimeProvider.System);
            Assert.True(await service.SetGrantAsync(
                accountId, AuthorRole.DraftEditor, false, "test-operator", CancellationToken.None));
            Assert.True(await db.AuthorAccountAudits.AnyAsync(audit =>
                audit.AccountId == accountId && audit.Action == AuthorAccountAction.Revoked
                && audit.Role == AuthorRole.DraftEditor && audit.Actor == "test-operator"));
        }
        using var revokedSession = await client.GetAsync("/api/auth/session");
        Assert.Equal(HttpStatusCode.Unauthorized, revokedSession.StatusCode);
    }

    private static async Task<JsonNode> StartRegistration(
        HttpClient client, bool confirm, DuplicateRegistrationCheckRequest? details = null)
    {
        details ??= Details;
        using var response = await client.PostAsJsonAsync("/api/registration/passkey/options",
            new StartSelfRegistrationRequest(details.Name, details.Email, details.Mobile, confirm));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var result = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal("localhost", result["options"]!["rp"]!["id"]!.ToString());
        Assert.Equal("required", result["options"]!["authenticatorSelection"]!["residentKey"]!.ToString());
        Assert.Equal("required", result["options"]!["authenticatorSelection"]!["userVerification"]!.ToString());
        return result;
    }

    private static Task<HttpResponseMessage> CompleteRegistration(
        HttpClient client, JsonNode pending, string? continuation = null, string origin = "http://localhost:5173",
        bool alterChallenge = false, bool userVerified = true, byte[]? credentialId = null) =>
        client.PostAsJsonAsync("/api/registration/passkey",
            CreateRegistrationRequest(pending, continuation, origin, alterChallenge, userVerified, credentialId));

    private static object CreateRegistrationRequest(
        JsonNode pending, string? continuation = null, string origin = "http://localhost:5173",
        bool alterChallenge = false, bool userVerified = true, byte[]? credentialId = null,
        Action<byte[]>? capturePublicKey = null, Action<ECParameters>? captureKey = null)
    {
        credentialId ??= RandomNumberGenerator.GetBytes(32);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        captureKey?.Invoke(key.ExportParameters(true));
        var publicKey = key.ExportParameters(false);
        var cose = new CborWriter();
        cose.WriteStartMap(5);
        cose.WriteInt32(1); cose.WriteInt32(2);
        cose.WriteInt32(3); cose.WriteInt32(-7);
        cose.WriteInt32(-1); cose.WriteInt32(1);
        cose.WriteInt32(-2); cose.WriteByteString(publicKey.Q.X!);
        cose.WriteInt32(-3); cose.WriteByteString(publicKey.Q.Y!);
        cose.WriteEndMap();
        var authData = new List<byte>(SHA256.HashData(Encoding.UTF8.GetBytes("localhost")))
            { userVerified ? (byte)0x45 : (byte)0x41, 0, 0, 0, 0 };
        authData.AddRange(new byte[16]);
        authData.Add((byte)(credentialId.Length >> 8));
        authData.Add((byte)credentialId.Length);
        authData.AddRange(credentialId);
        var encodedPublicKey = cose.Encode();
        capturePublicKey?.Invoke(encodedPublicKey);
        authData.AddRange(encodedPublicKey);
        var attestation = new CborWriter();
        attestation.WriteStartMap(3);
        attestation.WriteTextString("fmt"); attestation.WriteTextString("none");
        attestation.WriteTextString("attStmt"); attestation.WriteStartMap(0); attestation.WriteEndMap();
        attestation.WriteTextString("authData"); attestation.WriteByteString(authData.ToArray());
        attestation.WriteEndMap();
        var clientData = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "webauthn.create",
            challenge = alterChallenge ? Base64Url(RandomNumberGenerator.GetBytes(32)) : pending["options"]!["challenge"]!.ToString(),
            origin,
            crossOrigin = false
        });
        var id = Base64Url(credentialId);
        return new
        {
            challengeId = pending["challengeId"]!.ToString(),
            continuation = continuation ?? pending["continuation"]!.ToString(),
            credential = new
            {
                id,
                rawId = id,
                type = "public-key",
                response = new
                {
                    attestationObject = Base64Url(attestation.Encode()),
                    clientDataJSON = Base64Url(clientData),
                    transports = Array.Empty<string>()
                },
                clientExtensionResults = new { }
            }
        };
    }

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class RegistrationSaveBarrier : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource firstArrival = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrivals;
        public bool Enabled { get; set; }
        public int Arrivals => Volatile.Read(ref arrivals);
        public Task FirstArrival => firstArrival.Task;
        public void Release() => release.TrySetResult();

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Enabled && eventData.Context!.ChangeTracker.Entries<RegisteredAccountProfile>()
                .Any(entry => entry.State == EntityState.Added))
            {
                Interlocked.Increment(ref arrivals);
                firstArrival.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            return result;
        }
    }

    private sealed class RegistrationSaveFailure : DbCommandInterceptor
    {
        public bool Enabled { get; set; }
        public bool Injected { get; private set; }
        public bool HadTransaction { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Enabled && command.CommandText.Contains("INSERT INTO [AuthorAccountAudits]", StringComparison.Ordinal))
            {
                Injected = true;
                HadTransaction = command.Transaction is not null;
                command.CommandText += "\n;THROW 51090, 'Injected registration save failure.', 1;";
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class RegistrationLockProbe : DbCommandInterceptor
    {
        private readonly TaskCompletionSource secondQuery = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int queries;
        public Task SecondQuery => secondQuery.Task;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDLOCK, HOLDLOCK", StringComparison.Ordinal)
                && Interlocked.Increment(ref queries) == 2)
            {
                secondQuery.TrySetResult();
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class AdjustableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RegistrationTestApplication(
        bool? enabled, bool? selfRegistrationEnabled = null, TimeProvider? clock = null,
        string? additionalWebAuthnOrigin = null) : WebApplicationFactory<Program>
    {
        private readonly string databaseName = Guid.NewGuid().ToString();

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(configuration =>
            {
                var values = new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] =
                        "Server=localhost;Database=RegistrationTests;Integrated Security=True;TrustServerCertificate=True",
                    ["WebAuthn:RPID"] = "localhost",
                    ["WebAuthn:Origins:0"] = "http://localhost:5173"
                };
                if (enabled is not null)
                {
                    values["Registration:EnableDuplicateCheck"] = enabled.ToString();
                }
                if (selfRegistrationEnabled is not null)
                {
                    values["Registration:EnableSelfRegistration"] = selfRegistrationEnabled.ToString();
                }
                if (additionalWebAuthnOrigin is not null)
                {
                    values["WebAuthn:Origins:1"] = additionalWebAuthnOrigin;
                }
                configuration.AddInMemoryCollection(values);
            });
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
                services.RemoveAll<IDataProtectionProvider>();
                services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
                if (clock is not null)
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton(clock);
                }
            });
        }
    }
}
