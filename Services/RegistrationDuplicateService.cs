using DiscoverJesus.Api.Data;
using DiscoverJesus.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace DiscoverJesus.Api.Services;

public interface IRegistrationDuplicateService
{
    Task<bool> HasDuplicateAsync(RegistrationDetails details, CancellationToken cancellationToken);
    Task<bool> HasDuplicateForUpdateAsync(RegistrationDetails details, CancellationToken cancellationToken);
}

public sealed class RegistrationDuplicateService(DiscoverJesusDbContext db) : IRegistrationDuplicateService
{
    public async Task<bool> HasDuplicateAsync(RegistrationDetails details, CancellationToken cancellationToken)
        => await HasDuplicateAsync(details, forUpdate: false, cancellationToken);

    public async Task<bool> HasDuplicateForUpdateAsync(RegistrationDetails details, CancellationToken cancellationToken)
        => await HasDuplicateAsync(details, forUpdate: true, cancellationToken);

    private async Task<bool> HasDuplicateAsync(
        RegistrationDetails details, bool forUpdate, CancellationToken cancellationToken)
    {
        RegistrationDuplicateMatcher.Validate(details);
        var mobile = RegistrationMobile.LookupKey(details.Mobile);
        IQueryable<RegisteredAccountProfile> profiles;
        if (forUpdate && db.Database.IsSqlServer())
        {
            if (db.Database.CurrentTransaction is null)
            {
                throw new InvalidOperationException("The duplicate check requires a transaction.");
            }
            // Hold the mobile-key range until the profile insert commits; every profile writer must use this protocol.
            profiles = db.RegisteredAccountProfiles.FromSqlInterpolated(
                $"""
                SELECT * FROM [RegisteredAccountProfiles] WITH (UPDLOCK, HOLDLOCK, INDEX([IX_RegisteredAccountProfiles_NormalizedMobile]), FORCESEEK)
                WHERE [NormalizedMobile] = {mobile}
                """);
        }
        else
        {
            profiles = db.RegisteredAccountProfiles
                .Where(profile => profile.NormalizedMobile.SequenceEqual(mobile));
        }
        var candidates = profiles.AsNoTracking()
            .Select(profile => new RegistrationDetails(profile.Name, profile.Email, profile.Mobile))
            .AsAsyncEnumerable();

        await foreach (var candidate in candidates.WithCancellation(cancellationToken))
        {
            if (RegistrationDuplicateMatcher.Matches(details, candidate))
            {
                return true;
            }
        }

        return false;
    }
}
