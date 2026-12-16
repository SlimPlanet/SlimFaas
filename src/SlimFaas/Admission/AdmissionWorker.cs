using System.Text.Json;
using DotNext;
using DotNext.Net.Cluster.Consensus.Raft;
using Microsoft.Extensions.Options;
using SlimData;
using SlimData.Commands;
using SlimFaas.Endpoints;
using SlimFaas.Kubernetes;
using SlimFaas.Options;
using SlimFaas.Scaling;

namespace SlimFaas;

internal sealed class AdmissionWorker(AdmissionState state, IReplicasService replicas, IRaftCluster cluster,
    IMasterService master, IDatabaseService db, ISupplier<SlimDataPayload> data, StatusLeader leader,
    NetworkActivityTracker activity, IHttpClientFactory clients, IOptions<SlimFaasOptions> options,
    INamespaceProvider ns, HistoryHttpMemoryService history, ILogger<AdmissionWorker> logger) : BackgroundService
{
    internal const string ClientName = "AdmissionPeer";

    internal static HttpMessageHandler CreateHandler(TimeSpan? poolLifetime = null)
    {
        var sockets = InternalHttpClientHandler.CreateForClusterPeers(allowUnsecureSsl: false);
        if (poolLifetime is { } lifetime) sockets.PooledConnectionLifetime = lifetime;
        sockets.AllowAutoRedirect = false;
        sockets.UseCookies = false;
        return new H2cNegotiationHandler(new H2cProtocolCache()) { InnerHandler = sockets };
    }

    internal static async Task<byte[]> PostAsync(HttpClient client, Uri endpoint, byte[] body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, "/internal/admission"))
        {
            Version = System.Net.HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Content = new ByteArrayContent(body)
        };
        request.Content.Headers.ContentType = new("application/json");
        using var response = await client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(token);
    }

    private readonly AdmissionReporter _reporter = new();
    private readonly AdmissionPeerRoute _route = new(state.Clock);
    private long _term;
    private long? _leaderSince;
    private DeploymentsInformations? _inventory;
    private HashSet<string>? _budgets;

    internal static void Map(IEndpointRouteBuilder app) =>
        app.MapPost("/internal/admission", ExchangeAsync).AddEndpointFilter<HostPortEndpointFilter>();

    private static async Task<IResult> ExchangeAsync(HttpContext context, IReplicasService replicas, IMasterService master,
        IRaftCluster cluster, AdmissionState state)
    {
        if (!ScalingEndpoints.IsPeerRequest(context, replicas)) return Results.NotFound();
        if (!master.IsMaster) return Results.StatusCode(503);
        if (context.Request.ContentLength is null or > 262144) return Results.BadRequest();
        var report = await context.Request.ReadFromJsonAsync(AdmissionJson.Default.AdmissionReport, context.RequestAborted);
        if (report?.Demand is null || report.Demand.Count > AdmissionReport.Limit || !replicas.Deployments.SlimFaas.Pods.Any(
                p => p.Name == report.Node && p.Uid == report.GatewayUid) ||
            report.Demand.Values.Any(v => v is null || v.Waiting < 0 || v.Executing < 0 || v.RecentTicks < 0))
            return Results.BadRequest();
        return Results.Json(state.Exchange(report, cluster.AuditTrail.Term), AdmissionJson.Default.AdmissionSnapshot);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            int delay = 500;
            try
            {
                var snapshot = replicas.Deployments;
                long term = cluster.AuditTrail.Term;
                if (_term != term)
                {
                    _reporter.Reset();
                    _term = term;
                    _leaderSince = null;
                    _inventory = null;
                    _budgets = null;
                }
                bool enabled = snapshot.Functions.Any(f => f.Admission?.SelectPod == true);
                if (enabled) state.Retain(snapshot, term, activity.NodeId);
                bool leaderNow = master.IsMaster;
                if (!leaderNow)
                {
                    _leaderSince = null;
                    _inventory = null;
                    _budgets = null;
                }
                if (leaderNow)
                {
                    // A previous leader's grant time and this node's inventory
                    // time may use skewed clocks. Fence both retirement paths
                    // using this node's first observation of leadership.
                    _leaderSince ??= state.Clock.GetUtcNow().Ticks;
                    if (enabled) delay = 50;
                    // Committed reservations outlive the annotation, even on the last strict function.
                    var payload = data.Invoke();
                    if (snapshot.PresentReplicaIds is not null && !ReferenceEquals(snapshot, _inventory))
                    {
                        // Discover retained names once per leadership, then only follow
                        // existing budgets and new strict deployments.
                        _budgets ??= BudgetNames(payload);
                        foreach (var mutation in RemovedDeployments(snapshot, payload, term, _budgets, _leaderSince.Value))
                        {
                            if (!master.IsMaster || term != cluster.AuditTrail.Term) break;
                            await db.ExecuteHttpAdmissionAsync(mutation).WaitAsync(stoppingToken);
                            state.Changed.Pulse();
                        }
                        if (master.IsMaster && term == cluster.AuditTrail.Term) _inventory = snapshot;
                    }
                    foreach (var f in snapshot.Functions)
                    {
                        var current = CurrentBudget(state, payload, f.Deployment);
                        if (current is not null || f.Admission?.Strict == true)
                        {
                            _budgets?.Add(f.Deployment);
                            await ConfigureAsync(snapshot, f, current, term, stoppingToken);
                        }
                    }
                }
                else if (enabled)
                {
                    delay = await SynchronizeAsync(snapshot, term, stoppingToken);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _reporter.Reset();
                logger.LogAdmissionSyncFailed(ex);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(delay), state.Clock, stoppingToken);
        }
    }

    private async Task<int> SynchronizeAsync(DeploymentsInformations snapshot, long term, CancellationToken token)
    {
        var peers = snapshot.SlimFaas.Pods;
        var name = leader.FindLeader(peers);
        var pod = peers.FirstOrDefault(p => p.Name == name);
        if (pod is null || _route.Resolve(pod, options.Value, ns.CurrentNamespace) is not { } endpoint) return 250;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(1000);
        using var client = clients.CreateClient(ClientName);
        var self = peers.FirstOrDefault(p => p.Name == activity.NodeId);
        var report = _reporter.Next(state, history, activity.NodeId, term, self?.Uid);
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(report, AdmissionJson.Default.AdmissionReport);
        AdmissionTelemetry.PeerRequests.Add(1);
        AdmissionTelemetry.PeerBytes.Add(body.Length);
        var bytes = await _route.PostAsync(client, endpoint, body, timeout.Token);
        AdmissionTelemetry.PeerBytes.Add(bytes.Length);
        var result = JsonSerializer.Deserialize(bytes, AdmissionJson.Default.AdmissionSnapshot);
        if (result?.Term != term || term != cluster.AuditTrail.Term || result.Ack != report.Sequence ||
            result.Samples.Length > AdmissionReport.Limit || result.Cursor < report.Cursor)
        {
            _reporter.Reset();
            return 250;
        }
        foreach (var sample in result.Samples)
            if (sample.Term == term) state.Publish(sample);
        return _reporter.Accept(report, result);
    }

    internal static HttpBudget? CurrentBudget(AdmissionState state, SlimDataPayload payload, string function) =>
        payload.KeyValues.ContainsKey(HttpAdmissionStore.Prefix + function)
            ? state.Load(function).ReadBudget(payload, function)?.Budget : null;

    internal static HashSet<string> BudgetNames(SlimDataPayload payload) =>
        payload.KeyValues.Keys.Where(key => key.StartsWith(HttpAdmissionStore.Prefix, StringComparison.Ordinal))
            .Select(key => key[HttpAdmissionStore.Prefix.Length..]).ToHashSet(StringComparer.Ordinal);

    internal static IEnumerable<HttpAdmissionMutation> RemovedDeployments(DeploymentsInformations snapshot,
        SlimDataPayload payload, long term, HashSet<string> budgets, long leaderSince = 0)
    {
        if (snapshot.ObservedAtTicks <= 0 || snapshot.PresentReplicaIds is not { } inventory) yield break;
        budgets.RemoveWhere(name => !payload.KeyValues.ContainsKey(HttpAdmissionStore.Prefix + name));
        if (budgets.Count == 0) yield break;
        var functions = snapshot.Functions.Select(f => f.Deployment).ToHashSet(StringComparer.Ordinal);
        foreach (string name in budgets)
        {
            if (functions.Contains(name) || HttpAdmissionStore.Read(payload, name) is not { } budget) continue;
            var retired = budget.Slots.Where(s => snapshot.ObservedAtTicks > leaderSince &&
                    s.Predates(snapshot.ObservedAtTicks, budget.LastGrantTicks))
                .Select(s => s.Incarnation).Distinct().Where(id => !inventory.Contains(id)).ToArray();
            if (budget.Maximum == 0 && budget.Pods.Length == 0 && retired.Length == 0) continue;
            yield return new()
            {
                Action = HttpAdmissionAction.Configure, Function = name, Term = term,
                Revision = budget.Revision + 1, Retired = retired, ValidUntilTicks = snapshot.ObservedAtTicks
            };
        }
    }

    private async Task ConfigureAsync(DeploymentsInformations snapshot, DeploymentInformation f,
        HttpBudget? current, long term, CancellationToken token)
    {
        var command = Configuration(state, snapshot, f, current, term, _leaderSince!.Value);
        if (command is null || !master.IsMaster || term != cluster.AuditTrail.Term) return;
        await db.ExecuteHttpAdmissionAsync(command).WaitAsync(token);
        state.Changed.Pulse();
    }

    internal static HttpAdmissionMutation? Configuration(AdmissionState state, DeploymentsInformations snapshot,
        DeploymentInformation f, HttpBudget? current, long term, long leaderSince = 0)
    {
        bool strict = f.Admission?.Strict == true;
        if (!strict && current is null) return null;
        int maximum = strict ? f.NumberParallelRequest : 0;
        PodBudget[] pods = !strict ? [] : f.Pods.Where(AdmissionState.Ready).Select(p =>
        {
            int sync = state.Limit(f, p, false, out var syncSample);
            int queued = state.Limit(f, p, true, out var queueSample);
            if (syncSample is not null && syncSample.Term != term) sync = 0;
            if (queueSample is not null && queueSample.Term != term) queued = 0;
            return new PodBudget(Proxy.RoutingTarget(p), AdmissionState.Identity(p), Math.Max(sync, queued),
                sync > 0, queued > 0);
        }).OrderBy(p => p.Incarnation, StringComparer.Ordinal).ToArray();
        bool batched = f.Admission?.Sync.Mode == AdmissionMode.StrictBatched;
        var retired = current?.Slots.Where(s => snapshot.ObservedAtTicks > leaderSince &&
                s.Predates(snapshot.ObservedAtTicks, current.LastGrantTicks))
            .Select(s => s.Incarnation).Distinct().Where(id =>
            snapshot.PresentReplicaIds is { } ids ? !ids.Contains(id) :
            f.Pods.All(p => AdmissionState.Identity(p) != id || p.AppFailureReason == "ProcessExited")).ToArray() ?? [];
        if (current?.Term == term && current.Pods.SequenceEqual(pods) && current.Maximum == maximum &&
            current.Batched == batched && retired.Length == 0 &&
            !(batched && state.Clock.GetUtcNow().Ticks - current.LastGrantTicks >= TimeSpan.TicksPerSecond &&
              current.Slots.Any(s => s.Id.Length == 0))) return null;
        return new()
        {
            Function = f.Deployment, Action = HttpAdmissionAction.Configure, Term = term,
            Revision = (current?.Revision ?? 0) + 1, Pods = pods, Maximum = maximum,
            Batched = batched, Retired = retired, ValidUntilTicks = snapshot.ObservedAtTicks
        };
    }
}
