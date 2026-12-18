using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using SlimFaas.Kubernetes;
using SlimFaas.Logs;
using System.Text.Json;

using ZLinq;

namespace SlimFaas.Local;

public sealed class LocalSupervisor(LoadedLocalManifest loaded, bool clean)
{
    private readonly string _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        EnsureClusterPortsAvailable();
        using LocalStateStore state = LocalStateStore.Open(loaded, clean);
        var allocator = new LocalPortAllocator(loaded, state);
        await using var functions = new LocalFunctionManager(loaded, allocator, state, _token);
        await using var jobs = new LocalJobManager(loaded, state, _token);
        await using var processes = new LocalProcessManager(loaded, allocator, state);
        allocator.Prune(functions.PortAllocationIds
            .Concat(processes.PortAllocationIds)
            .ToHashSet(StringComparer.Ordinal));
        processes.PreparePorts();

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(LocalSupervisor).Assembly.GetName().Name
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, ProcessControlJsonContext.Default));

        WebApplication control = builder.Build();
        LocalNodeManager? nodes = null;

        control.Use(async (context, next) =>
        {
            if (!context.Request.Headers.TryGetValue(
                    ProcessKubernetesService.TokenHeaderName,
                    out Microsoft.Extensions.Primitives.StringValues supplied) ||
                !TokensEqual(supplied.ToString(), _token))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await next(context);
        });

        control.MapGet("/v1/topology", (string? @namespace) =>
        {
            string namespaceName = string.IsNullOrWhiteSpace(@namespace) ? loaded.Manifest.Name : @namespace;
            IList<DeploymentInformation> functionSnapshot = functions.Snapshot(namespaceName, out var present);
            IList<PodInformation> nodeSnapshot = nodes?.Snapshot() ?? CreateInitialNodeSnapshot();
            var topology = new DeploymentsInformations(
                Functions: functionSnapshot,
                SlimFaas: new SlimFaasDeploymentInformation(loaded.Manifest.Cluster.Nodes, nodeSnapshot),
                Pods: functionSnapshot.AsValueEnumerable().SelectMany(static item => item.Pods.AsValueEnumerable()).ToList(),
                LocalProcesses: processes.Snapshot().AsValueEnumerable().ToDictionary(
                    static status => status.Name,
                    static status => status.Running,
                    StringComparer.OrdinalIgnoreCase)) { PresentReplicaIds = present };
            return Results.Json(topology, ProcessControlJsonContext.Default.DeploymentsInformations);
        });

        control.MapPut(
            "/v1/functions/{name}/scale",
            async (string name, ProcessScaleCommand command, CancellationToken token) =>
            {
                ReplicaRequest? result = await functions.ScaleAsync(
                    new ReplicaRequest(name, loaded.Manifest.Name, command.Replicas, PodType.Deployment),
                    token);
                return result is null
                    ? Results.NotFound()
                    : Results.NoContent();
            });

        control.MapGet(
            "/v1/jobs/configuration",
            () => Results.Json(
                jobs.Configuration,
                ProcessControlJsonContext.Default.SlimFaasJobConfiguration));

        control.MapPost(
            "/v1/jobs",
            async (ProcessCreateJobCommand command, CancellationToken token) =>
            {
                try
                {
                    await jobs.CreateAsync(command, token);
                    return Results.Accepted();
                }
                catch (LocalManifestException exception)
                {
                    return Results.BadRequest(new ProcessControlError(exception.Message));
                }
            });

        control.MapGet(
            "/v1/jobs",
            () => Results.Json(
                jobs.Snapshot(),
                ProcessControlJsonContext.Default.ListJob));

        control.MapDelete(
            "/v1/jobs/{name}",
            async (string name, CancellationToken token) =>
            {
                await jobs.DeleteAsync(name, token);
                return Results.NoContent();
            });

        var logs = new LocalInstanceLogs(loaded, state, () =>
            new DeploymentsInformations(functions.Snapshot(loaded.Manifest.Name),
                new SlimFaasDeploymentInformation(loaded.Manifest.Cluster.Nodes, nodes?.Snapshot() ?? []), []),
            jobs.Snapshot);
        control.MapGet("/v1/log-sources", async (string kind, string name, string? replica, CancellationToken ct) =>
            Results.Json(await logs.GetSourcesAsync(new LogTarget(kind, name, string.IsNullOrEmpty(replica) ? null : replica), ct), LogJsonContext.Default.LogSources));
        control.MapGet("/v1/logs", async (HttpContext context, string source) =>
        {
            var ct = context.RequestAborted;
            context.Response.ContentType = "application/x-ndjson";
            await context.Response.StartAsync(ct);
            await context.Response.Body.FlushAsync(ct);
            string? status = null;
            try
            {
                await foreach (var item in logs.ReadAsync(source, ct))
                {
                    await context.Response.WriteAsync(JsonSerializer.Serialize(item, LogJsonContext.Default.LogReadItem) + "\n", ct);
                    await context.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (FileNotFoundException) { status = "Source removed"; }
            catch (UnauthorizedAccessException) { status = "Access denied"; }
            catch (IOException) { status = "Disconnected"; }
            if (status is not null)
            {
                await context.Response.WriteAsync(JsonSerializer.Serialize(new LogReadItem("", Status: status), LogJsonContext.Default.LogReadItem) + "\n", ct);
                await context.Response.Body.FlushAsync(ct);
            }
        });

        await control.StartAsync(cancellationToken);
        Uri controlUri = GetControlUri(control);
        var nodeManager = new LocalNodeManager(loaded, state, controlUri, _token);
        nodes = nodeManager;
        LocalTcpGateway? gateway = null;
        try
        {
            await Task.WhenAll(
                functions.StartAsync(cancellationToken),
                processes.StartAsync(cancellationToken),
                nodeManager.StartAsync(cancellationToken));
#pragma warning disable CA2000 // disposed in the finally block below
            gateway = new LocalTcpGateway(loaded.Manifest.Cluster.EntrypointPort, nodeManager);
#pragma warning restore CA2000
            gateway.Start();
            await jobs.StartAsync(cancellationToken);

            Console.WriteLine(
                $"SlimFaas local '{loaded.Manifest.Name}' is running with {loaded.Manifest.Cluster.Nodes} node(s).");
            Console.WriteLine($"Auxiliary processes: {loaded.Manifest.Processes.Count}");
            Console.WriteLine($"Entrypoint: http://127.0.0.1:{loaded.Manifest.Cluster.EntrypointPort}");
            Console.WriteLine($"State: {loaded.StateDirectory}");
            Console.WriteLine("Press Ctrl+C to stop.");

            try
            {
                Task stopped = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                await await Task.WhenAny(stopped, jobs.Completion);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                ILogger logger = LocalProcessOutputLog.ConsoleLogger;
                if (logger.IsEnabled(LogLevel.Critical))
                    logger.LogLocalSupervisionFailedBeforeCleanup(exception.ToString());
                throw;
            }
        }
        finally
        {
            if (gateway is not null)
                await gateway.DisposeAsync();
            await nodeManager.DisposeAsync();
            await control.StopAsync(CancellationToken.None);
            await control.DisposeAsync();
        }
    }

    private List<PodInformation> CreateInitialNodeSnapshot()
        => Enumerable.Range(0, loaded.Manifest.Cluster.Nodes)
            .Select(index => new PodInformation(
                Name: $"slimfaas-{index}",
                Started: false,
                Ready: false,
                Ip: "127.0.0.1",
                DeploymentName: "slimfaas",
                Ports: loaded.Manifest.Cluster.NodePorts(index),
                ServiceName: "slimfaas")
            {
                Annotations = LocalNodeManager.MetricsAnnotations(
                    loaded.Manifest.Cluster.NodeHttpPortBase + index)
            })
            .ToList();

    private void EnsureClusterPortsAvailable()
    {
        var ports = new Dictionary<int, string>
        {
            [loaded.Manifest.Cluster.EntrypointPort] = "cluster.entrypointPort"
        };
        for (var index = 0; index < loaded.Manifest.Cluster.Nodes; index++)
        {
            ports[loaded.Manifest.Cluster.NodeHttpPortBase + index] =
                $"cluster.nodeHttpPortBase[{index}]";
            if (loaded.Manifest.Cluster.NodeH2cPortBase is int h2c)
                ports[h2c + index] = $"cluster.nodeH2cPortBase[{index}]";
            ports[loaded.Manifest.Cluster.RaftPortBase + index] = $"cluster.raftPortBase[{index}]";
        }

        foreach ((int port, string setting) in ports)
        {
            bool nodePort = port != loaded.Manifest.Cluster.EntrypointPort;
            if (!LocalManifestLoader.IsTcpPortAvailable(port, checkAllInterfaces: nodePort))
                throw new LocalManifestException($"{setting} port {port} is already in use.");
        }
    }

    private static Uri GetControlUri(WebApplication application)
    {
        IServer server = application.Services.GetRequiredService<IServer>();
        string address = server.Features.Get<IServerAddressesFeature>()?.Addresses.SingleOrDefault()
                         ?? throw new InvalidOperationException(
                             "The local supervisor did not publish a control address.");
        return new Uri(address);
    }

    private static bool TokensEqual(string supplied, string expected)
    {
        byte[] suppliedBytes = Encoding.UTF8.GetBytes(supplied);
        byte[] expectedBytes = Encoding.UTF8.GetBytes(expected);
        return suppliedBytes.Length == expectedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(suppliedBytes, expectedBytes);
    }
}
