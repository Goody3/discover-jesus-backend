using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;

namespace DiscoverJesus.Api.Services;

internal static class RegistrationDataProtection
{
    public static void Configure(IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var section = configuration.GetSection("Registration:DataProtection");
        var configured = section.GetChildren().Any();
        if (!configured)
        {
            if (configuration.GetValue<bool>("Registration:EnableSelfRegistration")
                && !environment.IsDevelopment()
                && !environment.IsEnvironment("Testing"))
            {
                throw new InvalidOperationException(
                    "Configure Registration:DataProtection before enabling self-registration outside Development or Testing.");
            }

            services.AddDataProtection();
            return;
        }

        var directory = RequiredValue(section, "KeyRingPath");
        var applicationName = RequiredValue(section, "ApplicationName");
        var certificatePath = RequiredValue(section, "CertificatePath");
        var password = RequiredPassword(section, "CertificatePassword");
        ValidateExternalPath(directory, environment.ContentRootPath, "KeyRingPath");
        ValidateExternalPath(certificatePath, environment.ContentRootPath, "CertificatePath");
        if (!Directory.Exists(directory))
        {
            throw new InvalidOperationException("The configured Registration:DataProtection:KeyRingPath must be an existing directory.");
        }

        var certificate = LoadCertificate(certificatePath, password, "CertificatePath");
        var previousCertificates = new List<X509Certificate2>();
        try
        {
            var now = DateTime.UtcNow;
            if (certificate.NotBefore.ToUniversalTime() > now || certificate.NotAfter.ToUniversalTime() <= now)
            {
                throw new InvalidOperationException("The current Data Protection certificate must be within its validity period.");
            }

            foreach (var previous in section.GetSection("PreviousCertificates").GetChildren())
            {
                var previousPath = RequiredValue(previous, "Path");
                var previousPassword = RequiredPassword(previous, "Password");
                ValidateExternalPath(previousPath, environment.ContentRootPath, "PreviousCertificates:Path");
                previousCertificates.Add(LoadCertificate(previousPath, previousPassword, "PreviousCertificates:Path"));
            }

            var dataProtection = services.AddDataProtection()
                .SetApplicationName(applicationName)
                .PersistKeysToFileSystem(new DirectoryInfo(directory))
                .ProtectKeysWithCertificate(certificate);
            if (previousCertificates.Count > 0)
            {
                dataProtection.UnprotectKeysWithAnyCertificate(previousCertificates.ToArray());
            }
        }
        catch
        {
            certificate.Dispose();
            foreach (var previous in previousCertificates)
            {
                previous.Dispose();
            }
            throw;
        }
    }

    private static string RequiredValue(IConfiguration section, string name)
    {
        var value = section[name];
        return !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"Configure Registration:DataProtection:{name}.");
    }

    private static string RequiredPassword(IConfiguration section, string name)
    {
        var value = section[name];
        return !string.IsNullOrEmpty(value)
            ? value
            : throw new InvalidOperationException($"Configure the password for Registration:DataProtection:{name}.");
    }

    private static void ValidateExternalPath(string path, string contentRoot, string name)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            throw new InvalidOperationException($"Registration:DataProtection:{name} must be an absolute path outside the site root.");
        }
        var relative = Path.GetRelativePath(contentRoot, path);
        if (!Path.IsPathFullyQualified(relative)
            && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Registration:DataProtection:{name} must be outside the site root.");
        }
    }

    private static X509Certificate2 LoadCertificate(string path, string password, string name)
    {
        X509Certificate2 certificate;
        try
        {
            var flags = OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
            certificate = X509CertificateLoader.LoadPkcs12FromFile(path, password, flags);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new InvalidOperationException($"Unable to load Registration:DataProtection:{name}.", error);
        }
        try
        {
            using var privateKey = certificate.GetRSAPrivateKey();
            if (privateKey is null)
            {
                throw new InvalidOperationException($"Registration:DataProtection:{name} must contain an RSA private key.");
            }
            return certificate;
        }
        catch
        {
            certificate.Dispose();
            throw;
        }
    }
}
