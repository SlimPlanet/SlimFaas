using System.Net;
using DotNext.Net.Cluster.Consensus.Raft.Http;

namespace SlimData;

public static class Starter
{
    private static IServiceProvider ServiceProvider { get; set; } = null!;

    private static async Task UseAspNetCoreHost(string publicEndPoint,
        string? persistentStorage = null)
    {
        var uri = new Uri(publicEndPoint);

        var configuration = new Dictionary<string, string?>
        {
            { "partitioning", "false" },
            { "lowerElectionTimeout", "300" },
            { "upperElectionTimeout", "600" },
            { "warmupRounds", "100" },
            { "publicEndPoint", publicEndPoint },
            { "coldStart", "false" },
            { "requestJournal:memoryLimit", "10" },
            { "requestJournal:expiration", "00:00:15" },
            { "heartbeatThreshold", "0.6" }
        };
        if (!string.IsNullOrEmpty(persistentStorage))
            configuration[SlimPersistentState.LogLocation] = persistentStorage;

        var host = new HostBuilder().ConfigureWebHost(webHost =>
            {
                webHost.UseKestrel(options =>
                    {
                        ServiceProvider = options.ApplicationServices;
                        SlimDataListener.Listen(options, uri.Port, IPAddress.Loopback);
                    })
                    .UseStartup<Startup>();
            })
            .ConfigureLogging(ConfigureLogging)
            .ConfigureAppConfiguration(builder => builder.AddInMemoryCollection(configuration))
            .JoinCluster()
            .Build();

        try
        {
            // DotNext reads the restored snapshot synchronously when constructing the WAL.
            await host.Services.GetRequiredService<SlimPersistentState>().RestoreAsync(CancellationToken.None);
        }
        catch
        {
            // RunAsync owns disposal once entered; restoration failures occur before that.
            if (host is IAsyncDisposable asyncHost)
                await asyncHost.DisposeAsync();
            else
                host.Dispose();
            throw;
        }
        await host.RunAsync();
    }

    private static void ConfigureLogging(ILoggingBuilder builder)
    {
        builder.AddConsole().SetMinimumLevel(LogLevel.Warning);
    }

    public static Task StartNode(string publicEndPoint = "http://localhost:3262", string? persistentStorage = null)
    {
        return UseAspNetCoreHost(publicEndPoint, persistentStorage);
    }
}
