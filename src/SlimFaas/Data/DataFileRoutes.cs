// DataSetRoutes.cs

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using DotNext;
using MemoryPack;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using DotNext.Net.Cluster.Consensus.Raft.Http;
using Microsoft.Extensions.Options;
using SlimData;
using SlimData.ClusterFiles;
using SlimData.Commands;
using SlimData.Expiration;
using SlimData.Options;

namespace SlimFaas;

public static class DataFileRoutes
{

    /// <summary>
    /// Appelle ceci dans Program.cs : app.MapDataSetRoutes();
    /// </summary>
    public static IEndpointRouteBuilder MapDataFileRoutes(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/data/files")
            .AddEndpointFilter<DataVisibilityEndpointFilter>()
            .AddEndpointFilter<DataActivityEndpointFilter>();

        group.MapPost("", DataFileHandlers.PostAsync);
        group.MapGet("/{elementId}", DataFileHandlers.GetAsync);
        group.MapDelete("/{elementId}", DataFileHandlers.DeleteAsync);
        group.MapGet("", DataFileHandlers.ListFilesAsync);

        return endpoints;
    }

    // ------------------------------------------------------------
    // Handlers (testables unitairement)
    // ------------------------------------------------------------
    public static class DataFileHandlers
    {
        public static IResult ListFilesAsync(ISupplier<SlimDataPayload> state)
        {
            var payload = state.Invoke();

            var keyValues = payload.KeyValues;

            var list = new List<DataFileEntry>(capacity: 128);
            var nowTicks = DateTime.UtcNow.Ticks;
            foreach (var kv in keyValues)
            {
                var metaKey = kv.Key;

                if (!metaKey.StartsWith(DataFileKeys.MetaPrefix, StringComparison.Ordinal) ||
                    !metaKey.EndsWith(DataFileKeys.MetaSuffix, StringComparison.Ordinal))
                    continue;

                var id = metaKey.Substring(
                    DataFileKeys.MetaPrefix.Length,
                    metaKey.Length - DataFileKeys.MetaPrefix.Length - DataFileKeys.MetaSuffix.Length);

                if (string.IsNullOrWhiteSpace(id))
                    continue;

                if (DataFileKeys.IsInternalElementId(id))
                    continue;

                var ttlKey = metaKey + SlimDataInterpreter.TimeToLivePostfix;

                long expireAtUtcTicks = -1;
                if(keyValues.TryGetValue(ttlKey, out var ttlBytes))
                    SlimDataExpirationCleaner.TryReadInt64(ttlBytes, out expireAtUtcTicks);

                if (expireAtUtcTicks > 0 && expireAtUtcTicks <= nowTicks)
                    continue;

                list.Add(new DataFileEntry(
                    Id: id,
                    ExpireAtUtcTicks: expireAtUtcTicks
                    ));
            }

            list.Sort(static (a, b) => string.CompareOrdinal(a.Id, b.Id));

            return Results.Ok(list);
        }


        // POST /data/file?id=...&ttl=...
        public static async Task<IResult> PostAsync(
            HttpContext context,
            [FromQuery] string? id,
            [FromQuery] long? ttl, // milliseconds
            IClusterFileSync fileSync,
            IDatabaseService db,
            IOptions<ClusterFileOptions> fileOptions,
            CancellationToken ct)
        {
            var elementId = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id;

            if (!IdValidator.IsSafeId(elementId))
                return Results.BadRequest("Invalid id.");
            if (DataFileKeys.IsInternalElementId(elementId))
                return Results.BadRequest("Invalid id.");

            // Snippet demandé
            var contentType = context.Request.ContentType ?? "application/octet-stream";
            var fileName = TryGetFileName(context.Request.Headers["Content-Disposition"].ToString());
            var contentLength = context.Request.ContentLength;
            var unknownLengthReservation = fileOptions.Value.UnknownLengthReservationBytes;
            var lengthForLimiter = contentLength is long cl && cl >= 0
                ? cl
                : unknownLengthReservation;
            if (contentLength is null || contentLength < 0)
            {
                context.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("Upload").LogMissingInvalidContentLengthForData(unknownLengthReservation, elementId);
            }

            Stream contentStream = context.Request.Body;
            var finalContentType = contentType;
            var finalFileName = fileName ?? elementId;

            var admissionService = context.RequestServices.GetService<IFileAdmissionService>();
            if (admissionService?.Enabled == true)
            {
                if (ttl <= 0) return Results.BadRequest("Durable file uploads require a positive TTL when supplied.");
                string physicalId = DataFileKeys.CreateInternalOffloadId();
                PreparedFileAdmission admission = await admissionService.PrepareAsync(physicalId, contentStream, finalContentType,
                    finalFileName, lengthForLimiter, tags: null, ct).ConfigureAwait(false);
                await admissionService.CommitPublicAsync(admission, elementId, ttl, ct).ConfigureAwait(false);
                return Results.Text(elementId);
            }
            if (fileOptions.Value.RequiredDurableCopies > 0)
                throw new SlimDataUnavailableException("Durable file admission is unavailable.");

            // Persiste localement + calcule sha/len + announce-only cluster
            var put = await fileSync.BroadcastFilePutAsync(
                id: elementId,
                content: contentStream,
                contentType: finalContentType,
                contentLengthBytes: lengthForLimiter,
                overwrite: true,
                ttl: ttl,
                ct: ct);

            // Metadata RAFT (SlimData)
            var meta = new DataSetMetadata(
                Sha256Hex: put.Sha256Hex,
                Length: put.Length,
                ContentType: put.ContentType,
                FileName: finalFileName);

            var metaKey = DataFileKeys.MetaKey(elementId);
            var metaBytes = MemoryPackSerializer.Serialize(meta);

            await db.SetAsync(metaKey, metaBytes, ttl);

            // byte[] => element_id (ici: return element_id)
            return Results.Text(elementId);
        }

        // GET /data/file/{elementId}
        public static async Task<IResult> GetAsync(
            string elementId,
            IClusterFileSync fileSync,
            IDatabaseService db,
            CancellationToken ct)
        {

            if (!IdValidator.IsSafeId(elementId))
                return Results.BadRequest("Invalid id.");
            if (DataFileKeys.IsInternalElementId(elementId))
                return Results.NotFound();

            var metaKey = DataFileKeys.MetaKey(elementId);
            var metaBytes = await db.GetAsync(metaKey);
            if (metaBytes is null || metaBytes.Length == 0)
                return Results.NotFound();

            DataSetMetadata? meta;
            try
            {
                meta = MemoryPackSerializer.Deserialize<DataSetMetadata>(metaBytes);
            }
            catch
            {
                return Results.Problem("Corrupted metadata", statusCode: 500);
            }

            string storageId = elementId;
            if (FileAdmissionTags.IsManaged(meta?.Tags))
            {
                if (!meta!.Tags!.TryGetValue(DataFileKeys.StorageIdTag, out string? physicalId) ||
                    !IdValidator.IsSafeId(physicalId) || !DataFileKeys.IsInternalElementId(physicalId))
                    return Results.Problem("Corrupted file storage reference", statusCode: 500);
                storageId = physicalId;
            }
            var pulled = await fileSync.PullFileIfMissingAsync(storageId, meta?.Sha256Hex ?? "", null, ct);
            if (pulled.Stream is null)
                return Results.NotFound();

            return Results.File(
                fileStream: pulled.Stream,
                contentType: string.IsNullOrWhiteSpace(meta?.ContentType) ? "application/octet-stream" : meta.ContentType,
                fileDownloadName: string.IsNullOrWhiteSpace(meta?.FileName) ? elementId : meta.FileName);
        }

        // DELETE /data/set/{elementId}
        public static async Task<IResult> DeleteAsync(
            string elementId,
            IDatabaseService db,
            IClusterFileSync fileSync,
            ILoggerFactory loggerFactory,
            CancellationToken ct)
        {
            if (!IdValidator.IsSafeId(elementId))
                return Results.BadRequest("Invalid id.");
            if (DataFileKeys.IsInternalElementId(elementId))
                return Results.NotFound();
            await db.DeleteAsync(DataFileKeys.MetaKey(elementId));
            try
            {
                await fileSync.DeleteLocalAsync(elementId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                loggerFactory.CreateLogger("DataFiles").LogUnableToDeleteLocalFileAfter(ex, elementId);
            }
            return Results.NoContent();
        }

        private static string? TryGetFileName(string? contentDisposition)
        {
            if (string.IsNullOrWhiteSpace(contentDisposition))
                return null;

            if (!ContentDispositionHeaderValue.TryParse(contentDisposition, out var cd))
                return null;

            var fn = cd.FileNameStar.HasValue ? cd.FileNameStar.Value
                : cd.FileName.HasValue ? cd.FileName.Value
                : null;

            return string.IsNullOrWhiteSpace(fn) ? null : fn.Trim('"');
        }
    }
}

// ------------------------------------------------------------
// MemoryPack metadata
// ------------------------------------------------------------
[MemoryPackable]
public partial record DataSetMetadata(
    string Sha256Hex,
    long Length,
    string ContentType,
    string FileName,
    IDictionary<string, string>? Tags = null);

public sealed record DataFileEntry(
    string Id,
    long ExpireAtUtcTicks
);


static class IdValidator
{
    private static readonly System.Text.RegularExpressions.Regex Rx = new("^[A-Za-z0-9._-]{1,200}$", System.Text.RegularExpressions.RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    public static bool IsSafeId(string id) => Rx.IsMatch(id);
}

[JsonSerializable(typeof(List<DataFileEntry>))]
internal partial class DataFileRoutesJsonContext : JsonSerializerContext
{
}
