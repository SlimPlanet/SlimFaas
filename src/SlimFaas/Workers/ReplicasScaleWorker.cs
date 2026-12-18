﻿using Microsoft.Extensions.Options;
  using SlimFaas.Kubernetes;
  using SlimFaas.Options;
using SlimFaas.Scaling;
using DotNext.Net.Cluster.Consensus.Raft;

namespace SlimFaas;

public class ScaleReplicasWorker(
    IReplicasService replicasService,
    IMasterService masterService,
    ILogger<ScaleReplicasWorker> logger,
    IOptions<WorkersOptions> workersOptions,
    INamespaceProvider namespaceProvider,
    ScalingDiagnosticsStore? diagnostics = null,
    IRaftCluster? cluster = null)
    : BackgroundService
{
    private readonly int _delay = workersOptions.Value.ScaleReplicasDelayMilliseconds;
    private readonly string _namespace = namespaceProvider.CurrentNamespace;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (stoppingToken.IsCancellationRequested == false)
        {
            try
            {
                await Task.Delay(_delay, stoppingToken);
                var original = cluster?.LeadershipToken ?? CancellationToken.None;
                bool isMaster = masterService.IsMaster && !original.IsCancellationRequested;
                diagnostics?.SetLeadership(isMaster);
                if (!isMaster)
                {
                    continue;
                }

                // Cancellation ends the diagnostic session immediately, even during an in-flight replica write.
                using var leadership = original.Register(() => diagnostics?.SetLeadership(false));
                using var pass = CancellationTokenSource.CreateLinkedTokenSource(original, stoppingToken);
                await replicasService.CheckScaleAsync(_namespace, pass.Token);
            }
            catch (Exception e)
            {
                logger.LogGlobalErrorInScaleReplicasWorker(e);
            }
        }
    }
}
