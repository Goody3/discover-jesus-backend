using DiscoverJesus.Api.Data;
using DiscoverJesus.Api.Models;
using DiscoverJesus.Api.Services;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DiscoverJesus.Api.Tests;

public sealed class RegisteredAccountProfileTests
{
    [Fact]
    public void EmptyCatalogModeKeepsOnlyTheExplicitlyMarkedCatalog()
    {
        const string connection = "Server=localhost;Database=DisposableCatalog;Integrated Security=True";
        var plan = SqlServerIntegrationTestApplication.CreatePlan(
            connection, "DisposableCatalog", "empty-catalog", allowEmptyCatalog: true);

        Assert.True(plan.UseEmptyCatalog);
        Assert.Equal("DisposableCatalog", new SqlConnectionStringBuilder(plan.ConnectionString).InitialCatalog);
    }

    [Theory]
    [InlineData(null, "empty-catalog", true)]
    [InlineData("", "empty-catalog", true)]
    [InlineData("OtherCatalog", "empty-catalog", true)]
    [InlineData("DisposableCatalog", "empty-catalog", false)]
    [InlineData("DisposableCatalog", "unexpected", true)]
    public void EmptyCatalogModeRejectsMissingMismatchedOrUnapprovedConfiguration(
        string? marker, string mode, bool allowEmptyCatalog)
    {
        Assert.Throws<InvalidOperationException>(() => SqlServerIntegrationTestApplication.CreatePlan(
            "Server=localhost;Database=DisposableCatalog;Integrated Security=True",
            marker, mode, allowEmptyCatalog));
    }

    [Theory]
    [InlineData("Server=localhost;Integrated Security=True", "DisposableCatalog", "must specify")]
    [InlineData("Server=localhost;Database=DisposableCatalog;Integrated Security=True", "", "Set DISCOVERJESUS")]
    [InlineData("Server=localhost;Database=DisposableCatalog;Integrated Security=True", "OtherCatalog", "does not match")]
    [InlineData("Server=localhost;Database=DisposableCatalog;Integrated Security=True;User Instance=True", "DisposableCatalog", "user instances")]
    public void EmptyCatalogConfigurationErrorsIdentifyTheCauseWithoutPrintingTheConnectionString(
        string connection, string marker, string expectedMessage)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => SqlServerIntegrationTestApplication.CreatePlan(
            connection, marker, "empty-catalog", allowEmptyCatalog: true));

        Assert.Contains(expectedMessage, exception.Message);
        Assert.DoesNotContain(connection, exception.Message);
    }

    [Theory]
    [InlineData("master")]
    [InlineData("model")]
    [InlineData("msdb")]
    [InlineData("tempdb")]
    [InlineData("DiscoverJesusTest_Example")]
    public void EmptyCatalogModeRejectsReservedDatabases(string catalog)
    {
        Assert.Throws<InvalidOperationException>(() => SqlServerIntegrationTestApplication.CreatePlan(
            $"Server=localhost;Database={catalog};Integrated Security=True",
            catalog, "empty-catalog", allowEmptyCatalog: true));
    }

    [Fact]
    public void DefaultModeStillUsesANewTemporaryDatabase()
    {
        var plan = SqlServerIntegrationTestApplication.CreatePlan(
            "Server=localhost;Database=DiscoverJesusCi;Integrated Security=True",
            null, null, allowEmptyCatalog: false);

        Assert.False(plan.UseEmptyCatalog);
        Assert.StartsWith("DiscoverJesusTest_", new SqlConnectionStringBuilder(plan.ConnectionString).InitialCatalog);
    }

    [Fact]
    public async Task SqlServerTestHostUsesItsTemporaryDatabaseAndWebAuthnConfiguration()
    {
        const string connectionString =
            "Server=localhost;Database=DiscoverJesusTest_Example;Integrated Security=True;TrustServerCertificate=True";
        await using var factory =
            new SqlServerIntegrationTestApplication.SqlServerTestWebApplicationFactory(connectionString);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/health");
        response.EnsureSuccessStatusCode();

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
        var expected = new SqlConnectionStringBuilder(connectionString);
        var actual = new SqlConnectionStringBuilder(db.Database.GetConnectionString());
        Assert.Equal(expected.DataSource, actual.DataSource);
        Assert.Equal(expected.InitialCatalog, actual.InitialCatalog);
        Assert.Equal(expected.IntegratedSecurity, actual.IntegratedSecurity);
    }

    [Fact]
    public async Task SeparateAccountsCanStoreIdenticalUnverifiedDetailsWithoutGrants()
    {
        var options = new DbContextOptionsBuilder<DiscoverJesusDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new DiscoverJesusDbContext(options);
        await StoreDuplicateProfilesAsync(db);
    }

    [Fact]
    public async Task SqlServerMigrationAllowsIdenticalUnverifiedProfiles()
    {
        await using var application = await SqlServerIntegrationTestApplication.StartAsync(allowEmptyCatalog: true);
        await using var scope = application.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DiscoverJesusDbContext>();
        await StoreDuplicateProfilesAsync(db);
    }

    [Fact]
    public void NormalizedMobileLookupTranslatesToSql()
    {
        var options = new DbContextOptionsBuilder<DiscoverJesusDbContext>()
            .UseSqlServer("Server=localhost;Database=placeholder;Integrated Security=true")
            .Options;
        using var db = new DiscoverJesusDbContext(options);
        byte[] mobile = [1, 2];

        var sql = db.RegisteredAccountProfiles
            .Where(profile => profile.NormalizedMobile.SequenceEqual(mobile))
            .ToQueryString();

        Assert.Contains("[NormalizedMobile] =", sql);
    }

    [Fact]
    public async Task DuplicateLookupRejectsIncompleteDetailsEvenWhenThereAreNoProfiles()
    {
        var options = new DbContextOptionsBuilder<DiscoverJesusDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new DiscoverJesusDbContext(options);
        var duplicates = new RegistrationDuplicateService(db);

        await Assert.ThrowsAsync<ArgumentException>(() => duplicates.HasDuplicateAsync(
            new RegistrationDetails(" ", "alex@example.com", "+1 555 0100"),
            CancellationToken.None));
    }

    private static async Task StoreDuplicateProfilesAsync(DiscoverJesusDbContext db)
    {
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        foreach (var id in new[] { firstId, secondId })
        {
            db.AuthorAccounts.Add(new AuthorAccount
            {
                Id = id,
                CreatedAt = DateTimeOffset.UtcNow,
                Version = Guid.NewGuid()
            });
            db.RegisteredAccountProfiles.Add(new RegisteredAccountProfile
            {
                AccountId = id,
                Name = "Alex Example",
                Email = "alex@example.com",
                Mobile = "+1 555 0100"
            });
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var profiles = await db.RegisteredAccountProfiles
            .Where(profile => profile.AccountId == firstId || profile.AccountId == secondId)
            .ToListAsync();
        Assert.Equal(2, profiles.Count);
        Assert.Contains(profiles, profile => profile.AccountId == firstId);
        Assert.Contains(profiles, profile => profile.AccountId == secondId);
        Assert.All(profiles, profile =>
        {
            Assert.Null(profile.EmailVerifiedAt);
            Assert.Null(profile.MobileVerifiedAt);
        });
        Assert.False(await db.AuthorGrants.AnyAsync(grant => grant.AccountId == firstId || grant.AccountId == secondId));

        var duplicates = new RegistrationDuplicateService(db);
        Assert.True(await duplicates.HasDuplicateAsync(
            new RegistrationDetails(" ALEX EXAMPLE ", "ALEX@example.com", "+1 (555) 01-00"),
            CancellationToken.None));
        Assert.False(await duplicates.HasDuplicateAsync(
            new RegistrationDetails("Other", "alex@example.com", "+1 555 0100"),
            CancellationToken.None));
        Assert.False(await duplicates.HasDuplicateAsync(
            new RegistrationDetails("Alex Example", "other@example.com", "+1 555 0100"),
            CancellationToken.None));
        Assert.False(await duplicates.HasDuplicateAsync(
            new RegistrationDetails("Alex Example", "alex@example.com", "555 0100"),
            CancellationToken.None));

        foreach (var profile in profiles)
        {
            profile.Mobile = "+1 555 0101";
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.False(await duplicates.HasDuplicateAsync(
            new RegistrationDetails("Alex Example", "alex@example.com", "+1 555 0100"),
            CancellationToken.None));
        Assert.True(await duplicates.HasDuplicateAsync(
            new RegistrationDetails("Alex Example", "alex@example.com", "+1 555 0101"),
            CancellationToken.None));
    }
}
