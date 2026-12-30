using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using MemoryPack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SlimData.ClusterFiles;
using SlimFaas.Jobs;
using SlimFaas.Kubernetes;
using SlimFaas.Local;
using SlimFaas.Options;
using SlimFaas.Security;
using SlimFaas;
using ZLinq;

namespace SlimFaas.Endpoints;

// Log category for FunctionEndpointsHelpers: a static class cannot be used as a
// generic argument of ILogger<T>.
public sealed class FunctionEndpointsHelpersLog
{
}

public static class FunctionEndpointsHelpers
{
    private const long DefaultFileOffloadContentLengthBytes = 256L * 1024L * 1024L;
    private const long LengthBytes = 512L * 1024L;

    internal readonly record struct NetworkActivityCaller(string Actor, string SourcePod);

    public static DeploymentInformation? SearchFunction(IReplicasService replicasService, string functionName)
    {
        return replicasService.Deployments.FindFunction(functionName);
    }

    /// <summary>
    /// Resolves the workload responsible for an incoming network activity event.
    /// SlimFaas-created jobs have a stable generated name, so the UI can target the
    /// exact running job node while retaining the configuration name as a fallback.
    /// </summary>
    internal static NetworkActivityCaller ResolveNetworkActivityCaller(
        HttpContext context,
        IJobService jobService,
        string localJobToken = "",
        IReplicasService? replicasService = null)
    {
        IList<Kubernetes.Job> jobs = jobService.Jobs ?? Array.Empty<Kubernetes.Job>();
        string localPodName = context.Request.Headers[LocalWorkloadGateway.PodHeaderName].ToString().Trim();
        string podSignature = context.Request.Headers[LocalWorkloadGateway.PodSignatureHeaderName].ToString().Trim();
        context.Request.Headers.Remove(LocalWorkloadGateway.PodHeaderName);
        context.Request.Headers.Remove(LocalWorkloadGateway.PodSignatureHeaderName);
        string localJobName = context.Request.Headers[LocalWorkloadGateway.JobHeaderName]
            .FirstOrDefault()?
            .Trim() ?? string.Empty;
        string suppliedSignature = context.Request.Headers[LocalWorkloadGateway.SignatureHeaderName]
            .FirstOrDefault()?
            .Trim() ?? string.Empty;
        context.Request.Headers.Remove(LocalWorkloadGateway.JobHeaderName);
        context.Request.Headers.Remove(LocalWorkloadGateway.SignatureHeaderName);
        if (!string.IsNullOrEmpty(localJobName) &&
            !string.IsNullOrEmpty(localJobToken) &&
            SignaturesEqual(
                suppliedSignature,
                LocalWorkloadGateway.CreateSignature(localJobName, localJobToken)) &&
            TryCreateJobCaller(localJobName, out NetworkActivityCaller localCaller))
        {
            return localCaller;
        }

        var podCaller = ResolvePodCaller(replicasService,
            NormalizeNetworkAddress(context.Connection.RemoteIpAddress?.ToString() ?? string.Empty),
            localPodName, podSignature, localJobToken);
        if (podCaller.HasValue) return podCaller.Value;

        if (jobs.Count == 0)
        {
            string remoteIp = NormalizeNetworkAddress(
                context.Connection.RemoteIpAddress?.ToString() ?? string.Empty);
            return new NetworkActivityCaller(NetworkActivityTracker.Actors.External, remoteIp);
        }

        var candidates = GetCallerIpCandidates(context).ToList();

        foreach (string candidate in candidates)
        {
            foreach (Kubernetes.Job job in jobs.AsValueEnumerable().Where(static job => job.Status == JobStatus.Running))
            {
                bool matchesJobIp = false;
                foreach (string ip in job.Ips.AsValueEnumerable().Where(static ip => !string.IsNullOrWhiteSpace(ip)))
                {
                    if (string.Equals(NormalizeNetworkAddress(ip), candidate, StringComparison.OrdinalIgnoreCase))
                    {
                        matchesJobIp = true;
                        break;
                    }
                }
                if (!matchesJobIp)
                {
                    continue;
                }

                if (TryCreateJobCaller(job.Name, out NetworkActivityCaller caller))
                    return caller;
            }
        }

        string fallbackIp = NormalizeNetworkAddress(
            context.Connection.RemoteIpAddress?.ToString()
            ?? candidates.FirstOrDefault()
            ?? string.Empty);
        return new NetworkActivityCaller(NetworkActivityTracker.Actors.External, fallbackIp);
    }

    private static NetworkActivityCaller? ResolvePodCaller(
        IReplicasService? replicasService, string callerIp, string localPodName, string podSignature, string token)
    {
        bool signedPod = !string.IsNullOrEmpty(localPodName) && !string.IsNullOrEmpty(token) &&
                         SignaturesEqual(podSignature, LocalWorkloadGateway.CreatePodSignature(localPodName, token));
        // A native replica and an external tool can have the same loopback IP.
        // Only the supervisor's signed identity distinguishes them. Other pods
        // are resolved from the actual connection address and the known inventory.
        bool uniqueAddress = IPAddress.TryParse(callerIp, out var address) && !IPAddress.IsLoopback(address);
        if (!signedPod && !uniqueAddress) return null;
        NetworkActivityCaller? podCaller = null;
        foreach (var function in replicasService?.Deployments?.Functions ?? [])
        foreach (var pod in function.Pods)
        {
            bool matches = signedPod
                ? string.Equals(pod.Name, localPodName, StringComparison.Ordinal)
                : uniqueAddress && string.Equals(NormalizeNetworkAddress(pod.Ip), callerIp, StringComparison.OrdinalIgnoreCase);
            if (!matches) continue;
            // Shared host-network addresses cannot identify an individual pod.
            if (podCaller.HasValue) return new NetworkActivityCaller(NetworkActivityTracker.Actors.External, string.Empty);
            podCaller = new NetworkActivityCaller(function.Deployment, pod.Name);
        }
        return podCaller;
    }

    internal static string GetLocalWorkloadToken(HttpContext context)
        => context.RequestServices
            .GetService<IOptions<SlimFaasOptions>>()?
            .Value
            .Process
            .Token ?? string.Empty;

    internal static bool HasLocalWorkloadIdentity(HttpContext context)
        => context.Request.Headers.ContainsKey(LocalWorkloadGateway.JobHeaderName) ||
           context.Request.Headers.ContainsKey(LocalWorkloadGateway.PodHeaderName);

    private static bool TryCreateJobCaller(
        string jobName,
        out NetworkActivityCaller caller)
    {
        int separatorIndex = jobName.LastIndexOf(
            KubernetesService.SlimfaasJobKey,
            StringComparison.OrdinalIgnoreCase);
        if (separatorIndex > 0)
        {
            caller = new NetworkActivityCaller(
                jobName[..separatorIndex],
                jobName);
            return true;
        }

        caller = default;
        return false;
    }

    private static bool SignaturesEqual(string supplied, string expected)
    {
        byte[] suppliedBytes = Encoding.UTF8.GetBytes(supplied);
        byte[] expectedBytes = Encoding.UTF8.GetBytes(expected);
        return suppliedBytes.Length == expectedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(suppliedBytes, expectedBytes);
    }

    private static IEnumerable<string> GetCallerIpCandidates(HttpContext context)
    {
        string remoteIp = NormalizeNetworkAddress(context.Connection.RemoteIpAddress?.ToString() ?? string.Empty);
        if (!string.IsNullOrEmpty(remoteIp))
        {
            yield return remoteIp;
        }

        foreach (string? rawHeaderValue in context.Request.Headers["X-Forwarded-For"])
        {
            string rawHeader = rawHeaderValue ?? string.Empty;
            foreach (string part in rawHeader.Split(
                         ',',
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string candidate = NormalizeNetworkAddress(part);
                if (!string.IsNullOrEmpty(candidate)
                    && !string.Equals(candidate, remoteIp, StringComparison.OrdinalIgnoreCase))
                {
                    yield return candidate;
                }
            }
        }
    }

    private static string NormalizeNetworkAddress(string value)
    {
        string candidate = value.Trim().Trim('"');
        if (string.IsNullOrEmpty(candidate))
        {
            return string.Empty;
        }

        int closingBracket = candidate.IndexOf(']', StringComparison.Ordinal);
        if (candidate[0] == '['
            && closingBracket > 0)
        {
            candidate = candidate[1..closingBracket];
        }
        else if (candidate.Count(c => c == ':') == 1)
        {
            int separatorIndex = candidate.LastIndexOf(':', StringComparison.Ordinal);
            if (separatorIndex > 0
                && int.TryParse(candidate[(separatorIndex + 1)..], out _))
            {
                candidate = candidate[..separatorIndex];
            }
        }

        if (!IPAddress.TryParse(candidate, out IPAddress? address))
        {
            return candidate;
        }

        return address.IsIPv4MappedToIPv6
            ? address.MapToIPv4().ToString()
            : address.ToString();
    }

    public static FunctionVisibility GetFunctionVisibility(ILogger logger, DeploymentInformation function, string path)
    {
        if (!(function.PathsStartWithVisibility?.Count > 0))
        {
            return function.Visibility;
        }

        foreach (var pathStartWith in function.PathsStartWithVisibility)
        {
            if (GetPathWithoutPrefix(path,"/").StartsWith(GetPathWithoutPrefix(pathStartWith.Path, "/"), StringComparison.OrdinalIgnoreCase))
            {
                return pathStartWith.Visibility;
            }
        }
        return function.Visibility;
    }

    private static string GetPathWithoutPrefix(string functionPath, string prefix)
    {
        if (functionPath.StartsWith(prefix, StringComparison.InvariantCultureIgnoreCase))
        {
            return functionPath[prefix.Length..];
        }
        return functionPath;
    }

    /// <summary>
    /// Peer and namespace-internal checks use the address of the TCP connection only.
    /// <c>X-Forwarded-For</c> is never read here; it is honoured, one hop deep, by the
    /// forwarded-headers middleware for the proxies declared in <c>SlimFaas:TrustedProxies</c>.
    /// </summary>
    public static bool MessageComeFromNamespaceInternal(
        ILogger logger,
        HttpContext context,
        IReplicasService replicasService,
        IJobService jobService)
    {
        IPAddress? remote = context.Connection.RemoteIpAddress;
        string remoteIp = remote?.ToString() ?? "";

        IEnumerable<string?> podIps = replicasService.Deployments.Functions
            .Where(f => f.Trust == FunctionTrust.Trusted)
            .SelectMany(p => p.Pods)
            .Select(p => p.Ip)
            .Concat(replicasService.Deployments.SlimFaas.Pods.Select(p => p.Ip))
            .Concat(jobService.Jobs.SelectMany(job => job.Ips));

        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogRemoteIp(remoteIp);
            foreach (string? podIp in podIps)
            {
                logger.LogPodIp(podIp ?? "");
            }
        }

        if (RemoteAddress.IsAnyOf(remote, podIps))
        {
            logger.LogRequestComeFromInternalNamespace(remoteIp);
            return true;
        }

        logger.LogRequestComeFromExternalNamespace(remoteIp);
        return false;
    }

    internal static bool HasAsyncBody(string method) =>
        !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) &&
        !HttpMethods.IsDelete(method) && !HttpMethods.IsTrace(method);

    public static async Task<CustomRequest> InitCustomRequest(
        HttpContext context,
        HttpRequest contextRequest,
        string functionName,
        string functionPath,
        long bodyOffloadThresholdBytes = LengthBytes,
        string queueElementId = "",
        IClusterFileSync? fileSync = null,
        IDatabaseService? db = null,
        long unknownLengthReservationBytes = DefaultFileOffloadContentLengthBytes,
        CancellationToken ct = default)
    {
        // ILogger<T> is a singleton cached by the DI container, unlike
        // ILoggerFactory.CreateLogger(string) which takes a lock on every call.
        var logger = context.RequestServices.GetRequiredService<ILogger<FunctionEndpointsHelpersLog>>();
        context.Items.Remove(FileAdmissionService.ContextKey);
        List<CustomHeader> customHeaders = ProxyHeaders.Capture(contextRequest.Headers);

        string requestMethod = contextRequest.Method;
        byte[]? requestBodyBytes = null;
        string? offloadedFileId = null;

        bool hasBody = HasAsyncBody(requestMethod);

        if (!hasBody)
        {
            return new CustomRequest
            {
                Headers = customHeaders,
                FunctionName = functionName,
                Path = functionPath,
                Body = requestBodyBytes,
                Query = contextRequest.QueryString.ToUriComponent(),
                Method = requestMethod,
                OffloadedFileId = offloadedFileId
            };
        }

        bool canOffload = bodyOffloadThresholdBytes > 0
                          && fileSync != null
                          && db != null;
        bool shouldOffload = canOffload
                             && contextRequest.ContentLength > bodyOffloadThresholdBytes;
        Stream? offloadContent = shouldOffload ? contextRequest.Body : null;

        if (canOffload && contextRequest.ContentLength is null)
        {
            var bodyProbe = await ReadBodyProbeAsync(
                contextRequest.Body,
                bodyOffloadThresholdBytes,
                ct).ConfigureAwait(false);

            if (bodyProbe.Length <= bodyOffloadThresholdBytes)
            {
                requestBodyBytes = bodyProbe;
            }
            else
            {
                shouldOffload = true;
#pragma warning disable CA2000 // returned to the caller, which disposes the offloaded content
                offloadContent = new PrefixedReadStream(bodyProbe, contextRequest.Body);
#pragma warning restore CA2000
            }
        }

        logger.LogRequestBodyOffloadCheckShouldOffloadContentLength(shouldOffload, contextRequest.ContentLength, bodyOffloadThresholdBytes);
        if (shouldOffload)
        {
            using var prefix = offloadContent as PrefixedReadStream;
            offloadedFileId = context.Items.TryGetValue(AsyncAdmissionGate.ContextKey, out var item) &&
                              item is AsyncAdmissionGate.Lease lease
                ? lease.ReserveFile(contextRequest.ContentLength ?? Math.Max(unknownLengthReservationBytes, bodyOffloadThresholdBytes + 1))
                : DataFileKeys.CreateInternalOffloadId();
            var contentType = contextRequest.ContentType ?? "application/octet-stream";
            var contentLength = contextRequest.ContentLength ?? unknownLengthReservationBytes;

            var tags = new Dictionary<string, string>
            {
                { "QueueElementId", queueElementId },
                { "FunctionName", functionName }
            };

            PreparedFileAdmission? admission = null;
            FilePutResult put;
            var admissionService = context.RequestServices.GetService<IFileAdmissionService>();
            if (admissionService?.Enabled == true)
            {
                admission = await admissionService.PrepareAsync(offloadedFileId, offloadContent!, contentType,
                    offloadedFileId, contentLength, tags, ct).ConfigureAwait(false);
                context.Items[FileAdmissionService.ContextKey] = admission;
                put = new(admission.Metadata.Sha256Hex, admission.Metadata.ContentType, admission.Metadata.Length);
            }
            else
            {
                put = await fileSync!.BroadcastFilePutAsync(
                id: offloadedFileId,
                content: offloadContent!,
                contentType: contentType,
                contentLengthBytes: contentLength,
                overwrite: false,
                ttl: null,
                ct: ct,
                tags);
            }

            var meta = admission?.Metadata ?? new DataSetMetadata(
                Sha256Hex: put.Sha256Hex,
                Length: put.Length,
                ContentType: put.ContentType,
                FileName: offloadedFileId,
                Tags: tags);

            var metaKey = DataFileKeys.MetaKey(offloadedFileId);
            if(logger.IsEnabled(LogLevel.Debug)) {
                logger.LogOffloadingRequestMetadataMetaKeyTags(metaKey, string.Join(", ", tags.Select(tag => $"{tag.Key}={tag.Value}")));
            }
            var metaBytes = MemoryPackSerializer.Serialize(meta);
            if (admission is null)
                await db!.SetQueueMetadataAsync(metaKey, metaBytes);
        }
        else if (requestBodyBytes is null)
        {
            using StreamContent streamContent = new(context.Request.Body);
            using MemoryStream memoryStream = new();
            await streamContent.CopyToAsync(memoryStream, ct);
            requestBodyBytes = memoryStream.ToArray();
        }

        return new CustomRequest
        {
            Headers = customHeaders,
            FunctionName = functionName,
            Path = functionPath,
            Body = requestBodyBytes,
            Query = contextRequest.QueryString.ToUriComponent(),
            Method = requestMethod,
            OffloadedFileId = offloadedFileId
        };
    }

    private static async Task<byte[]> ReadBodyProbeAsync(
        Stream body,
        long thresholdBytes,
        CancellationToken ct)
    {
        var probeLength = checked((int)(thresholdBytes + 1));
        using MemoryStream probe = new();
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(64 * 1024, probeLength));
        try
        {
            while (probe.Length < probeLength)
            {
                var remaining = probeLength - (int)probe.Length;
                var read = await body.ReadAsync(
                    buffer.AsMemory(0, Math.Min(buffer.Length, remaining)),
                    ct).ConfigureAwait(false);
                if (read == 0)
                    break;

                await probe.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }

            return probe.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private sealed class PrefixedReadStream(byte[] prefix, Stream tail) : Stream
    {
        private int _prefixOffset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_prefixOffset < prefix.Length)
            {
                var copied = Math.Min(count, prefix.Length - _prefixOffset);
                prefix.AsSpan(_prefixOffset, copied).CopyTo(buffer.AsSpan(offset, copied));
                _prefixOffset += copied;
                return copied;
            }

            return tail.Read(buffer, offset, count);
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_prefixOffset < prefix.Length)
            {
                var copied = Math.Min(buffer.Length, prefix.Length - _prefixOffset);
                prefix.AsMemory(_prefixOffset, copied).CopyTo(buffer);
                _prefixOffset += copied;
                return copied;
            }

            return await tail.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public static FunctionStatus MapToFunctionStatus(DeploymentInformation functionDeploymentInformation)
    {
        int numberReady = functionDeploymentInformation.Pods.Count(p => p.Ready.HasValue && p.Ready.Value);
        int numberRequested = functionDeploymentInformation.Replicas;

        return new FunctionStatus(
            numberReady,
            numberRequested,
            functionDeploymentInformation.PodType.ToString(),
            functionDeploymentInformation.Visibility.ToString(),
            functionDeploymentInformation.Deployment);
    }

    public static FunctionStatusDetailed MapToFunctionStatusDetailed(DeploymentInformation f)
    {
        int numberReady = f.Pods.Count(p => p.Ready.HasValue && p.Ready.Value);

        var pods = f.Pods.AsValueEnumerable().Select(static p =>
        {
            string status;
            if (p.Ready is true)
                status = "Running";
            else if (!string.IsNullOrEmpty(p.StartFailureReason))
                status = p.StartFailureReason;
            else if (!string.IsNullOrEmpty(p.AppFailureReason))
                status = p.AppFailureReason;
            else if (p.Started is true)
                status = "Starting";
            else
                status = "Pending";

            return new PodStatus(p.Name, status, p.Ready is true, p.Ip) { Lifecycle = p.ObservedLifecycle, Requests = p.Requests, Uid = p.Uid };
        }).ToList();

        return new FunctionStatusDetailed(
            Name: f.Deployment,
            NumberReady: numberReady,
            NumberRequested: f.Replicas,
            PodType: f.PodType.ToString(),
            Visibility: f.Visibility.ToString(),
            Trust: f.Trust.ToString(),
            ReplicasMin: f.ReplicasMin,
            ReplicasAtStart: f.ReplicasAtStart,
            TimeoutSecondBeforeSetReplicasMin: f.TimeoutSecondBeforeSetReplicasMin,
            NumberParallelRequest: f.NumberParallelRequest,
            NumberParallelRequestPerPod: f.NumberParallelRequestPerPod,
            Resources: f.Resources,
            Schedule: f.Schedule,
            Scale: f.Scale,
            Retry: new RetryConfig(
                new RetryConfigEntry(
                    f.Configuration.DefaultAsync.HttpTimeout,
                    f.Configuration.DefaultAsync.TimeoutRetries,
                    f.Configuration.DefaultAsync.HttpStatusRetries),
                new RetryConfigEntry(
                    f.Configuration.DefaultPublish.HttpTimeout,
                    f.Configuration.DefaultPublish.TimeoutRetries,
                    f.Configuration.DefaultPublish.HttpStatusRetries)),
            SubscribeEvents: f.SubscribeEvents,
            PathsStartWithVisibility: f.PathsStartWithVisibility,
            DependsOn: f.DependsOn,
            Pods: pods
        );
    }
}
