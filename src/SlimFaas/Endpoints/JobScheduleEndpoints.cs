using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using SlimFaas.Jobs;
using SlimFaas.Kubernetes;
using SlimFaas.Security;

namespace SlimFaas.Endpoints;

public class JobSchedule
{

}

public static partial class JobScheduleEndpoints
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

    public static void MapJobScheduleEndpoints(this IEndpointRouteBuilder app)
    {
        // POST /job-schedules/{functionName} - Créer un job planifié
        app.MapPost("/job-schedules/{functionName}", CreateScheduleJob)
            .WithName("CreateScheduleJob")
            .Produces<CreateScheduleJobResult>(201)
            .Produces(400)
            .Produces(500)
            .DisableAntiforgery()
            .AddEndpointFilter<HostPortEndpointFilter>();

        // GET /job-schedules/{functionName} - Lister les jobs planifiés
        app.MapGet("/job-schedules/{functionName}", ListScheduleJobs)
            .WithName("ListScheduleJobs")
            .Produces<IList<ListScheduleJob>>(200)
            .AddEndpointFilter<HostPortEndpointFilter>();

        // DELETE /job-schedules/{functionName}/{elementId} - Supprimer un job planifié
        app.MapDelete("/job-schedules/{functionName}/{elementId}", DeleteScheduleJob)
            .WithName("DeleteScheduleJob")
            .Produces(204)
            .Produces(404)
            .Produces(400)
            .AddEndpointFilter<HostPortEndpointFilter>();

        // Bloquer PUT et PATCH
        app.MapMethods("/job-schedules/{functionName}", s_putAndPatch,
            () => Results.StatusCode((int)HttpStatusCode.MethodNotAllowed))
            .AddEndpointFilter<HostPortEndpointFilter>();
    }

    private static async Task<IResult> CreateScheduleJob(
        string functionName,
        HttpContext context,
        [FromServices] IScheduleJobService? scheduleJobService,
        [FromServices] IFunctionAccessPolicy accessPolicy,
        [FromServices] ILogger<JobSchedule> logger)
    {
        functionName = functionName.ToLowerInvariant();

        if (!IsValidFunctionName(functionName, logger))
        {
            return Results.BadRequest("Function name must match pattern [a-z0-9_-] and be between 3 and 30 characters");
        }

        if (scheduleJobService == null)
        {
            return Results.NotFound();
        }

        ScheduleCreateJob? scheduleCreateJob = await context.Request.ReadFromJsonAsync(
            ScheduleCreateJobSerializerContext.Default.ScheduleCreateJob, context.RequestAborted);

        if (scheduleCreateJob == null)
        {
            return Results.BadRequest();
        }

        functionName = functionName.ToLowerInvariant();
        logger.LogCreateJobWith(functionName, scheduleCreateJob);

        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogCreateJobDetails(JsonSerializer.Serialize(scheduleCreateJob,
                    ScheduleCreateJobSerializerContext.Default.ScheduleCreateJob));
        }

        bool isInternal = accessPolicy.IsInternalRequest(context);

        var result = await scheduleJobService.CreateScheduleJobAsync(functionName, scheduleCreateJob, isInternal);

        if (!result.IsSuccess)
        {
            logger.LogJobHTTPStatusWithError(400, result.Error?.Key ?? "");
            if (result.Error?.Key == Cron.InvalidTimeZone)
            {
                return Results.Json(new ScheduleJobError(result.Error.Key, result.Error.Description),
                    ScheduleJobErrorSerializerContext.Default.ScheduleJobError,
                    statusCode: (int)HttpStatusCode.BadRequest);
            }

            return Results.BadRequest();
        }

        if (result.Data == null)
        {
            return Results.StatusCode((int)HttpStatusCode.InternalServerError);
        }

        return Results.Json(result.Data,
            CreateScheduleJobResultSerializerContext.Default.CreateScheduleJobResult,
            statusCode: (int)HttpStatusCode.Created);
    }

    private static async Task<IResult> ListScheduleJobs(
        string functionName,
        [FromServices] IScheduleJobService? scheduleJobService)
    {
        if (scheduleJobService == null)
        {
            return Results.NotFound();
        }

        var jobs = await scheduleJobService.ListScheduleJobAsync(functionName);
        return Results.Json(jobs, ListScheduleJobSerializerContext.Default.IListListScheduleJob);
    }

    private static async Task<IResult> DeleteScheduleJob(
        string functionName,
        string elementId,
        HttpContext context,
        [FromServices] IScheduleJobService? scheduleJobService,
        [FromServices] IReplicasService replicasService,
        [FromServices] IJobService jobService,
        [FromServices] ILogger<JobSchedule> logger)
    {
        if (scheduleJobService == null)
        {
            return Results.NotFound();
        }

        functionName = functionName.ToLowerInvariant();

        if (!IsValidFunctionName(functionName, logger))
        {
            return Results.BadRequest("Function name must match pattern [a-z0-9_-] and be between 3 and 30 characters");
        }

        bool isMessageComeFromNamespaceInternal =
            FunctionEndpointsHelpers.MessageComeFromNamespaceInternal(logger, context, replicasService, jobService);

        logger.LogDeleteJobScheduleWith(functionName, elementId);

        var result = await scheduleJobService.DeleteScheduleJobAsync(
            functionName, elementId, isMessageComeFromNamespaceInternal);

        if (result.IsSuccess)
        {
            return Results.NoContent();
        }

        if (result.Error?.Key == ScheduleJobService.NotFound)
        {
            return Results.NotFound();
        }

        return Results.BadRequest();
    }
}

