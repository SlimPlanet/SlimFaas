using System.Net.Http.Json;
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
    INamespaceProvider ns, ILogger<AdmissionWorker> logger) : BackgroundService
{
    private long _cursor;
    private long _term;

    internal static void Map(IEndpointRouteBuilder app) =>
        app.MapPost("/internal/admission", ExchangeAsync).AddEndpointFilter<HostPortEndpointFilter>();

    private static async Task<IResult> ExchangeAsync(HttpContext context, IReplicasService replicas, IMasterService master,
        IRaftCluster cluster, AdmissionState state)
    {
        if (!ScalingEndpoints.IsPeerRequest(context, replicas)) return Results.NotFound();
        if (!master.IsMaster) return Results.StatusCode(503);
        if (context.Request.ContentLength is null or > 262144) return Results.BadRequest();
        var report = await context.Request.ReadFromJsonAsync(AdmissionJson.Default.AdmissionReport, context.RequestAborted);
        if (report?.Demand is null || !replicas.Deployments.SlimFaas.Pods.Any(p => p.Name == report.Node) ||
            report.Demand.Values.Any(v => v is null || v.Waiting < 0 || v.Executing < 0))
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
                    _cursor = 0;
                    _term = term;
                }
                bool enabled = snapshot.Functions.Any(f => f.Admission?.SelectPod == true);
                if (enabled)
                {
                    state.Retain(snapshot, term);
                    if (master.IsMaster)
                    {
                        delay = 50;
                        foreach (var f in snapshot.Functions)
                            if (f.Admission?.Strict == true) await ConfigureAsync(snapshot, f, term, stoppingToken);
                    }
                    else
                    {
                        delay = 100;
                        await SynchronizeAsync(snapshot, term, stoppingToken);
                    }
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _cursor = 0;
                logger.LogAdmissionSyncFailed(ex);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(delay), state.Clock, stoppingToken);
        }
    }

    private async Task SynchronizeAsync(DeploymentsInformations snapshot, long term, CancellationToken token)
    {
        var peers = snapshot.SlimFaas.Pods;
        var name = leader.FindLeader(peers);
        var pod = peers.FirstOrDefault(p => p.Name == name);
        if (pod is null || SlimFaasPeerEndpoint.Resolve(pod, options.Value, ns.CurrentNamespace) is not { } endpoint) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(1000);
        using var client = clients.CreateClient(ScalingLeaderClient.HttpClientName);
        using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(
            state.Report(activity.NodeId, term, _cursor), AdmissionJson.Default.AdmissionReport));
        content.Headers.ContentType = new("application/json");
        using var response = await client.PostAsync(new Uri(endpoint, "/internal/admission"), content, timeout.Token);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync(AdmissionJson.Default.AdmissionSnapshot, timeout.Token);
        if (result?.Term != term || term != cluster.AuditTrail.Term) return;
        foreach (var sample in result.Samples)
            if (sample.Term == term) state.Publish(sample);
        _cursor = result.Cursor;
    }

    private async Task ConfigureAsync(DeploymentsInformations snapshot, DeploymentInformation f, long term, CancellationToken token)
    {
        var current = HttpAdmissionStore.Read(data.Invoke(), f.Deployment);
        var pods = f.Pods.Where(AdmissionState.Ready).Select(p =>
        {
            int sync = state.Limit(f, p, false, out var syncSample);
            int queued = state.Limit(f, p, true, out var queueSample);
            if (syncSample is not null && syncSample.Term != term) sync = 0;
            if (queueSample is not null && queueSample.Term != term) queued = 0;
            return new PodBudget(Proxy.RoutingTarget(p), AdmissionState.Identity(p), Math.Max(sync, queued),
                sync > 0, queued > 0);
        }).OrderBy(p => p.Incarnation, StringComparer.Ordinal).ToArray();
        bool batched = f.Admission!.Sync.Mode == AdmissionMode.StrictBatched;
        var retired = current?.Slots.Select(s => s.Incarnation).Distinct().Where(id =>
            snapshot.PresentReplicaIds is { } ids ? !ids.Contains(id) :
            f.Pods.All(p => AdmissionState.Identity(p) != id || p.AppFailureReason == "ProcessExited")).ToArray() ?? [];
        if (current?.Term == term && current.Pods.SequenceEqual(pods) && current.Maximum == f.NumberParallelRequest &&
            current.Batched == batched && retired.Length == 0 &&
            !(batched && state.Clock.GetUtcNow().Ticks - current.LastGrantTicks >= TimeSpan.TicksPerSecond &&
              current.Slots.Any(s => s.Id.Length == 0))) return;
        if (!master.IsMaster || term != cluster.AuditTrail.Term) return;
        await db.ExecuteHttpAdmissionAsync(new()
        {
            Function = f.Deployment, Action = HttpAdmissionAction.Configure, Term = term,
            Revision = (current?.Revision ?? 0) + 1, Pods = pods, Maximum = f.NumberParallelRequest,
            Batched = batched, Retired = retired
        }).WaitAsync(token);
        state.Changed.Pulse();
    }
}
