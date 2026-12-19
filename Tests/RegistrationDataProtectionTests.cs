using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace DiscoverJesus.Api.Tests;

public sealed class RegistrationDataProtectionTests
{
    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task HostedRegistrationRequiresExplicitProtection(string environment)
    {
        await using var application = new ConfiguredApplication(environment, new()
        {
            ["Registration:EnableSelfRegistration"] = "true"
        });

        var error = Assert.Throws<InvalidOperationException>(() => application.CreateClient());
        Assert.Contains("Registration:DataProtection", error.Message);
    }

    [Fact]
    public async Task DisabledRegistrationDoesNotRequireProtectionConfiguration()
    {
        await using var application = new ConfiguredApplication("Production", new());
        using var client = application.CreateClient();
        using var response = await client.GetAsync("/health");
        response.EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public async Task LocalTestEnvironmentsCanUseDefaultProtection(string environment)
    {
        await using var application = new ConfiguredApplication(environment, new()
        {
            ["Registration:EnableSelfRegistration"] = "true"
        });
        using var client = application.CreateClient();
        using var response = await client.GetAsync("/health");
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task KeyRingSurvivesRestartAndRestoration()
    {
        using var files = new TestFiles();
        var current = files.CreateCertificate();
        var configuration = files.Configuration(current);
        string payload;
        await using (var first = new ConfiguredApplication("Production", configuration))
        {
            using var client = first.CreateClient();
            payload = Protector(first).Protect("test payload");
        }

        await using (var restarted = new ConfiguredApplication("Production", configuration))
        {
            using var client = restarted.CreateClient();
            Assert.Equal("test payload", Protector(restarted).Unprotect(payload));
        }

        var backup = files.NewDirectory();
        foreach (var path in Directory.GetFiles(files.KeyRingPath))
        {
            File.Copy(path, Path.Combine(backup, Path.GetFileName(path)));
        }
        configuration["Registration:DataProtection:KeyRingPath"] = backup;
        await using var restored = new ConfiguredApplication("Production", configuration);
        using var restoredClient = restored.CreateClient();
        Assert.Equal("test payload", Protector(restored).Unprotect(payload));
    }

    [Fact]
    public async Task RotationRetainsOldAndNewProtectedPayloads()
    {
        using var files = new TestFiles();
        var oldCertificate = files.CreateCertificate();
        var newCertificate = files.CreateCertificate();
        string oldPayload;
        await using (var oldApplication = new ConfiguredApplication("Production", files.Configuration(oldCertificate)))
        {
            using var client = oldApplication.CreateClient();
            oldPayload = Protector(oldApplication).Protect("old payload");
        }

        var rotated = files.Configuration(newCertificate);
        rotated["Registration:DataProtection:PreviousCertificates:0:Path"] = oldCertificate.Path;
        rotated["Registration:DataProtection:PreviousCertificates:0:Password"] = oldCertificate.Password;
        await using (var rotation = new ConfiguredApplication("Production", rotated))
        {
            using var client = rotation.CreateClient();
            var manager = rotation.Services.GetRequiredService<IKeyManager>();
            manager.CreateNewKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(90));
            Assert.Equal(2, manager.GetAllKeys().Count);
        }

        string newPayload;
        await using (var restarted = new ConfiguredApplication("Production", rotated))
        {
            using var client = restarted.CreateClient();
            Assert.Equal("old payload", Protector(restarted).Unprotect(oldPayload));
            newPayload = Protector(restarted).Protect("new payload");
            Assert.Equal("new payload", Protector(restarted).Unprotect(newPayload));
        }

        await using var missingOldCertificate = new ConfiguredApplication("Production", files.Configuration(newCertificate));
        using var missingClient = missingOldCertificate.CreateClient();
        Assert.Equal("new payload", Protector(missingOldCertificate).Unprotect(newPayload));
        Assert.ThrowsAny<CryptographicException>(() => Protector(missingOldCertificate).Unprotect(oldPayload));
    }

    [Fact]
    public async Task InvalidCurrentCertificatesAreRejectedButExpiredPreviousCertificatesAreAccepted()
    {
        using var files = new TestFiles();
        var expired = files.CreateCertificate(expired: true);
        await using (var invalid = new ConfiguredApplication("Production", files.Configuration(expired)))
        {
            var error = Assert.Throws<InvalidOperationException>(() => invalid.CreateClient());
            Assert.Contains("validity period", error.Message);
        }

        var publicOnly = files.CreateCertificate(publicOnly: true);
        await using (var invalid = new ConfiguredApplication("Production", files.Configuration(publicOnly)))
        {
            var error = Assert.Throws<InvalidOperationException>(() => invalid.CreateClient());
            Assert.Contains("RSA private key", error.Message);
        }

        string oldPayload;
        using (var oldCertificate = X509CertificateLoader.LoadPkcs12FromFile(expired.Path, expired.Password))
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDataProtection()
                .SetApplicationName("registration-protection-test")
                .PersistKeysToFileSystem(new DirectoryInfo(files.KeyRingPath))
                .ProtectKeysWithCertificate(oldCertificate);
            using var provider = services.BuildServiceProvider();
            oldPayload = provider.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector("registration-test").Protect("old test");
        }

        var current = files.CreateCertificate();
        var configuration = files.Configuration(current);
        configuration["Registration:DataProtection:PreviousCertificates:0:Path"] = expired.Path;
        configuration["Registration:DataProtection:PreviousCertificates:0:Password"] = expired.Password;
        await using var application = new ConfiguredApplication("Production", configuration);
        using var client = application.CreateClient();
        var protector = Protector(application);
        Assert.Equal("old test", protector.Unprotect(oldPayload));
        Assert.Equal("test", protector.Unprotect(protector.Protect("test")));
    }

    [Fact]
    public async Task IncompleteAndInvalidConfigurationFailsWithoutExposingPassword()
    {
        using var files = new TestFiles();
        var certificate = files.CreateCertificate();
        var incomplete = files.Configuration(certificate);
        incomplete.Remove("Registration:DataProtection:ApplicationName");
        await using (var application = new ConfiguredApplication("Production", incomplete))
        {
            var error = Assert.Throws<InvalidOperationException>(() => application.CreateClient());
            Assert.Contains("ApplicationName", error.Message);
        }

        var invalid = files.Configuration(certificate);
        var wrongPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        invalid["Registration:DataProtection:CertificatePassword"] = wrongPassword;
        await using var badCertificate = new ConfiguredApplication("Production", invalid);
        var failure = Assert.Throws<InvalidOperationException>(() => badCertificate.CreateClient());
        Assert.Contains("CertificatePath", failure.Message);
        Assert.DoesNotContain(wrongPassword, failure.ToString());
    }

    [Fact]
    public async Task PathsMustBeAbsoluteAndOutsideTheSiteRoot()
    {
        using var files = new TestFiles();
        var certificate = files.CreateCertificate();
        var relative = files.Configuration(certificate);
        relative["Registration:DataProtection:KeyRingPath"] = "relative-keys";
        await using (var application = new ConfiguredApplication("Production", relative))
        {
            var error = Assert.Throws<InvalidOperationException>(() => application.CreateClient());
            Assert.Contains("absolute path", error.Message);
        }

        await using var baseline = new ConfiguredApplication("Production", new());
        using var client = baseline.CreateClient();
        var contentRoot = baseline.Services.GetRequiredService<IHostEnvironment>().ContentRootPath;
        var inside = files.Configuration(certificate);
        inside["Registration:DataProtection:CertificatePath"] = Path.Combine(contentRoot, "certificate.pfx");
        await using var insideApplication = new ConfiguredApplication("Production", inside);
        var insideError = Assert.Throws<InvalidOperationException>(() => insideApplication.CreateClient());
        Assert.Contains("outside the site root", insideError.Message);
    }

    private static IDataProtector Protector(ConfiguredApplication application) =>
        application.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("registration-test");

    private sealed class ConfiguredApplication(string environment, Dictionary<string, string?> values)
        : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            builder.ConfigureHostConfiguration(configuration =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] =
                        "Server=localhost;Database=RegistrationProtectionTests;Integrated Security=True;TrustServerCertificate=True",
                    ["WebAuthn:RPID"] = "example.com",
                    ["WebAuthn:Origins:0"] = "https://studio.example.com",
                    ["Cors:AllowedOrigins:0"] = "https://studio.example.com"
                };
                foreach (var item in values)
                {
                    settings[item.Key] = item.Value;
                }
                configuration.AddInMemoryCollection(settings);
            });
            return base.CreateHost(builder);
        }
    }

    private sealed class TestFiles : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "DiscoverJesusDataProtectionTests-" + Guid.NewGuid().ToString("N"));
        public string KeyRingPath { get; }

        public TestFiles()
        {
            Directory.CreateDirectory(root);
            KeyRingPath = NewDirectory();
        }

        public string NewDirectory()
        {
            var path = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        public (string Path, string Password) CreateCertificate(bool expired = false, bool publicOnly = false)
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=DataProtectionTest", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var certificate = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(expired ? -30 : -1),
                DateTimeOffset.UtcNow.AddDays(expired ? -1 : 30));
            using var exportedCertificate = publicOnly
                ? X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert))
                : null;
            var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
            var path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".pfx");
            File.WriteAllBytes(path, (exportedCertificate ?? certificate).Export(X509ContentType.Pfx, password));
            return (path, password);
        }

        public Dictionary<string, string?> Configuration((string Path, string Password) certificate) => new()
        {
            ["Registration:EnableSelfRegistration"] = "true",
            ["Registration:DataProtection:KeyRingPath"] = KeyRingPath,
            ["Registration:DataProtection:ApplicationName"] = "registration-protection-test",
            ["Registration:DataProtection:CertificatePath"] = certificate.Path,
            ["Registration:DataProtection:CertificatePassword"] = certificate.Password
        };

        public void Dispose() => Directory.Delete(root, recursive: true);
    }
}
