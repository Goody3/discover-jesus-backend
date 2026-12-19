using DiscoverJesus.Api.Data;
using DiscoverJesus.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace DiscoverJesus.Api.Services;

public interface IRegistrationDuplicateService
{
    Task<bool> HasDuplicateAsync(RegistrationDetails details, CancellationToken cancellationToken);
}

public sealed class RegistrationDuplicateService(DiscoverJesusDbContext db) : IRegistrationDuplicateService
{
    public async Task<bool> HasDuplicateAsync(RegistrationDetails details, CancellationToken cancellationToken)
    {
        RegistrationDuplicateMatcher.Validate(details);
        var mobile = RegistrationMobile.LookupKey(details.Mobile);
        var candidates = db.RegisteredAccountProfiles.AsNoTracking()
            .Where(profile => profile.NormalizedMobile.SequenceEqual(mobile))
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
