using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SlimData;
using SlimData.Options;
using SlimFaas.Options;

namespace SlimFaas.Tests;

public sealed class AdaptiveOffloadPolicyTests
{
    [Fact]
    public void AppliedQueueBytesUseIndependentInclusiveWatermarks()
    {
        long hot = 100;
        int members = 3;
        var policy = new AdaptiveOffloadPolicy(new() { HighBytes = 100, LowBytes = 60 },
            name => name == "hot" ? hot : 0, () => members);
        const long normal = 1048576;
        Assert.Equal(65535, policy.Threshold("hot", normal));
        Assert.Equal(normal, policy.Threshold("cold", normal));
        hot = 61;
        Assert.Equal(65535, policy.Threshold("hot", normal));
        policy.RequireQuorum(2);
        Assert.Throws<SlimDataUnavailableException>(() => policy.RequireQuorum(1));
        members = 5;
        Assert.Equal(normal, policy.Threshold("hot", normal));
        Assert.Throws<SlimDataUnavailableException>(() => policy.RequireQuorum(2));
        members = 3;
        hot = 60;
        Assert.Equal(normal, policy.Threshold("hot", normal));
        hot = 99;
        Assert.Equal(normal, policy.Threshold("hot", normal));
    }

    [Fact]
    public void DisabledPolicyDoesNotReadStateAndTinyBodiesStayInline()
    {
        var policy = new AdaptiveOffloadPolicy(new(), _ => throw new InvalidOperationException(),
            () => throw new InvalidOperationException());
        Assert.Equal(1024, policy.Threshold("hot", 1024));
        Assert.False(new AdaptiveOffloadOptions { HighBytes = 1, MinimumBodyBytes = 4096 }.Valid(1048576));
        Assert.False(new AdaptiveOffloadOptions { HighBytes = 1, LowBytes = 1 }.Valid(1048576));
        Assert.False(new AdaptiveOffloadOptions { HighBytes = 1 }.Valid(65535));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void RejectsUnconfirmedFileStorage(int copies, bool durable)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SlimFaas:AdaptiveOffload:HighBytes"] = "1024"
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSlimFaasOptions(configuration);
        services.Configure<ClusterFileOptions>(o => { o.DurableWrites = durable; o.RequiredDurableCopies = copies; });
        using var provider = services.BuildServiceProvider();
        var error = Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptions<SlimFaasOptions>>().Value);
        Assert.Contains("two confirmed copies", error.Message, StringComparison.Ordinal);
    }
}
