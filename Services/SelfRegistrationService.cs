using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DiscoverJesus.Api.Contracts;
using DiscoverJesus.Api.Data;
using DiscoverJesus.Api.Models;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DiscoverJesus.Api.Services;

public interface ISelfRegistrationService
{
    Task<SelfRegistrationOptionsResponse> StartAsync(
        RegistrationDetails details, CancellationToken cancellationToken);
    Task<SelfRegistrationResponse> CompleteAsync(
        Guid challengeId, string continuation, AuthenticatorAttestationRawResponse credential,
        CancellationToken cancellationToken);
}

public sealed class SelfRegistrationService(
    DiscoverJesusDbContext db,
    IFido2 fido2,
    IRegistrationDuplicateService duplicates,
    IDataProtectionProvider protectionProvider,
    TimeProvider clock) : ISelfRegistrationService
{
    private readonly IDataProtector protector = protectionProvider.CreateProtector("DiscoverJesus.SelfRegistration.v1");
    private static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(5);

    public async Task<SelfRegistrationOptionsResponse> StartAsync(
        RegistrationDetails details, CancellationToken cancellationToken)
    {
        try
        {
            RegistrationDuplicateMatcher.Validate(details);
        }
        catch (ArgumentException)
        {
            throw new PasskeyRequestException(StatusCodes.Status400BadRequest, "Registration details are invalid.");
        }

        if (await duplicates.HasDuplicateAsync(details, cancellationToken))
        {
            throw DuplicateRegistration();
        }

        var accountId = Guid.NewGuid();
        var challengeId = Guid.NewGuid();
        var options = fido2.RequestNewCredential(new RequestNewCredentialParams
        {
            User = new Fido2User
            {
                Id = Encoding.UTF8.GetBytes(accountId.ToString("N")),
                Name = details.Name.Trim(),
                DisplayName = details.Name.Trim()
            },
            AuthenticatorSelection = new AuthenticatorSelection
            {
                ResidentKey = ResidentKeyRequirement.Required,
                UserVerification = UserVerificationRequirement.Required
            },
            AttestationPreference = AttestationConveyancePreference.None
        });
        var pending = new PendingRegistration(challengeId, accountId, details, options.ToJson());
        var continuation = protector.Protect(JsonSerializer.Serialize(pending));
        var now = clock.GetUtcNow();
        db.AuthorWebAuthnChallenges.Add(new AuthorWebAuthnChallenge
        {
            Id = challengeId,
            Purpose = AuthorWebAuthnChallengePurpose.SelfRegistration,
            OptionsJson = AuthorAuthenticationPrimitives.HashToken(continuation),
            CreatedAt = now,
            ExpiresAt = now.Add(ChallengeLifetime),
            Version = Guid.NewGuid()
        });
        await db.SaveChangesAsync(cancellationToken);
        return new SelfRegistrationOptionsResponse(challengeId, continuation, options);
    }

    public async Task<SelfRegistrationResponse> CompleteAsync(
        Guid challengeId, string continuation, AuthenticatorAttestationRawResponse credential,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var challenge = await db.AuthorWebAuthnChallenges.SingleOrDefaultAsync(
            item => item.Id == challengeId
                && item.Purpose == AuthorWebAuthnChallengePurpose.SelfRegistration
                && item.ExpiresAt > now,
            cancellationToken);
        if (challenge is null || string.IsNullOrEmpty(continuation) || continuation.Length > 16384)
        {
            throw InvalidChallenge();
        }
        var storedHashes = challenge.OptionsJson.Split(':');
        if (storedHashes.Length != (challenge.ConsumedAt is null ? 1 : 2)
            || !CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(storedHashes[0]),
                Encoding.ASCII.GetBytes(AuthorAuthenticationPrimitives.HashToken(continuation))))
        {
            throw InvalidChallenge();
        }

        PendingRegistration pending;
        try
        {
            pending = JsonSerializer.Deserialize<PendingRegistration>(protector.Unprotect(continuation))
                ?? throw InvalidChallenge();
        }
        catch (CryptographicException)
        {
            throw InvalidChallenge();
        }
        catch (JsonException)
        {
            throw InvalidChallenge();
        }
        if (pending.ChallengeId != challenge.Id)
        {
            throw InvalidChallenge();
        }

        AuthorPasskey? completedPasskey = null;
        if (challenge.ConsumedAt is not null)
        {
            if (challenge.AccountId != pending.AccountId || credential.RawId is null || credential.RawId.Length == 0)
            {
                throw InvalidChallenge();
            }
            var credentialHash = AuthorAuthenticationPrimitives.HashCredentialId(credential.RawId);
            if (!string.Equals(storedHashes[1], credentialHash, StringComparison.Ordinal))
            {
                throw InvalidChallenge();
            }
            completedPasskey = await db.AuthorPasskeys.AsNoTracking().SingleOrDefaultAsync(
                passkey => passkey.AccountId == pending.AccountId
                    && passkey.CredentialIdHash == credentialHash
                    && passkey.RevokedAt == null,
                cancellationToken);
            if (completedPasskey is null || !completedPasskey.CredentialId.AsSpan().SequenceEqual(credential.RawId))
            {
                throw InvalidChallenge();
            }
        }

        IsCredentialIdUniqueToUserAsyncDelegate isUnique = async (args, token) =>
        {
            if (completedPasskey is not null)
            {
                return args.CredentialId.AsSpan().SequenceEqual(completedPasskey.CredentialId);
            }
            var hash = AuthorAuthenticationPrimitives.HashCredentialId(args.CredentialId);
            return !await db.AuthorPasskeys.AnyAsync(passkey => passkey.CredentialIdHash == hash, token);
        };
        (byte[] Id, byte[] PublicKey, uint SignCount) verified;
        try
        {
            var result = await fido2.MakeNewCredentialAsync(new MakeNewCredentialParams
            {
                AttestationResponse = credential,
                OriginalOptions = CredentialCreateOptions.FromJson(pending.OptionsJson),
                IsCredentialIdUniqueToUserCallback = isUnique
            }, cancellationToken);
            verified = (result.Id, result.PublicKey, result.SignCount);
        }
        catch (Fido2VerificationException)
        {
            throw new PasskeyRequestException(StatusCodes.Status401Unauthorized, "The passkey response could not be verified.");
        }
        catch (ArgumentException)
        {
            throw new PasskeyRequestException(StatusCodes.Status401Unauthorized, "The passkey response could not be verified.");
        }

        now = clock.GetUtcNow();
        if (challenge.ExpiresAt <= now)
        {
            throw InvalidChallenge();
        }

        if (completedPasskey is not null)
        {
            if (!verified.Id.AsSpan().SequenceEqual(completedPasskey.CredentialId)
                || !verified.PublicKey.AsSpan().SequenceEqual(completedPasskey.PublicKey))
            {
                throw InvalidChallenge();
            }
            return new SelfRegistrationResponse(pending.AccountId);
        }

        if (!db.Database.IsSqlServer()
            && db.Database.ProviderName != "Microsoft.EntityFrameworkCore.InMemory")
        {
            throw new InvalidOperationException("Self-registration requires SQL Server.");
        }
        await using var transaction = db.Database.IsSqlServer()
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        if (await duplicates.HasDuplicateForUpdateAsync(pending.Details, cancellationToken))
        {
            throw DuplicateRegistration();
        }
        now = clock.GetUtcNow();
        if (challenge.ExpiresAt <= now)
        {
            throw InvalidChallenge();
        }

        db.AuthorAccounts.Add(new AuthorAccount { Id = pending.AccountId, CreatedAt = now, Version = Guid.NewGuid() });
        db.RegisteredAccountProfiles.Add(new RegisteredAccountProfile
        {
            AccountId = pending.AccountId,
            Name = pending.Details.Name,
            Email = pending.Details.Email,
            Mobile = pending.Details.Mobile
        });
        db.AuthorPasskeys.Add(new AuthorPasskey
        {
            Id = Guid.NewGuid(),
            AccountId = pending.AccountId,
            CredentialIdHash = AuthorAuthenticationPrimitives.HashCredentialId(verified.Id),
            CredentialId = verified.Id,
            PublicKey = verified.PublicKey,
            SignatureCounter = verified.SignCount,
            Name = "Passkey",
            CreatedAt = now
        });
        db.AuthorAccountAudits.Add(new AuthorAccountAudit
        {
            AccountId = pending.AccountId,
            Actor = pending.AccountId.ToString("D"),
            Action = AuthorAccountAction.CredentialRegistered,
            OccurredAt = now
        });
        challenge.ConsumedAt = now;
        challenge.AccountId = pending.AccountId;
        challenge.OptionsJson = storedHashes[0] + ":" + AuthorAuthenticationPrimitives.HashCredentialId(verified.Id);
        challenge.Version = Guid.NewGuid();
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
        }
        catch (DbUpdateConcurrencyException)
        {
            throw InvalidChallenge();
        }
        catch (DbUpdateException error) when (error.InnerException is SqlException { Number: 2601 or 2627 })
        {
            throw new PasskeyRequestException(
                StatusCodes.Status409Conflict, "The registration could not be completed. Retry the same response or request help.");
        }
        return new SelfRegistrationResponse(pending.AccountId);
    }

    private static PasskeyRequestException InvalidChallenge() =>
        new(StatusCodes.Status401Unauthorized, "The registration challenge is invalid or expired.");

    private static PasskeyRequestException DuplicateRegistration() =>
        new(StatusCodes.Status409Conflict, "An account with these details already exists. Edit the details to continue.");

    private sealed record PendingRegistration(
        Guid ChallengeId, Guid AccountId, RegistrationDetails Details, string OptionsJson);
}
