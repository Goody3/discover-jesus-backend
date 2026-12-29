using System.Data;
using System.Data.Common;
using DiscoverJesus.Api.Contracts;
using DiscoverJesus.Api.Data;
using DiscoverJesus.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace DiscoverJesus.Api.Services;

public enum GrantChangeResult
{
    Changed = 0,
    Unchanged = 1,
    Forbidden = 2,
    AccountNotFound = 3,
    Invalid = 4,
    AccountDisabled = 5,
}

public interface ISiteAdministrationService
{
    Task<SiteAdminAccountsResponse> ListAccountsAsync(int offset, CancellationToken cancellationToken);
    Task<GrantChangeResult> SetGrantAsync(
        Guid actorId, Guid accountId, AuthorRole role, bool granted, CancellationToken cancellationToken);
}

public sealed class SiteAdministrationService(DiscoverJesusDbContext db) : ISiteAdministrationService
{
    private const int PageSize = 50;

    public async Task<SiteAdminAccountsResponse> ListAccountsAsync(int offset, CancellationToken cancellationToken)
    {
        var accounts = await (
            from account in db.AuthorAccounts.AsNoTracking()
            join profile in db.RegisteredAccountProfiles.AsNoTracking()
                on account.Id equals profile.AccountId into profiles
            from profile in profiles.DefaultIfEmpty()
            orderby account.Id
            select new
            {
                account.Id,
                account.DisabledAt,
                Name = profile == null ? null : profile.Name
            })
            .Skip(offset)
            .Take(PageSize + 1)
            .ToArrayAsync(cancellationToken);
        var selected = accounts.Take(PageSize).ToArray();
        var ids = selected.Select(account => account.Id).ToArray();
        var grants = await db.AuthorGrants.AsNoTracking()
            .Where(grant => ids.Contains(grant.AccountId))
            .ToArrayAsync(cancellationToken);
        return new SiteAdminAccountsResponse(
            selected.Select(account => new SiteAdminAccountResponse(
                account.Id,
                account.Name,
                account.DisabledAt is not null,
                grants.Where(grant => grant.AccountId == account.Id)
                    .OrderBy(grant => grant.Role)
                    .Select(grant => grant.Role.ToString())
                    .ToArray())).ToArray(),
            accounts.Length > PageSize);
    }

    public async Task<GrantChangeResult> SetGrantAsync(
        Guid actorId, Guid accountId, AuthorRole role, bool granted, CancellationToken cancellationToken)
    {
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "dbo.SetAuthoringGrant";
            command.CommandType = CommandType.StoredProcedure;
            AddParameter(command, "@ActorAccountId", DbType.Guid, actorId);
            AddParameter(command, "@TargetAccountId", DbType.Guid, accountId);
            AddParameter(command, "@Role", DbType.Int32, (int)role);
            AddParameter(command, "@Granted", DbType.Boolean, granted);
            var returnValue = command.CreateParameter();
            returnValue.ParameterName = "@ReturnValue";
            returnValue.DbType = DbType.Int32;
            returnValue.Direction = ParameterDirection.ReturnValue;
            command.Parameters.Add(returnValue);
            await command.ExecuteNonQueryAsync(cancellationToken);
            var value = returnValue.Value;
            if (value is not int result || !Enum.IsDefined(typeof(GrantChangeResult), result))
            {
                throw new InvalidOperationException("The grant procedure returned an unexpected result.");
            }
            return (GrantChangeResult)result;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static void AddParameter(DbCommand command, string name, DbType type, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
