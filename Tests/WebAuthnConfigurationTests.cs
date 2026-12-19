using System.Net;
using Fido2NetLib;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace DiscoverJesus.Api.Tests;

public sealed class WebAuthnConfigurationTests
{
    [Theory]
    [InlineData("example.com", "https://example.com")]
    [InlineData("example.com", "https://studio-dev.example.com")]
    [InlineData("localhost", "http://localhost:5173")]
    public async Task ConfiguredOriginCanMatchOrBeUnderRelyingParty(string relyingParty, string origin)
    {
        await using var factory = new ConfiguredApplication(relyingParty, origin);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var webAuthn = factory.Services.GetRequiredService<IOptions<Fido2Configuration>>().Value;
        Assert.Equal(relyingParty, webAuthn.RPID);
        Assert.Equal([origin], webAuthn.Origins);
    }

    [Theory]
    [InlineData("example.com", "https://notexample.com")]
    [InlineData("example.com", "https://example.com.attacker.test")]
    [InlineData("example.com", "https://other.test")]
    [InlineData("example.com", "https://studio.example.com/path")]
    public async Task InvalidOrUnrelatedOriginsAreRejected(string relyingParty, string origin)
    {
        await using var factory = new ConfiguredApplication(relyingParty, origin, "https://example.com");

        var exception = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());

        Assert.Contains("WebAuthn:RPID", exception.Message);
    }

    [Fact]
    public async Task ProductionStillRequiresCorsToMatchTheExactConfiguredOrigin()
    {
        await using var factory = new ConfiguredApplication(
            "example.com", "https://studio.example.com", "https://other.example.com", "Production");

        var exception = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());

        Assert.Contains("Cors:AllowedOrigins", exception.Message);
    }

    [Fact]
    public async Task ProductionAllowsExplicitSubdomainOriginWithParentRelyingParty()
    {
        await using var factory = new ConfiguredApplication(
            "example.com", "https://studio.example.com", environment: "Production");
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var webAuthn = factory.Services.GetRequiredService<IOptions<Fido2Configuration>>().Value;
        Assert.Equal("example.com", webAuthn.RPID);
        Assert.Equal(["https://studio.example.com"], webAuthn.Origins);
    }

    [Fact]
    public async Task ProductionCanConfigureNativeOriginWithoutAllowingItInCors()
    {
        await using var factory = new ConfiguredApplication(
            "example.com", "https://studio.example.com", environment: "Production",
            additionalWebAuthnOrigin: "https://example.com");
        using var client = factory.CreateClient();
        using var nativeRequest = new HttpRequestMessage(HttpMethod.Get, "/health");
        nativeRequest.Headers.Add("Origin", "https://example.com");
        using var nativeResponse = await client.SendAsync(nativeRequest);
        Assert.Equal(HttpStatusCode.OK, nativeResponse.StatusCode);
        Assert.False(nativeResponse.Headers.Contains("Access-Control-Allow-Origin"));

        using var studioRequest = new HttpRequestMessage(HttpMethod.Get, "/health");
        studioRequest.Headers.Add("Origin", "https://studio.example.com");
        using var studioResponse = await client.SendAsync(studioRequest);
        Assert.Equal("https://studio.example.com",
            Assert.Single(studioResponse.Headers.GetValues("Access-Control-Allow-Origin")));
        var webAuthn = factory.Services.GetRequiredService<IOptions<Fido2Configuration>>().Value;
        Assert.True(webAuthn.Origins.SetEquals(["https://studio.example.com", "https://example.com"]));
        Assert.DoesNotContain("https://other.example.com", webAuthn.Origins);
    }

    [Fact]
    public async Task ProductionRejectsAdditionalUnrelatedWebAuthnOrigin()
    {
        await using var factory = new ConfiguredApplication(
            "example.com", "https://studio.example.com", environment: "Production",
            additionalWebAuthnOrigin: "https://attacker.test");

        var exception = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("WebAuthn:RPID", exception.Message);
    }

    private sealed class ConfiguredApplication(
        string relyingParty,
        string origin,
        string? corsOrigin = null,
        string environment = "Testing",
        string? additionalWebAuthnOrigin = null) : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            builder.ConfigureHostConfiguration(configuration =>
            {
                var values = new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] =
                        "Server=localhost;Database=WebAuthnConfigurationTests;Integrated Security=True;TrustServerCertificate=True",
                    ["WebAuthn:RPID"] = relyingParty,
                    ["WebAuthn:Origins:0"] = origin,
                    ["Cors:AllowedOrigins:0"] = corsOrigin ?? origin
                };
                if (additionalWebAuthnOrigin is not null)
                {
                    values["WebAuthn:Origins:1"] = additionalWebAuthnOrigin;
                }
                configuration.AddInMemoryCollection(values);
            });
            return base.CreateHost(builder);
        }
    }
}
