using System.Data;
using DiscoverJesus.Api.Data;
using DiscoverJesus.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace DiscoverJesus.Api.Services;

public sealed class SiteAdministratorBootstrapService(DiscoverJesusDbContext db, TimeProvider clock)
{
    public async Task BootstrapAsync(Guid accountId, string actor, CancellationToken cancellationToken)
    {
        if (accountId == Guid.Empty || string.IsNullOrWhiteSpace(actor) || actor.Length > 256)
        {
            throw new ArgumentException("A valid account and database actor are required.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);
        if (await db.SiteAdministrators.AnyAsync(cancellationToken)
            || await db.AuthorAccountAudits.AnyAsync(
                audit => audit.Action == AuthorAccountAction.SiteAdministratorBootstrapped, cancellationToken))
        {
            throw new InvalidOperationException("The initial Site Admin has already been established.");
        }

        var account = await db.AuthorAccounts.SingleOrDefaultAsync(
            item => item.Id == accountId, cancellationToken)
            ?? throw new KeyNotFoundException("Author account not found.");
        if (account.DisabledAt is not null || !await db.AuthorPasskeys.AnyAsync(
                item => item.AccountId == accountId && item.RevokedAt == null, cancellationToken))
        {
            throw new InvalidOperationException("The account must be enabled and have an active passkey.");
        }

        var now = clock.GetUtcNow();
        account.Version = Guid.NewGuid();
        db.SiteAdministrators.Add(new SiteAdministrator { AccountId = accountId, CreatedAt = now });
        db.AuthorAccountAudits.Add(new AuthorAccountAudit
        {
            AccountId = accountId,
            Actor = actor,
            Action = AuthorAccountAction.SiteAdministratorBootstrapped,
            OccurredAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
