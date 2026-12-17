using DotNext.Net.Cluster.Consensus.Raft.Http;
using DotNext.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace SlimData.Tests;

public sealed class RaftTransportTests
{
    [Fact]
    public async Task Protocol_overrides_cannot_enable_http2_for_consensus()
    {
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ProtocolVersion"] = "Http2", ["ProtocolVersionPolicy"] = "RequestVersionOrHigher" }).Build();
        var services = new ServiceCollection();
        services.AddSingleton(configuration).AddLogging();
        services.Configure<HttpClusterMemberConfiguration>(configuration);
        new Startup(configuration).ConfigureServices(services);
        await using ServiceProvider provider = services.BuildServiceProvider();
        HttpClusterMemberConfiguration options = provider.GetRequiredService<IOptions<HttpClusterMemberConfiguration>>().Value;
        Assert.Equal(HttpProtocolVersion.Http1, options.ProtocolVersion);
        Assert.Equal(HttpVersionPolicy.RequestVersionExact, options.ProtocolVersionPolicy);
    }
}
