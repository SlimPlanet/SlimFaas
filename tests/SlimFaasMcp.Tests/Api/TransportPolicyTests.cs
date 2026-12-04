using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace SlimFaasMcp.Tests.Api;

public sealed class TransportPolicyTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task Upstream_client_applies_the_configured_certificate_policy(bool? validate)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var selfSigned = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        // Schannel needs a key container to use the private key for the server handshake.
        using var certificate = X509CertificateLoader.LoadPkcs12(
            selfSigned.ExportPkcs12(Pkcs12ExportPbeParameters.Pbes2Aes256Sha256, password: null),
            password: null, X509KeyStorageFlags.UserKeySet);

        var upstream = WebApplication.CreateSlimBuilder();
        upstream.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        await using var server = upstream.Build();
        server.MapGet("/", () => "upstream");
        await server.StartAsync();
        var address = Assert.Single(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);

        using var application = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Production");
            if (validate.HasValue)
                host.UseSetting("UpstreamTls:ValidateServerCertificate", validate.Value.ToString());
        });
        using var client = application.Services.GetRequiredService<IHttpClientFactory>().CreateClient("InsecureHttpClient");
        if (validate == true)
        {
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetStringAsync(address));
            Assert.Equal(HttpRequestError.SecureConnectionError, error.HttpRequestError);
            Assert.IsType<AuthenticationException>(error.InnerException);
        }
        else
        {
            Assert.Equal("upstream", await client.GetStringAsync(address));
        }
    }

    [Theory]
    [InlineData("https://dashboard.example.test", true)]
    [InlineData("https://dashboard.example.test.invalid", false)]
    [InlineData("https://dashboard-example.test", false)]
    public async Task Cors_only_returns_credentials_for_configured_origins(string origin, bool allowed)
    {
        using var application = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("Cors:Origins:0", "https://*.example.test");
            host.UseSetting("Cors:Credentials", "true");
        });
        using var client = application.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Add("Origin", origin);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        Assert.Equal(allowed, response.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.Equal(allowed, response.Headers.Contains("Access-Control-Allow-Credentials"));
        if (allowed)
            Assert.Equal(origin, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
    }
}
