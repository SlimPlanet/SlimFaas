using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using SlimFaas.Jobs;
using SlimFaas.Kubernetes;

namespace SlimFaas.Endpoints;

public class Job
{

}

public static partial class JobEndpoints
{
    private static readonly string[] s_putAndPatch = ["PUT", "PATCH"];
    [GeneratedRegex(@"^[a-z0-9_\-]+$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex FunctionNamePattern();

    private static bool IsValidFunctionName(string functionName, ILogger logger)
    {
        if (functionName.Length < 3 || functionName.Length > 30 || !FunctionNamePattern().IsMatch(functionName))
        {
            logger.LogInvalidFunctionNameMustMatchPattern(functionName);
            return false;
        }
        return true;
    }

    public static void MapJobEndpoints(this IEndpointRouteBuilder app)
    {
        // POST /job/{functionName} - Créer un job
        app.MapPost("/job/{functionName}", CreateJob)
            .WithName("CreateJob")
            .Produces<EnqueueJobResult>(202)
            .Produces(400)
            .DisableAntiforgery()
            .AddEndpointFilter<HostPortEndpointFilter>();

        // GET /job/{functionName} - Lister les jobs
        app.MapGet("/job/{functionName}", ListJobs)
            .WithName("ListJobs")
            .Produces<List<JobListResult>>(200)
            .AddEndpointFilter<HostPortEndpointFilter>();

        // DELETE /job/{functionName}/{elementId} - Supprimer un job
        app.MapDelete("/job/{functionName}/{elementId}", DeleteJob)
            .WithName("DeleteJob")
            .Produces(200)
            .Produces(404)
            .AddEndpointFilter<HostPortEndpointFilter>();

        // Bloquer PUT et PATCH
        app.MapMethods("/job/{functionName}", s_putAndPatch,
            () => Results.StatusCode((int)HttpStatusCode.MethodNotAllowed))
            .AddEndpointFilter<HostPortEndpointFilter>();
    }

    private static async Task<IResult> CreateJob(
        string functionName,
        HttpContext context,
        [FromServices] IJobService jobService,
        [FromServices] IJobConfiguration jobConfiguration,
        [FromServices] IReplicasService replicasService,
        [FromServices] NetworkActivityTracker activityTracker,
        [FromServices] ILogger<Job> logger)
    {
        functionName = functionName.ToLowerInvariant();

        if (!IsValidFunctionName(functionName, logger))
        {
            return Results.BadRequest("Function name must match pattern [a-z0-9_-] and be between 3 and 30 characters");
        }

        CreateJob? createJob = await context.Request.ReadFromJsonAsync(
            CreateJobSerializerContext.Default.CreateJob, context.RequestAborted);

        if (createJob == null)
        {
            return Results.BadRequest();
        }

        logger.LogCreateJobWith(functionName, createJob);

        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogCreateJobDetails(JsonSerializer.Serialize(createJob, CreateJobSerializerContext.Default.CreateJob));
        }

        bool isMessageComeFromNamespaceInternal =
            FunctionEndpointsHelpers.MessageComeFromNamespaceInternal(logger, context, replicasService, jobService);

        var activityCaller = FunctionEndpointsHelpers.ResolveNetworkActivityCaller(
            context,
            jobService,
            FunctionEndpointsHelpers.HasLocalWorkloadIdentity(context)
                ? FunctionEndpointsHelpers.GetLocalWorkloadToken(context)
                : string.Empty, replicasService);
        string requestInId = activityTracker.Record(
            NetworkActivityTracker.EventTypes.RequestIn,
            activityCaller.Actor,
            NetworkActivityTracker.Actors.SlimFaas,
            sourcePod: activityCaller.SourcePod);

        ResultWithError<EnqueueJobResult>? result = null;
        try
        {
            result = await jobService.EnqueueJobAsync(functionName, createJob, isMessageComeFromNamespaceInternal);
        }
        finally
        {
            // A rejected or failed request is answered to its caller without entering the queue.
            if (result is not { IsSuccess: true })
            {
                activityTracker.Record(
                    NetworkActivityTracker.EventTypes.RequestEnd,
                    activityCaller.Actor,
                    NetworkActivityTracker.Actors.SlimFaas,
                    sourcePod: activityCaller.SourcePod,
                    correlationId: requestInId);
            }
        }

        if (!result.IsSuccess)
        {
            logger.LogJobHTTPStatusWithError(400, result.Error?.Key);
            return Results.BadRequest();
        }

        string configurationName = JobConfiguration.ResolveName(
            jobConfiguration.Configuration.Configurations, functionName);
        activityTracker.Record(
            NetworkActivityTracker.EventTypes.Enqueue,
            NetworkActivityTracker.Actors.SlimFaas,
            configurationName,
            JobQueue.ActivityQueueName(configurationName),
            sourcePod: activityCaller.SourcePod,
            correlationId: requestInId);

        return Results.Json(
            new EnqueueJobResult(result.Data?.Id ?? ""),
            EnqueueJobResultSerializerContext.Default.EnqueueJobResult,
            statusCode: (int)HttpStatusCode.Accepted);
    }

    private static async Task<IResult> ListJobs(
        string functionName,
        [FromServices] IJobService jobService)
    {
        var jobs = await jobService.ListJobAsync(functionName);
        return Results.Json(jobs, JobListResultSerializerContext.Default.ListJobListResult);
    }

    private static async Task<IResult> DeleteJob(
        string functionName,
        string elementId,
        HttpContext context,
        [FromServices] IJobService jobService,
        [FromServices] IReplicasService replicasService,
        [FromServices] ILogger<Job> logger)
    {
        functionName = functionName.ToLowerInvariant();

        if (!IsValidFunctionName(functionName, logger))
        {
            return Results.BadRequest("Function name must match pattern [a-z0-9_-] and be between 3 and 30 characters");
        }

        bool isMessageComeFromNamespaceInternal =
            FunctionEndpointsHelpers.MessageComeFromNamespaceInternal(logger, context, replicasService, jobService);

        logger.LogDeleteJobWith(functionName, elementId);

        bool isSuccess = await jobService.DeleteJobAsync(functionName, elementId, isMessageComeFromNamespaceInternal);

        return isSuccess ? Results.Ok() : Results.NotFound();
    }
}

