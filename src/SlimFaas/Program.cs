using SlimFaas.Scaling;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using DotNext.Net.Cluster.Consensus.Raft;
using DotNext.Net.Cluster.Consensus.Raft.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using MemoryPack;
using Prometheus;
using SlimData;
using SlimData.Commands;
using SlimData.Expiration;
using SlimFaas;
using SlimFaas.Configuration;
using SlimFaas.Database;
using SlimFaas.DeadLetters;
using SlimFaas.Endpoints;
using SlimFaas.Extensions;
using SlimFaas.Jobs;
using SlimFaas.Kubernetes;
using SlimFaas.Local;
using SlimFaas.Logs;
using SlimFaas.Middleware;
using SlimFaas.Options;
using SlimFaas.Security;
using SlimFaas.Streams;
using SlimFaas.WebSocket;
using SlimFaas.Workers;

#pragma warning disable CA2252 // DotNext preview APIs (IAsyncBinaryReader, static abstract members)

PrometheusMeterFilter.ConfigureDefaultAdapter();

int? localCommandExitCode = await LocalCommand.TryRunAsync(args);
if (localCommandExitCode.HasValue)
{
    Environment.ExitCode = localCommandExitCode.Value;
    return;
}

// Collection element formatters may first be used while decoding another
// node's persisted jobs. Root the generated implementations for Native AOT.
MemoryPackFormatterProvider.Register<EnvVarInput>();
MemoryPackFormatterProvider.Register<SecretRef>();
MemoryPackFormatterProvider.Register<ConfigMapRef>();
MemoryPackFormatterProvider.Register<FieldRef>();
MemoryPackFormatterProvider.Register<ResourceFieldRef>();
MemoryPackFormatterProvider.Register<CreateJobResources>();
MemoryPackFormatterProvider.Register<ScheduleCreateJob>();
MemoryPackFormatterProvider.Register<SlimfaasJob>();

// Load configuration early
string? environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
IConfigurationRoot configurationRoot = new ConfigurationBuilder()
    .AddJsonFile("appsettings.json")
    .AddJsonFile($"appsettings.{environment}.json", true)
    .AddEnvironmentVariables()
    .Build();

// Create early logger for startup
using var loggerFactory = LoggerFactory.Create(builder =>
{
    builder.AddConfiguration(configurationRoot.GetSection("Logging"));
    builder.AddConsole();
    builder.AddDebug();
});
var startupLogger = loggerFactory.CreateLogger("SlimFaas.Startup");
startupLogger.LogSlimDataCommandProtocolAssembly(SlimDataCommandProtocol.Current, SlimDataCommandProtocol.AssemblyVersion);

// Bind options
var slimFaasOptions = new SlimFaasOptions();
configurationRoot.GetSection(SlimFaasOptions.SectionName).Bind(slimFaasOptions);
if (slimFaasOptions.AllowUnsecureSsl)
    startupLogger.LogInternalTlsVerificationDisabled();

var slimDataOptions = new SlimDataOptions();
configurationRoot.GetSection(SlimDataOptions.SectionName).Bind(slimDataOptions);

var workersOptions = new WorkersOptions();
configurationRoot.GetSection(WorkersOptions.SectionName).Bind(workersOptions);


string slimDataDirectory = slimDataOptions.Directory ?? OptionsExtensions.GetTemporaryDirectory();

string? slimDataConfigurationString = slimDataOptions.Configuration ?? "";
DictionnaryString slimDataConfiguration = new();

if (!string.IsNullOrEmpty(slimDataConfigurationString))
{
    slimDataConfigurationString = JsonMinifier.MinifyJson(slimDataConfigurationString);
    if (!string.IsNullOrEmpty(slimDataConfigurationString))
    {
        var dictionnaryDeserialize = JsonSerializer.Deserialize(slimDataConfigurationString,
            DictionnaryStringSerializerContext.Default.DictionnaryString);
        if (dictionnaryDeserialize != null)
        {
            slimDataConfiguration = dictionnaryDeserialize;
        }
    }
}

const string coldstart = "coldStart";
bool slimDataAllowColdStart =
    bool.Parse(slimDataConfiguration.GetValueOrDefault(coldstart) ??
                                                                slimDataOptions.AllowColdStart.ToString());

ServiceCollection serviceCollectionStarter = new();
serviceCollectionStarter.AddOptions<SlimFaasOptions>()
    .Bind(configurationRoot.GetSection(SlimFaasOptions.SectionName))
    .Validate(options => options.DeadLetterQueue is not null &&
        Enum.IsDefined(options.DeadLetterQueue.DefaultVisibility), "Invalid DeadLetterQueue visibility.")
    .Validate(options => options.Streams is not null &&
        Enum.IsDefined(options.Streams.DefaultVisibility), "Invalid Streams visibility.")
    .ValidateOnStart();
serviceCollectionStarter.AddSingleton<INamespaceProvider, NamespaceProvider>();
serviceCollectionStarter.AddSingleton<FunctionProtocolDiscovery>();
serviceCollectionStarter.AddSingleton<NetworkActivityTracker>();
serviceCollectionStarter.AddHttpClient(ScalingLeaderClient.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(ScalingLeaderClient.CreateHandler);
serviceCollectionStarter.AddSingleton<IReplicasService, ReplicasService>();
serviceCollectionStarter.AddSingleton<StreamDemandStore>();
serviceCollectionStarter.AddSingleton<AdmissionState>();
serviceCollectionStarter.AddSingleton<HistoryHttpMemoryService, HistoryHttpMemoryService>();
serviceCollectionStarter.AddSingleton<ISlimFaasPorts, SlimFaasPorts>();
serviceCollectionStarter.AddSingleton<FunctionStatusCache>();
serviceCollectionStarter.AddSingleton<WakeUpGate>();
serviceCollectionStarter.AddSingleton<IJobConfiguration, JobConfiguration>();

serviceCollectionStarter.AddLogging(loggingBuilder =>
{
    loggingBuilder.AddConfiguration(configurationRoot.GetSection("Logging"));
    loggingBuilder.AddConsole();
    loggingBuilder.AddDebug();
});

var envOrConfig = slimFaasOptions.Orchestrator;
startupLogger.LogUsingOrchestrator(envOrConfig);
var usePersistentConfigurationStorage = true;
// Fixé par la branche default du switch : seule l'implémentation Kubernetes réelle
// démarre le watcher (voir l'enregistrement de KubernetesWatcherWorker plus bas).
var isKubernetesOrchestrator = false;
switch (envOrConfig)
{
    case "Docker":
        serviceCollectionStarter
            .AddHttpClient(DockerService.HttpClientName, client =>
            {
                // Host "factice" requis pour HttpClient, pas utilisé avec le ConnectCallback.
                client.BaseAddress = new Uri("http://docker");
            })
            .ConfigurePrimaryHttpMessageHandler(() =>
            {
                // Chemin par défaut à l'intérieur du conteneur
                var dockerHost = Environment.GetEnvironmentVariable("DOCKER_HOST");
                var udsPath = "/var/run/docker.sock";

                if (!string.IsNullOrWhiteSpace(dockerHost) &&
                    dockerHost.StartsWith("unix://", StringComparison.OrdinalIgnoreCase))
                {
                    udsPath = dockerHost["unix://".Length..]; // on enlève le prefix "unix://"
                }

                return new SocketsHttpHandler
                {
                    ConnectCallback = async (ctx, ct) =>
                    {
                        var ep   = new UnixDomainSocketEndPoint(udsPath);
                        var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

                        try
                        {
                            await sock.ConnectAsync(ep, ct);
                        }
                        catch (SocketException ex)
                        {
                            throw new HttpRequestException(
                                $"Failed to connect to Docker/Podman unix socket '{udsPath}'. " +
                                "Vérifie que le socket est monté dans le conteneur et que les droits sont OK.",
                                ex);
                        }

                        return new NetworkStream(sock, ownsSocket: true);
                    }
                };
            })
            .ConfigureAdditionalHttpMessageHandlers((_, _) => { });

        serviceCollectionStarter.AddSingleton<IKubernetesService, DockerService>();
        serviceCollectionStarter.RemoveAll<IHttpMessageHandlerBuilderFilter>();
        usePersistentConfigurationStorage = false;
        break;

    case "Local":
        serviceCollectionStarter.AddSingleton<IKubernetesService, LocalKubernetesService>();
        usePersistentConfigurationStorage = false;
        break;

    case "Process":
        serviceCollectionStarter.AddHttpClient(ProcessKubernetesService.HttpClientName);
        serviceCollectionStarter.AddSingleton<IKubernetesService, ProcessKubernetesService>();
        usePersistentConfigurationStorage = false;
        break;

    default:
        serviceCollectionStarter.AddSingleton<IKubernetesService, KubernetesService>(sp =>
        {
            bool useKubeConfig = bool.Parse(configurationRoot["UseKubeConfig"] ?? "false");
            return new KubernetesService(sp.GetRequiredService<ILogger<KubernetesService>>(), useKubeConfig,
                slimFaasOptions.KubernetesSkipTlsVerify, slimFaasOptions.BaseSlimDataUrl);
        });
        isKubernetesOrchestrator = true;
        break;
}

// Store métriques Prometheus en mémoire
serviceCollectionStarter.AddSingleton<IMetricsStore, InMemoryMetricsStore>();

// Evaluateur PromQL branché directement sur les séries du store
serviceCollectionStarter.AddSingleton<PromQlMiniEvaluator>(sp =>
{
    var store = sp.GetRequiredService<IMetricsStore>();
    var scrapeIntervalMilliseconds = sp
        .GetRequiredService<IOptions<SlimFaasOptions>>()
        .Value
        .MetricsScraping
        .ScrapeIntervalMilliseconds;
    var instantSelectorLookback = TimeSpan.FromMilliseconds(scrapeIntervalMilliseconds * 3L);
    return new PromQlMiniEvaluator(store, instantSelectorLookback);
});

// Store d’historique de décisions de scaling
serviceCollectionStarter.AddSingleton<IAutoScalerStore, InMemoryAutoScalerStore>();

// AutoScaler (utilisé par ReplicasService)
serviceCollectionStarter.AddSingleton<ExternalMetricsSourceStore>();
serviceCollectionStarter.AddSingleton<ScalingDiagnosticsStore>();
serviceCollectionStarter.AddSingleton<IScalerProvider>(sp => new PrometheusScalerProvider(
    sp.GetRequiredService<PromQlMiniEvaluator>(),
    sp.GetRequiredService<ExternalMetricsSourceStore>(),
    sp.GetRequiredService<IOptions<SlimFaasOptions>>().Value.MetricsScraping.ScrapeIntervalMilliseconds,
    sp.GetRequiredService<ILogger<PrometheusScalerProvider>>()));
serviceCollectionStarter.AddSingleton<AutoScaler>(sp => new AutoScaler(
    sp.GetRequiredService<IScalerProvider>(), sp.GetRequiredService<IAutoScalerStore>(),
    sp.GetRequiredService<ILogger<AutoScaler>>()));
serviceCollectionStarter.AddSingleton<IRequestedMetricsRegistry, RequestedMetricsRegistry>();
serviceCollectionStarter.AddSingleton<IMetricsScrapingGuard, MetricsScrapingGuard>();
serviceCollectionStarter.AddSingleton<IMetricsStore, InMemoryMetricsStore>();

#pragma warning disable ASP0000 // BuildServiceProvider is required here for early initialization
ServiceProvider serviceProviderStarter = serviceCollectionStarter.BuildServiceProvider();
#pragma warning restore ASP0000
IReplicasService replicasService = serviceProviderStarter.GetRequiredService<IReplicasService>();

if (envOrConfig == "Process")
{
    IJobConfiguration initialJobs = serviceProviderStarter.GetRequiredService<IJobConfiguration>();
    if (!await initialJobs.SyncJobsConfigurationAsync())
        throw new InvalidOperationException("Local job configuration is unavailable; the node cannot start safely.");
}

WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseStaticWebAssets();

// Register options
builder.Services.AddSlimFaasOptions(builder.Configuration);

var openTelemetryConfig = builder.Configuration
    .GetSection("OpenTelemetry")
    .Get<OpenTelemetryConfig>() ?? new OpenTelemetryConfig();

builder.Services.AddOpenTelemetry(openTelemetryConfig);

IServiceCollection serviceCollectionSlimFaas = builder.Services;
// Réutilise IMetricsStore / PromQlMiniEvaluator / AutoScaler depuis le starter
serviceCollectionSlimFaas.AddSingleton<IMetricsStore>(sp =>
    serviceProviderStarter.GetRequiredService<IMetricsStore>());

serviceCollectionSlimFaas.AddSingleton<PromQlMiniEvaluator>(sp =>
    serviceProviderStarter.GetRequiredService<PromQlMiniEvaluator>());

serviceCollectionSlimFaas.AddSingleton<IAutoScalerStore>(sp =>
    serviceProviderStarter.GetRequiredService<IAutoScalerStore>());

serviceCollectionSlimFaas.AddSingleton<ScalingDiagnosticsStore>(sp =>
    serviceProviderStarter.GetRequiredService<ScalingDiagnosticsStore>());
serviceCollectionSlimFaas.AddSingleton<AutoScaler>(sp =>
    serviceProviderStarter.GetRequiredService<AutoScaler>());
serviceCollectionSlimFaas.AddSingleton(sp => serviceProviderStarter.GetRequiredService<AdmissionState>());
serviceCollectionSlimFaas.AddHostedService<AdmissionWorker>();
serviceCollectionSlimFaas.AddSingleton<HttpAdmission>();
serviceCollectionSlimFaas.AddHostedService<SlimScheduleJobsWorker>();
serviceCollectionSlimFaas.AddHostedService<SlimJobsWorker>();
serviceCollectionSlimFaas.AddHostedService<SlimJobsConfigurationWorker>();
serviceCollectionSlimFaas.AddHostedService<ScaleReplicasWorker>();

serviceCollectionSlimFaas.AddHostedService<ReplicasSynchronizationWorker>();
serviceCollectionSlimFaas.AddHostedService<HistorySynchronizationWorker>();
serviceCollectionSlimFaas.AddHostedService<MetricsWorker>();
serviceCollectionSlimFaas.AddSingleton<SlimDataBatchMetrics>();
serviceCollectionSlimFaas.AddHostedService<SlimDataDiagnosticsWorker>();
serviceCollectionSlimFaas.AddHostedService<HealthWorker>();
serviceCollectionSlimFaas.AddSingleton<ExternalMetricsSourceStore>(sp =>
    serviceProviderStarter.GetRequiredService<ExternalMetricsSourceStore>());
serviceCollectionSlimFaas.AddSingleton<IScalerProvider>(sp =>
    serviceProviderStarter.GetRequiredService<IScalerProvider>());
serviceCollectionSlimFaas.AddSingleton(sp => serviceProviderStarter.GetRequiredService<FunctionProtocolDiscovery>());
serviceCollectionSlimFaas.AddHostedService<MetricsScrapingWorker>();
serviceCollectionSlimFaas.AddHttpClient();
serviceCollectionSlimFaas.AddSingleton<ISlimFaasQueue, SlimFaasQueue>();
serviceCollectionSlimFaas.AddSingleton<IFileAdmissionService, FileAdmissionService>();
serviceCollectionSlimFaas.AddHostedService<FileAdmissionReconciler>();
if (slimFaasOptions.AdaptiveOffload.Enabled)
{
    serviceCollectionSlimFaas.AddSingleton(sp =>
    {
        var state = sp.GetRequiredService<SlimPersistentState>().SlimDataState;
        var cluster = sp.GetRequiredService<IRaftCluster>();
        return new AdaptiveOffloadPolicy(sp.GetRequiredService<IOptions<SlimFaasOptions>>().Value.AdaptiveOffload,
            function => state.Queue("Queue:" + function).Bytes, () => cluster.Members.Count);
    });
}
if (slimFaasOptions.AsyncAdmission.Enabled)
{
    serviceCollectionSlimFaas.AddSingleton(sp =>
    {
        var state = sp.GetRequiredService<SlimPersistentState>().SlimDataState;
        return new AsyncAdmissionGate(sp.GetRequiredService<IOptions<SlimFaasOptions>>().Value.AsyncAdmission, function =>
        {
            var queue = state.Queue("Queue:" + function);
            return (queue.Count, queue.Bytes);
        }, TimeProvider.System);
    });
    serviceCollectionSlimFaas.AddHostedService<AsyncAdmissionMonitor>();
    if (slimFaasOptions.AsyncAdmission.FilesEnabled)
        serviceCollectionSlimFaas.AddHostedService<AsyncAdmissionStorage>();
}
serviceCollectionSlimFaas.AddSingleton<DeadLetterService>();
serviceCollectionSlimFaas.AddSingleton<IStreamService, StreamService>();
serviceCollectionSlimFaas.AddSingleton(sp => serviceProviderStarter.GetRequiredService<StreamDemandStore>());
serviceCollectionSlimFaas.AddHostedService<StreamDispatcher>();
serviceCollectionSlimFaas.AddSingleton<IDeadLetterService>(sp => sp.GetRequiredService<DeadLetterService>());
serviceCollectionSlimFaas.AddHostedService(sp => sp.GetRequiredService<DeadLetterService>());
serviceCollectionSlimFaas.AddSingleton<DynamicGaugeService>();
serviceCollectionSlimFaas.AddSingleton<ISlimDataStatus, SlimDataStatus>();
serviceCollectionSlimFaas.AddSingleton<IReplicasService>(sp =>
    serviceProviderStarter.GetRequiredService<IReplicasService>());
serviceCollectionSlimFaas.AddSingleton<IMetricsScrapingGuard>(sp =>
    serviceProviderStarter.GetRequiredService<IMetricsScrapingGuard>());
serviceCollectionSlimFaas.AddSingleton<IRequestedMetricsRegistry>(sp =>
    serviceProviderStarter.GetRequiredService<IRequestedMetricsRegistry>());
serviceCollectionSlimFaas.AddSingleton<IMetricsStore>(sp =>
    serviceProviderStarter.GetRequiredService<IMetricsStore>());
serviceCollectionSlimFaas.AddSingleton<ISlimFaasPorts, SlimFaasPorts>(sp =>
    (SlimFaasPorts)serviceProviderStarter.GetService<ISlimFaasPorts>()!);
serviceCollectionSlimFaas.AddSingleton<HistoryHttpDatabaseService>();
serviceCollectionSlimFaas.AddSingleton<HistoryHttpMemoryService, HistoryHttpMemoryService>(sp =>
    serviceProviderStarter.GetService<HistoryHttpMemoryService>()!);
serviceCollectionSlimFaas.AddSingleton<IKubernetesService>(sp =>
    serviceProviderStarter.GetService<IKubernetesService>()!);
// Signaux de changement alimentés par les watch Kubernetes. Instance unique créée ici
// pour que WatchEnabled soit fixé avant le démarrage des workers. Le gating reprend
// la décision du switch d'orchestrateur (pas de liste à maintenir en miroir) ; si le
// watcher ne démarre jamais malgré tout, la dette de connexion des signaux maintient
// les workers sur leur cadence historique.
var kubernetesWatchSignals = new SlimFaas.Kubernetes.Watch.KubernetesWatchSignals();
if (isKubernetesOrchestrator && slimFaasOptions.KubernetesWatch.Enabled)
{
    kubernetesWatchSignals.WatchEnabled = true;
    serviceCollectionSlimFaas.AddHostedService<SlimFaas.Kubernetes.Watch.KubernetesWatcherWorker>();
}
serviceCollectionSlimFaas.AddSingleton(kubernetesWatchSignals);
serviceCollectionSlimFaas.AddSingleton<INamespaceProvider>(sp =>
    serviceProviderStarter.GetRequiredService<INamespaceProvider>());
serviceCollectionSlimFaas.AddSingleton<IJobService, JobService>();
serviceCollectionSlimFaas.AddSingleton<IJobQueue, JobQueue>();
serviceCollectionSlimFaas.AddSingleton<IJobConfiguration>(sp =>
    serviceProviderStarter.GetService<IJobConfiguration>()!);
serviceCollectionSlimFaas.AddSingleton<IScheduleJobService, ScheduleJobService>();
serviceCollectionSlimFaas.AddSingleton<IFunctionAccessPolicy, DefaultFunctionAccessPolicy>();
serviceCollectionSlimFaas.AddMemoryCache();
serviceCollectionSlimFaas.AddSingleton<FunctionStatusCache>();
serviceCollectionSlimFaas.AddSingleton<IStatusStreamSnapshotCache, StatusStreamSnapshotCache>();
serviceCollectionSlimFaas.AddSingleton<StatusLeader>();
serviceCollectionSlimFaas.AddSingleton<ScalingSimulationService>();
serviceCollectionSlimFaas.AddSingleton<ScalingLeaderClient>();
serviceCollectionSlimFaas.AddSingleton<IScalingLeaderClient>(sp => sp.GetRequiredService<ScalingLeaderClient>());
serviceCollectionSlimFaas.AddHttpClient(AdmissionWorker.ClientName)
    .ConfigurePrimaryHttpMessageHandler(static () => AdmissionWorker.CreateHandler());
serviceCollectionSlimFaas.AddHttpClient(ScalingLeaderClient.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
serviceCollectionSlimFaas.AddHttpClient("ActivitySync")
    .ConfigurePrimaryHttpMessageHandler(() => InternalHttpClientHandler.CreateForClusterPeers(allowUnsecureSsl: false));
serviceCollectionSlimFaas.AddSingleton<IInstanceLogProvider>(sp =>
{
    var orchestrator = sp.GetRequiredService<IKubernetesService>();
    return orchestrator switch
    {
        IInstanceLogProvider local => local,
        KubernetesService kube => new KubernetesInstanceLogs(kube.LogClient, sp.GetRequiredService<IReplicasService>(),
            sp.GetRequiredService<IJobService>(), sp.GetRequiredService<INamespaceProvider>()),
        DockerService docker => new DockerInstanceLogs(docker, sp.GetRequiredService<IReplicasService>(), sp.GetRequiredService<IJobService>()),
        _ => new UnavailableInstanceLogs()
    };
});
serviceCollectionSlimFaas.AddSingleton<LogStreamHub>();
serviceCollectionSlimFaas.AddSingleton<DataStatusSnapshotCache>();
serviceCollectionSlimFaas.AddSingleton<WakeUpGate>();
serviceCollectionSlimFaas.AddSingleton(sp => serviceProviderStarter.GetRequiredService<NetworkActivityTracker>());
if (slimFaasOptions.EnableFront)
{
    serviceCollectionSlimFaas.AddHostedService<SlimFaas.Workers.NetworkActivitySyncWorker>();
}

// --- WebSocket virtual clients ---
serviceCollectionSlimFaas.AddSingleton<WebSocketConnectionRegistry>();
serviceCollectionSlimFaas.AddSingleton<WebSocketClusterDirectory>();
serviceCollectionSlimFaas.AddSingleton<IWebSocketClusterDirectory>(sp => sp.GetRequiredService<WebSocketClusterDirectory>());
serviceCollectionSlimFaas.AddHostedService(sp => sp.GetRequiredService<WebSocketClusterDirectory>());
serviceCollectionSlimFaas.AddSingleton<IWebSocketFunctionRepository, WebSocketFunctionRepository>();
serviceCollectionSlimFaas.AddSingleton<WebSocketSendClient>();
serviceCollectionSlimFaas.AddSingleton<IWebSocketSendClient, ClusterWebSocketSendClient>();
serviceCollectionSlimFaas.AddSingleton<WebSocketPeerAuthorization>();
serviceCollectionSlimFaas.AddHttpClient(ClusterWebSocketSendClient.HttpClientName)
    .ConfigureHttpClient(client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() =>
    {
        var handler = InternalHttpClientHandler.CreateForClusterPeers(slimFaasOptions.AllowUnsecureSsl);
        handler.AllowAutoRedirect = false;
        return handler;
    });
serviceCollectionSlimFaas.AddHostedService<WebSocketQueuesWorker>();

builder.Services
    .AddOptions<DataOptions>()
    .BindConfiguration(DataOptions.SectionName)
    .Validate(o => o.DefaultVisibility is FunctionVisibility.Public or FunctionVisibility.Private,
        "Data:DefaultVisibility must be Public or Private.");

builder.Services.AddCpuRateLimiting(builder.Configuration);

serviceCollectionSlimFaas.AddCors();

string publicEndPoint = string.Empty;
string podDataDirectoryPersistantStorage = string.Empty;

var namespaceProvider = serviceProviderStarter.GetRequiredService<INamespaceProvider>();
string namespace_ = namespaceProvider.CurrentNamespace;
startupLogger.LogUsingNamespace(namespace_);

await replicasService.SyncDeploymentsAsync(namespace_);
string hostname = Environment.GetEnvironmentVariable("HOSTNAME") ?? Dns.GetHostName();
startupLogger.LogCurrentHostname(hostname);
while (replicasService.Deployments.SlimFaas.Pods.Any(p => p.Name.Contains(hostname, StringComparison.Ordinal)) == false)
{
    foreach (PodInformation podInformation in replicasService.Deployments.SlimFaas.Pods)
    {
        startupLogger.LogCurrentSlimFaasPod(podInformation.Name, podInformation.Ip, podInformation.Started);
    }
    startupLogger.LogWaitingCurrentPodToBeReady();
    await Task.Delay(1000);
    await replicasService.SyncDeploymentsAsync(namespace_);
}

if (replicasService.Deployments.SlimFaas.Pods.Count == 1)
{
    slimDataAllowColdStart = true;
    startupLogger.LogStartingSlimFaasColdstart(slimDataAllowColdStart);
}

while (!slimDataAllowColdStart &&
       replicasService.Deployments.SlimFaas.Pods.Count(p => !string.IsNullOrEmpty(p.Ip)) < 2)
{
    startupLogger.LogWaitingForAtLeast2Pods();
    await Task.Delay(1000);
    await replicasService.SyncDeploymentsAsync(namespace_);
}

var slimFaasPods = replicasService.Deployments.SlimFaas.Pods;

foreach (PodInformation podInformation in slimFaasPods
             .Where(p => !string.IsNullOrEmpty(p.Ip) && p.Started == true))
{
    try
    {
        string slimDataEndpoint = SlimDataEndpoint.Get(podInformation, slimFaasOptions.BaseSlimDataUrl, namespace_);
        bool isCurrentPod = podInformation.Name.Contains(hostname, StringComparison.Ordinal);
        // In-memory cluster configuration (Local and Process) must receive
        // the complete topology, including the current member.
        if (!isCurrentPod || envOrConfig is "Local" or "Process")
        {
            startupLogger.LogAddingNode(slimDataEndpoint, hostname, podInformation.Name);
            Startup.AddClusterMemberBeforeStart(slimDataEndpoint);
        }
    }
    catch (Exception ex)
    {
        startupLogger.LogErrorAddingNode(ex);
    }
}

PodInformation currentPod = slimFaasPods.First(p => p.Name.Contains(hostname, StringComparison.Ordinal));
startupLogger.LogStartingNode(currentPod.Name);
podDataDirectoryPersistantStorage = Path.Combine(slimDataDirectory, currentPod.Name);
if (!Directory.Exists(podDataDirectoryPersistantStorage))
{
    Directory.CreateDirectory(podDataDirectoryPersistantStorage);
}
else
{
    switch (envOrConfig)
    {
        case "Docker":
            Directory.Delete(podDataDirectoryPersistantStorage, true);
            Directory.CreateDirectory(podDataDirectoryPersistantStorage);
            break;
    }
}

publicEndPoint = SlimDataEndpoint.Get(currentPod, slimFaasOptions.BaseSlimDataUrl, namespace_);
startupLogger.LogNodeStarted(currentPod.Name, publicEndPoint);



// -------------------------------------------------------------
// Détermination du mode coldStart en fonction de l'état sur disque
// et du rang du pod (StatefulSet : slimfaas-0, slimfaas-1, ...)
// -------------------------------------------------------------
bool hasExistingState =
    !string.IsNullOrEmpty(podDataDirectoryPersistantStorage) &&
    Directory.EnumerateFileSystemEntries(podDataDirectoryPersistantStorage).Any();

// Avec un StatefulSet, le premier pod est typiquement ...-0
bool isFirstPod = hostname.EndsWith("-0", StringComparison.OrdinalIgnoreCase);

startupLogger.LogSlimDataStateDirHasExistingStateIsFirstPodSlimDataAllowColdStart(podDataDirectoryPersistantStorage, hasExistingState, isFirstPod, slimDataAllowColdStart);

// Règle :
// - Si on a déjà un état sur disque -> on ne fait PAS de cold start.
// - Si répertoire vide -> seul le premier pod (…-0) peut booter le cluster
//   et seulement si slimDataAllowColdStart = true (config globale).
string coldStart = (!hasExistingState && isFirstPod && slimDataAllowColdStart) ? "true" : "false";
if (envOrConfig == "Docker")
{
	coldStart = "true";
}

Dictionary<string, string> slimDataDefaultConfiguration = new()
{
    { "partitioning", "false" },
    { "lowerElectionTimeout", "1500" },
    { "upperElectionTimeout", "3000" },
    { "requestTimeout", "00:00:02.5000000" },
    { "rpcTimeout", "00:00:01.0000000" },
    { "warmupRounds", slimDataOptions.WarmupRounds.ToString(CultureInfo.InvariantCulture) },
    { "publicEndPoint", publicEndPoint },
    { "coldStart", coldStart },
    { "requestJournal:memoryLimit", "10" },
    { "requestJournal:expiration", "00:00:15" },
    { "heartbeatThreshold", "0.25" }
};


var allowUnsecureSSL = slimFaasOptions.AllowUnsecureSsl;

serviceCollectionSlimFaas.AddHostedService<SlimDataMembershipReconciliationWorker>();
serviceCollectionSlimFaas.AddHostedService<ScheduleJobBackupWorker>();
serviceCollectionSlimFaas.AddSingleton<IDatabaseService, SlimDataService>();
serviceCollectionSlimFaas.AddSingleton<IWakeUpFunction, WakeUpFunction>();
serviceCollectionSlimFaas.AddHttpClient(SlimDataService.HttpClientName)
    .PreferSlimDataHttp2()
    .ConfigurePrimaryHttpMessageHandler(() =>
        InternalHttpClientHandler.CreateForSlimData(allowUnsecureSSL));
// Export metrics from all HTTP clients registered in services
builder.Services.UseHttpClientMetrics(BoundedHttpClientMetrics.Create());

serviceCollectionSlimFaas.AddSingleton<IMasterService, MasterSlimDataService>();

serviceCollectionSlimFaas.AddHttpClient(SendClient.HttpClientName)
    .ConfigureHttpClient(client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(sp => new FunctionHttpHandler(allowUnsecureSSL,
        sp.GetRequiredService<FunctionProtocolDiscovery>()));
serviceCollectionSlimFaas.AddSingleton<ISendClient>(sp => new SendClient(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient(SendClient.HttpClientName),
    sp.GetRequiredService<ILogger<SendClient>>(),
    sp.GetRequiredService<IOptions<SlimFaasOptions>>(),
    sp.GetRequiredService<INamespaceProvider>(),
    sp.GetRequiredService<NetworkActivityTracker>()));

if (!string.IsNullOrEmpty(podDataDirectoryPersistantStorage))
{
    builder.Configuration[$"{SlimDataOptions.SectionName}:Directory"] = slimDataDirectory;
    builder.Configuration[SlimPersistentState.LogLocation] = podDataDirectoryPersistantStorage;
	builder.Configuration[SlimPersistentState.UsePersistentConfigurationStorage] = usePersistentConfigurationStorage.ToString();
} else {
	builder.Configuration[SlimPersistentState.UsePersistentConfigurationStorage] = false.ToString();
}

Startup startup = new(builder.Configuration);

foreach (KeyValuePair<string,string> keyValuePair in slimDataDefaultConfiguration)
{
    if (!slimDataConfiguration.ContainsKey(keyValuePair.Key))
    {
        slimDataConfiguration.Add(keyValuePair.Key, keyValuePair.Value);
    }
}
foreach (KeyValuePair<string,string> keyValuePair in slimDataConfiguration)
{
    startupLogger.LogSlimDataConfiguration(keyValuePair.Key, keyValuePair.Value);
}

builder.Configuration["publicEndPoint"] = slimDataConfiguration["publicEndPoint"];
startup.ConfigureServices(serviceCollectionSlimFaas);

serviceCollectionSlimFaas.AddSingleton<SlimDataExpirationCleaner>();
serviceCollectionSlimFaas.AddHostedService(sp =>
    new SlimDataExpirationCleanupWorker(
        sp.GetRequiredService<SlimDataExpirationCleaner>(),
        sp.GetRequiredService<ILogger<SlimDataExpirationCleanupWorker>>(),
        interval: TimeSpan.FromSeconds(30)));


builder.Configuration.AddInMemoryCollection(slimDataConfiguration!);
builder.Host.JoinCluster();

// Hosted services stop in reverse order. Drain delivery outcomes and releases
// while the ordered publisher and Raft transport are still available.
serviceCollectionSlimFaas.AddHostedService(sp => sp.GetRequiredService<HttpAdmission>());
serviceCollectionSlimFaas.AddHostedService<SlimQueuesWorker>();

Uri uri = new(publicEndPoint);
var slimfaasPorts = serviceProviderStarter.GetRequiredService<ISlimFaasPorts>();
var functionListeners = FunctionListeners.Create(slimFaasOptions, slimfaasPorts.Ports, uri.Port);

ApplicationHttpListeners.Validate(slimFaasOptions, slimfaasPorts.Ports, uri.Port);
if (slimFaasOptions.HttpsPorts.Length != 0)
    builder.WebHost.UseKestrelHttpsConfiguration();

var maxRequestBodySize = builder.Configuration.GetValue<long?>("Kestrel:Limits:MaxRequestBodySize")
                         ?? 524_288_000L;

builder.Services.Configure<FormOptions>(o =>
{
    o.MultipartBodyLengthLimit = maxRequestBodySize;
});
builder.WebHost.ConfigureKestrel((context, serverOptions) =>
{
    serverOptions.Configure(context.Configuration.GetSection("Kestrel"));
    serverOptions.Limits.MaxRequestBodySize = maxRequestBodySize;
    SlimDataListener.Listen(serverOptions, uri.Port);

    startupLogger.LogInitializingSlimfaasPorts();
    foreach (int slimFaasPort in slimfaasPorts.Ports.Where(p => p != uri.Port))
    {
        startupLogger.LogSlimfaasListeningOnPort(slimFaasPort);
        serverOptions.ListenAnyIP(slimFaasPort, listenOptions =>
        {
            ApplicationHttpListeners.Configure(listenOptions,
                slimFaasOptions.H2cPorts.Contains(slimFaasPort), slimFaasOptions.HttpsPorts.Contains(slimFaasPort));
            listenOptions.KestrelServerOptions.Limits.MaxRequestBodySize = maxRequestBodySize;
        });
    }

    // Port WebSocket dédié
    int wsPort = slimFaasOptions.WebSocketPort;
    if (wsPort > 0 && !slimfaasPorts.Ports.Contains(wsPort) && wsPort != uri.Port)
    {
        startupLogger.LogSlimFaasWebSocketListeningOnPort(wsPort);
        serverOptions.ListenAnyIP(wsPort, listenOptions =>
        {
            listenOptions.Protocols = HttpProtocols.Http1;
            listenOptions.KestrelServerOptions.Limits.MaxRequestBodySize = maxRequestBodySize;
        });
    }
});

// AOT-friendly JSON (source generators)
builder.Services.ConfigureHttpJsonOptions(opt =>
{
    var serializerOptionsTypeInfoResolverChain = opt.SerializerOptions.TypeInfoResolverChain;
    serializerOptionsTypeInfoResolverChain.Insert(0, AppJsonContext.Default);
    serializerOptionsTypeInfoResolverChain.Insert(1, DataFileRoutesJsonContext.Default);
    serializerOptionsTypeInfoResolverChain.Insert(2, DataSetFileRoutesRoutesJsonContext.Default);
    serializerOptionsTypeInfoResolverChain.Insert(3, DataHashsetFileRoutesJsonContext.Default);
    // Note: WebSocketSerializerContext is used directly via .Default in WebSocket code,
    // not via the HTTP pipeline, so it must NOT be added here to avoid hintName conflicts.
});

WebApplication app = builder.Build();
app.Use((context, next) =>
{
    if (context.Connection.LocalPort == uri.Port)
        ApplicationHttpMetrics.SlimDataRequest(context.Request);
    else if (slimfaasPorts.Ports.Contains(context.Connection.LocalPort))
        ApplicationHttpMetrics.Request(context.Request.Protocol);
    return next(context);
});
if (functionListeners is not null)
    app.Use(functionListeners.RouteAsync);

// DotNext requires snapshot restoration before any service constructs the Raft WAL.
await app.Services.GetRequiredService<SlimPersistentState>().RestoreAsync();
app.Services.GetRequiredService<HistoryHttpMemoryService>().ReadApplied =
    app.Services.GetRequiredService<DotNext.ISupplier<SlimDataPayload>>().Invoke;

// X-Forwarded-For is ignored unless the operator declares the proxies allowed to set it.
// Must run first so that every later caller classification sees the real client address.
ForwardedHeadersOptions? forwardedHeadersOptions = TrustedProxies.CreateForwardedHeadersOptions(slimFaasOptions.TrustedProxies);
if (forwardedHeadersOptions is not null)
{
    if (startupLogger.IsEnabled(LogLevel.Information))
    {
        startupLogger.LogTrustedProxiesConfigured(string.Join(", ", slimFaasOptions.TrustedProxies));
    }
    app.UseForwardedHeaders(forwardedHeadersOptions);
}

app.UseCors(builder =>
{
    string slimFaasCorsAllowOrigin = slimFaasOptions.CorsAllowOrigin;
    if (slimFaasCorsAllowOrigin == "*")
    {
        startupLogger.LogCORSAllowingAllOrigins();
        builder
            .AllowAnyOrigin()
            .AllowAnyMethod()
            .AllowAnyHeader();
    }
    else
    {
        builder
            .WithOrigins(slimFaasCorsAllowOrigin.Split(','))
            .AllowAnyMethod()
            .AllowAnyHeader();
    }
});

// --- WebSocket middleware (must be before routing) ---
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(30),
});

// --- Serve static dashboard UI from wwwroot ---
app.UseDefaultFiles();
app.UseStaticFiles();

// --- WebSocket endpoint (port dédié uniquement) ---
app.MapWebSocketEndpoints();
app.MapWebSocketPeerEndpoints();

app.MapDataHashsetRoutes();
app.MapDataSetRoutes();
app.MapDataFileRoutes();
app.MapDeadLetterEndpoints();
app.MapStreamEndpoints();
app.MapDebugRoutes();
app.MapScalingEndpoints();
AdmissionWorker.Map(app);

// Map SlimFaas endpoints (remplace SlimProxyMiddleware)
app.MapSlimFaasEndpoints();

List<int> excludedPorts = [];

if (!string.IsNullOrEmpty(publicEndPoint))
{
    try
    {
        Uri slimDataUri = new(publicEndPoint);
        int slimDataPort = slimDataUri.Port;
        excludedPorts.Add(slimDataPort);
        startupLogger.LogSlimDataPortWillBeExcludedFrom(slimDataPort);
    }
    catch (Exception ex)
    {
        startupLogger.LogFailedToExtractSlimDataPortFrom(ex, publicEndPoint);
    }
}

app.UseCpuRateLimiting(excludedPorts.ToArray());

app.Use(SlimDataCapacityErrorHandler.InvokeAsync);

app.Use(async (context, next) =>
{
    if (!HostPort.IsSamePort(context.Connection.LocalPort, context.Request.Host.Port ?? 0, slimfaasPorts.Ports))
    {
        await next.Invoke();
        return;
    }

    if (slimFaasOptions.AsyncAdmission.Enabled && context.Request.Path == "/metrics")
        context.RequestServices.GetRequiredService<AsyncAdmissionGate>().PublishAge();

    if (context.Request.Path == "/health")
    {
        await context.Response.WriteAsync("OK");
    }
    else if (context.Request.Path == "/ready")
    {
        var cluster = context.RequestServices.GetService<IRaftCluster>();
        var persistentState = context.RequestServices.GetService<SlimPersistentState>();
        var protocolCompatibility = context.RequestServices.GetService<ISlimDataProtocolCompatibility>();
        // 200 si le nœud a terminé son warmup/rattrapage et utilise le protocole du leader.
        var isReady = SlimDataReadiness.IsReady(cluster, persistentState, protocolCompatibility) &&
            (!slimFaasOptions.AsyncAdmission.Enabled || context.RequestServices.GetRequiredService<AsyncAdmissionGate>().Started);
        if (isReady)
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            await context.Response.WriteAsync("READY");
        }
        else
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsync("NOT_READY");
        }
        return;
    }
    else
    {
        await next.Invoke();
    }
});

app.UseRouting();
app.UseHttpMetrics(options =>
{
    // This will preserve only the first digit of the status code.
    // For example: 200, 201, 203 -> 2xx
    options.ReduceStatusCodeCardinality();
});
app.UseMetricServer();
// SlimData registers its own routes and Raft protocol middleware on this listener.
app.MapWhen(context => context.Connection.LocalPort == uri.Port, startup.Configure);
app.UseEndpoints(static _ => { });

app.Run(async context =>
{
    context.Response.StatusCode = 404;
    await context.Response.WriteAsync("404");
});

await app.RunAsync();
await serviceProviderStarter.DisposeAsync();

public partial class Program;

#pragma warning restore CA2252
