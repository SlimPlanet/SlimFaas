using System.Net;
using System.Net.Sockets;
using SlimFaas.Local;

namespace SlimFaas.Tests.Local;

public sealed class LocalSupervisorTests
{
    [Fact]
    public void NodePortProbe_DetectsAnIPv4WildcardListenerAndAllowsReuseAfterShutdown()
    {
        using var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Assert.False(LocalManifestLoader.IsTcpPortAvailable(port, checkAllInterfaces: true));
        listener.Stop();
        Assert.True(LocalManifestLoader.IsTcpPortAvailable(port, checkAllInterfaces: true));
    }

    [Fact]
    public void NodePortProbe_DetectsAnIPv6OnlyListenerAndAllowsReuseAfterShutdown()
    {
        if (!Socket.OSSupportsIPv6)
            return;

        using var listener = new TcpListener(IPAddress.IPv6Any, 0);
        listener.Server.DualMode = false;
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Assert.True(LocalManifestLoader.IsTcpPortAvailable(port));
        Assert.False(LocalManifestLoader.IsTcpPortAvailable(port, checkAllInterfaces: true));
        listener.Stop();
        Assert.True(LocalManifestLoader.IsTcpPortAvailable(port, checkAllInterfaces: true));
    }

    [Theory]
    [InlineData("entrypointPort", false)]
    [InlineData("nodeHttpPortBase", false)]
    [InlineData("nodeHttpPortBase", true)]
    [InlineData("nodeH2cPortBase", true)]
    [InlineData("raftPortBase", true)]
    public async Task Up_RejectsOccupiedPortsBeforeOpeningState(string setting, bool listenAnyIP)
    {
        using var listener = listenAnyIP ? TcpListener.Create(0) : new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var cluster = new LocalClusterManifest
        {
            EntrypointPort = setting == "entrypointPort" ? port : 0,
            NodeHttpPortBase = setting == "nodeHttpPortBase" ? port : 0,
            NodeH2cPortBase = setting == "nodeH2cPortBase" ? port : null,
            RaftPortBase = setting == "raftPortBase" ? port : 0
        };
        DirectoryInfo directory = Directory.CreateTempSubdirectory("slimfaas-port-");
        try
        {
            // An unmarked directory makes --clean fail safely if the port check is skipped.
            var loaded = new LoadedLocalManifest(new LocalManifest { Cluster = cluster },
                Path.Combine(directory.FullName, "manifest.yaml"), directory.FullName, directory.FullName,
                IsPersistent: true);
            var supervisor = new LocalSupervisor(loaded, clean: true);
            LocalManifestException error = await Assert.ThrowsAsync<LocalManifestException>(
                () => supervisor.RunAsync(CancellationToken.None));

            string index = setting == "entrypointPort" ? "" : "[0]";
            Assert.Equal($"cluster.{setting}{index} port {port} is already in use.", error.Message);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
