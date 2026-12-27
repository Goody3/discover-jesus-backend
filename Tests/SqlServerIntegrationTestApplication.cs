using DiscoverJesus.Api.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using DiscoverJesus.Api.Models;

namespace DiscoverJesus.Api.Tests;

internal sealed class SqlServerIntegrationTestApplication : IAsyncDisposable
{
    private const string BaseDatabaseName = "DiscoverJesusCi";
    private const string TestDatabasePrefix = "DiscoverJesusTest_";
    private const string EmptyCatalogMode = "empty-catalog";
    private const string CatalogLock = "DiscoverJesus.EmptyCatalogIntegrationTest";
    private readonly WebApplicationFactory<Program> factory;
    private bool databaseCreated;
    private SqlConnection? catalogLockConnection;
    private bool catalogLockAcquired;

    private SqlServerIntegrationTestApplication(
        WebApplicationFactory<Program> factory,
        HttpClient client)
    {
        this.factory = factory;
        Client = client;
    }

    public HttpClient Client { get; }

    public AsyncServiceScope CreateScope() => factory.Services.CreateAsyncScope();

    public static async Task<SqlServerIntegrationTestApplication> StartAsync(
        bool allowEmptyCatalog = false, bool enableSelfRegistration = false,
        bool useRealAuthentication = false, string? additionalWebAuthnOrigin = null,
        params IInterceptor[] interceptors)
    {
        var configuredConnectionString =
            Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection");
        var plan = CreatePlan(
            configuredConnectionString,
            Environment.GetEnvironmentVariable("DISCOVERJESUS_TEST_SQLSERVER_BASE_DATABASE"),
            Environment.GetEnvironmentVariable("DISCOVERJESUS_TEST_SQLSERVER_MODE"),
            allowEmptyCatalog);
        var applicationFactory = new SqlServerTestWebApplicationFactory(
            plan.ConnectionString, enableSelfRegistration, useRealAuthentication,
            additionalWebAuthnOrigin, interceptors);

        var client = useRealAuthentication
            ? applicationFactory.CreateClient(new WebApplicationFactoryClientOptions
                { BaseAddress = new Uri("https://localhost") })
            : applicationFactory.CreateClient();
        if (!useRealAuthentication)
        {
            ConfigureTestClient(client);
        }
        var application = new SqlServerIntegrationTestApplication(applicationFactory, client);

        try
        {
            await using var scope = applicationFactory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
            var expectedTarget = new SqlConnectionStringBuilder(plan.ConnectionString);
            var actualTarget = new SqlConnectionStringBuilder(db.Database.GetConnectionString());
            if (!string.Equals(actualTarget.DataSource, expectedTarget.DataSource, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(actualTarget.InitialCatalog, expectedTarget.InitialCatalog, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The test host database does not match the selected test catalog.");
            }

            if (plan.UseEmptyCatalog)
            {
                await application.LockAndCheckEmptyCatalogAsync(plan.ConnectionString);
            }
            else
            {
                var adminConnectionString = new SqlConnectionStringBuilder(configuredConnectionString)
                {
                    InitialCatalog = "master"
                };
                var databaseName = new SqlConnectionStringBuilder(plan.ConnectionString).InitialCatalog;
                await using (var connection = new SqlConnection(adminConnectionString.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var command = connection.CreateCommand();
                    command.CommandText = $"CREATE DATABASE [{databaseName}]";
                    await command.ExecuteNonQueryAsync();
                }

                application.databaseCreated = true;
            }

            await db.Database.MigrateAsync();
            db.AuthorAccounts.Add(new AuthorAccount
            {
                Id = TestAuthenticationHandler.AccountId,
                CreatedAt = DateTimeOffset.UtcNow,
                Version = Guid.NewGuid()
            });
            db.AuthorGrants.Add(new AuthorGrant
            {
                AccountId = TestAuthenticationHandler.AccountId,
                Role = AuthorRole.Publisher
            });
            await db.SaveChangesAsync();
            return application;
        }
        catch
        {
            await application.DisposeAsync();
            throw;
        }
    }

    internal static (string ConnectionString, bool UseEmptyCatalog) CreatePlan(
        string? configuredConnectionString,
        string? expectedBaseDatabaseName,
        string? mode,
        bool allowEmptyCatalog)
    {
        if (string.IsNullOrWhiteSpace(configuredConnectionString))
        {
            throw new InvalidOperationException(
                "Set ConnectionStrings__DefaultConnection to the disposable SQL Server database described in README.md.");
        }

        if (mode is not null && mode != EmptyCatalogMode)
        {
            throw new InvalidOperationException("Unrecognized DISCOVERJESUS_TEST_SQLSERVER_MODE.");
        }

        var useEmptyCatalog = mode == EmptyCatalogMode;
        if (useEmptyCatalog && !allowEmptyCatalog)
        {
            throw new InvalidOperationException("Empty-catalog mode is permitted only for the documented targeted tests.");
        }

        if (!useEmptyCatalog)
        {
            expectedBaseDatabaseName ??= BaseDatabaseName;
        }

        var sqlConnectionString = new SqlConnectionStringBuilder(configuredConnectionString);
        if (string.IsNullOrWhiteSpace(expectedBaseDatabaseName))
        {
            throw new InvalidOperationException(
                "Set DISCOVERJESUS_TEST_SQLSERVER_BASE_DATABASE to the approved disposable catalog name.");
        }

        if (string.Equals(expectedBaseDatabaseName, "master", StringComparison.OrdinalIgnoreCase)
            || string.Equals(expectedBaseDatabaseName, "model", StringComparison.OrdinalIgnoreCase)
            || string.Equals(expectedBaseDatabaseName, "msdb", StringComparison.OrdinalIgnoreCase)
            || string.Equals(expectedBaseDatabaseName, "tempdb", StringComparison.OrdinalIgnoreCase)
            || expectedBaseDatabaseName.StartsWith(TestDatabasePrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The disposable catalog marker names a reserved database.");
        }

        if (!string.IsNullOrEmpty(sqlConnectionString.AttachDBFilename) || sqlConnectionString.UserInstance)
        {
            throw new InvalidOperationException("Integration tests do not support attached database files or user instances.");
        }

        if (string.IsNullOrWhiteSpace(sqlConnectionString.InitialCatalog))
        {
            throw new InvalidOperationException(
                "The connection string must specify the approved disposable catalog with Database or Initial Catalog.");
        }

        if (!string.Equals(sqlConnectionString.InitialCatalog, expectedBaseDatabaseName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The connection string catalog does not match DISCOVERJESUS_TEST_SQLSERVER_BASE_DATABASE.");
        }

        if (!useEmptyCatalog)
        {
            sqlConnectionString.InitialCatalog = $"{TestDatabasePrefix}{Guid.NewGuid():N}";
        }

        return (sqlConnectionString.ConnectionString, useEmptyCatalog);
    }

    private async Task LockAndCheckEmptyCatalogAsync(string connectionString)
    {
        catalogLockConnection = new SqlConnection(connectionString);
        await catalogLockConnection.OpenAsync();
        await using var lockCommand = catalogLockConnection.CreateCommand();
        lockCommand.CommandText = """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock
                @Resource = 'DiscoverJesus.EmptyCatalogIntegrationTest',
                @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;
            SELECT @result;
            """;
        if (await lockCommand.ExecuteScalarAsync() is not int lockResult || lockResult < 0)
        {
            throw new InvalidOperationException("The disposable catalog is already in use by another test.");
        }
        catalogLockAcquired = true;

        await using var check = catalogLockConnection.CreateCommand();
        check.CommandText = """
            SELECT DB_NAME(),
                HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DEFINITION'),
                CASE WHEN EXISTS (SELECT 1 FROM sys.objects WHERE is_ms_shipped = 0)
                    OR EXISTS (SELECT 1 FROM sys.types WHERE is_user_defined = 1)
                    OR EXISTS (SELECT 1 FROM sys.triggers WHERE parent_class = 0 AND is_ms_shipped = 0)
                THEN 1 ELSE 0 END;
            """;
        await using var reader = await check.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException("Could not verify the disposable catalog.");
        }
        var expectedCatalog = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
        if (!string.Equals(reader.GetString(0), expectedCatalog, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Connected catalog does not match the disposable catalog marker.");
        }
        if (reader.IsDBNull(1) || reader.GetInt32(1) != 1)
        {
            throw new InvalidOperationException("Empty-catalog tests require database-level VIEW DEFINITION permission.");
        }
        if (reader.GetInt32(2) != 0)
        {
            throw new InvalidOperationException("The disposable catalog is not empty; no migrations were applied.");
        }
    }

    private static void ConfigureTestClient(HttpClient client)
    {
        client.DefaultRequestHeaders.Add("X-Test-Auth", "enabled");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", TestAuthenticationHandler.CsrfToken);
    }

    internal sealed class SqlServerTestWebApplicationFactory(
        string connectionString, bool enableSelfRegistration = false, bool useRealAuthentication = false,
        string? additionalWebAuthnOrigin = null, params IInterceptor[] interceptors)
        : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureHostConfiguration(configuration =>
            {
                var values = new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = connectionString,
                    ["WebAuthn:RPID"] = "localhost",
                    ["WebAuthn:Origins:0"] = "http://localhost:5173",
                    ["Cors:AllowedOrigins:0"] = "http://localhost:5173",
                    ["Registration:EnableSelfRegistration"] = enableSelfRegistration.ToString()
                };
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
            builder.ConfigureTestServices(services =>
            {
                if (interceptors.Length > 0)
                {
                    services.RemoveAll<DbContextOptions<DiscoverJesusDbContext>>();
                    services.RemoveAll<IDbContextOptionsConfiguration<DiscoverJesusDbContext>>();
                    services.RemoveAll<DiscoverJesusDbContext>();
                    services.AddDbContext<DiscoverJesusDbContext>(
                        options => options.UseSqlServer(connectionString).AddInterceptors(interceptors));
                }

                if (!useRealAuthentication)
                {
                    services.AddAuthentication(options =>
                    {
                        options.DefaultAuthenticateScheme = TestAuthenticationHandler.SchemeName;
                        options.DefaultChallengeScheme = TestAuthenticationHandler.SchemeName;
                        options.DefaultForbidScheme = TestAuthenticationHandler.SchemeName;
                    }).AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(
                        TestAuthenticationHandler.SchemeName,
                        _ => { });
                }
            });
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (databaseCreated)
            {
                await using var scope = factory.Services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
                await db.Database.EnsureDeletedAsync();
            }

        }
        finally
        {
            try
            {
                if (catalogLockConnection is not null)
                {
                    try
                    {
                        if (catalogLockAcquired && catalogLockConnection.State == System.Data.ConnectionState.Open)
                        {
                            await using var command = catalogLockConnection.CreateCommand();
                            command.CommandText = """
                                DECLARE @result int;
                                EXEC @result = sys.sp_releaseapplock @Resource = @resource, @LockOwner = 'Session';
                                SELECT @result;
                                """;
                            command.Parameters.AddWithValue("@resource", CatalogLock);
                            if (await command.ExecuteScalarAsync() is not int releaseResult || releaseResult < 0)
                            {
                                throw new InvalidOperationException("Could not release the disposable catalog test lock.");
                            }
                        }
                    }
                    finally
                    {
                        await catalogLockConnection.DisposeAsync();
                    }
                }
            }
            finally
            {
                Client.Dispose();
                await factory.DisposeAsync();
            }
        }
    }
}
