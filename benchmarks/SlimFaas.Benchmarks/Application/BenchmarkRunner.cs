using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;

namespace SlimFaasBenchmark;

internal static class BenchmarkRunner
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    internal static async Task<int> ReportAsync(CommandArguments arguments)
    {
        if (arguments.GetOptional("campaign") is string campaign)
        {
            if (arguments.GetOptional("input") is not null) throw new ArgumentException("Use either --campaign or --input.");
            return await CampaignReport.WriteAsync(campaign, arguments.GetOptional("output") ?? throw new ArgumentException("--output is required."));
        }
        string input = Path.GetFullPath(arguments.GetOptional("input") ??
            throw new ArgumentException("--input is required."));
        string output = Path.GetFullPath(arguments.GetOptional("output") ??
            throw new ArgumentException("--output is required."));
        if (string.Equals(input, output, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetExtension(output), ".md", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("--output must be a Markdown (.md) file; preserve the original JSON evidence.");
        BenchmarkReport report = await BenchmarkComparer.ReadReportAsync(input);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        await File.WriteAllTextAsync(output, BuildMarkdown(report));
        return 0;
    }

    public static async Task<int> RunAsync(CommandArguments arguments)
    {
        RunnerOptions options = RunnerOptions.Parse(arguments);
        Directory.CreateDirectory(options.OutputDirectory);
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;

        using var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = Math.Max(128, options.Concurrency.Max() * 4),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            UseProxy = false
        };
        using var journal = SlimFaas.Benchmarking.RequestJournal.Open(arguments.GetOptional("journal-directory"));
        using HttpMessageHandler transport = journal?.Wrap(handler) ?? handler;
        using var client = new HttpClient(transport, disposeHandler: false)
        {
            Timeout = TimeSpan.FromMinutes(5)
        };

        if (options.Profile == "transport")
        {
            client.DefaultRequestVersion = arguments.HttpVersion();
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;
            await EnsureReadyAsync(client, options);
            return await RunTransportAsync(client, options, startedAt);
        }
        await EnsureReadyAsync(client, options);

        var latencyRuns = new List<LatencyRunResult>();
        string samplesPath = Path.Combine(options.OutputDirectory, "latency-samples." + options.SamplesFormat);
        await using Stream samplesStream = CreateSamplesStream(samplesPath, options.SamplesFormat);
        await using var samplesWriter = new StreamWriter(samplesStream, new UTF8Encoding(false));
        await samplesWriter.WriteLineAsync(
            "mode,payload_bytes,concurrency,repetition,success,latency_ms,error,request_id");
        int caseIndex = 0;
        foreach (int payloadBytes in options.PayloadBytes)
        {
            byte[] payload = CreatePayload(payloadBytes);
            foreach (int concurrency in options.Concurrency)
            {
                for (var repetition = 1; repetition <= options.Repetitions; repetition++)
                {
                    Console.WriteLine(
                        $"Latency payload={payloadBytes} bytes concurrency={concurrency} repetition={repetition}/{options.Repetitions}");

                    // Alternate the pair order so CPU frequency and temperature drift do not always favor one route.
                    string[] pairedModes = caseIndex++ % 2 == 0
                        ? ["direct", "sync"]
                        : ["sync", "direct"];
                    foreach (string mode in pairedModes.Append("async"))
                    {
                        LatencyCaseData caseData = await RunLatencyCaseAsync(
                            client,
                            options,
                            mode,
                            payload,
                            concurrency,
                            repetition);
                        LatencyRunResult result = caseData.Result;
                        latencyRuns.Add(result);
                        await AppendSamplesCsvAsync(samplesWriter, caseData.Samples);
                        Console.WriteLine(FormattableString.Invariant(
                            $"  {mode,-6} rate={result.RatePerSecond,9:F1}/s p50={result.P50Milliseconds,8:F3}ms p95={result.P95Milliseconds,8:F3}ms p99={result.P99Milliseconds,8:F3}ms failed={result.Failed}"));
                    }
                }
            }
        }

        await samplesWriter.FlushAsync();
        IReadOnlyList<LatencyAggregateResult> latency = AggregateLatency(latencyRuns);
        IReadOnlyList<SyncOverheadResult> overhead = ComputeSyncOverhead(latency);

        IReadOnlyList<AsyncWorkloadResult> asyncWorkloads = options.Profile == "async-queue"
            ? await RunFocusedAsyncWorkloadsAsync(client, options)
            : [];

        Console.WriteLine("Running scale-to-zero and PromQL scale-out burst...");
        var scaleTimeline = new List<ScaleTimelineSample>();
        ScaleResult scaling = await RunScaleBenchmarkAsync(client, options, scaleTimeline);

        var settings = new BenchmarkSettings(
            options.SlimFaasUrl.ToString().TrimEnd('/'),
            options.DirectUrl.ToString().TrimEnd('/'),
            options.NodeUrls.Select(uri => uri.ToString().TrimEnd('/')).ToArray(),
            options.Function,
            options.ScaleFunction,
            options.DurationSeconds,
            options.WarmupSeconds,
            options.Repetitions,
            options.PayloadBytes,
            options.Concurrency,
            options.ScaleMessages,
            options.ScaleConcurrency,
            options.ScaleTargetReplicas,
            options.Profile,
            options.AsyncPacedMessages,
            options.AsyncPacedIntervalMilliseconds,
            options.AsyncBurstMessages,
            options.AsyncBurstConcurrency,
            options.SamplesFormat);
        var report = new BenchmarkReport(
            startedAt,
            DateTimeOffset.UtcNow,
            Environment.OSVersion.ToString(),
            System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            Environment.ProcessorCount,
            settings,
            latencyRuns,
            latency,
            overhead,
            scaling,
            asyncWorkloads);

        await WriteArtifactsAsync(options.OutputDirectory, report, scaleTimeline);
        PrintSummary(overhead, scaling, options.OutputDirectory);
        bool asyncWorkloadFailed = asyncWorkloads.Any(run =>
            run.Failed > 0 || run.Missing > 0 || run.Duplicates > 0);
        return latencyRuns.Any(run =>
                   run.Failed > 0 || run.AsyncMissing > 0 || run.AsyncDuplicates > 0) ||
               asyncWorkloadFailed || scaling.Failed > 0 || scaling.TimedOut
            ? 1
            : 0;
    }

    private static async Task<int> RunTransportAsync(HttpClient client, RunnerOptions options, DateTimeOffset started)
    {
        var runs = new List<LatencyRunResult>();
        var report = new StringBuilder();
        string protocol = client.DefaultRequestVersion.Major == 2 ? "HTTP/2" : "HTTP/1.1";
        report.AppendLine(CultureInfo.InvariantCulture, $"# {protocol} proxy with {options.DelayMilliseconds} ms target delay");
        report.AppendLine();
        report.AppendLine("| Bytes | Concurrency | Run | Req/s | p50 ms | p99 ms | CPU ms/success | Peak RSS MiB | Peak upstream sockets | Failures |");
        report.AppendLine("|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        await using var stream = CreateSamplesStream(Path.Combine(options.OutputDirectory, "latency-samples." + options.SamplesFormat), options.SamplesFormat);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteLineAsync("mode,payload_bytes,concurrency,repetition,success,latency_ms,error,request_id");
        bool incomplete = false;
        foreach (int bytes in options.PayloadBytes)
        foreach (int concurrency in options.Concurrency)
        for (int repeat = 1; repeat <= options.Repetitions; repeat++)
        {
            var data = await RunLatencyCaseAsync(client, options, "transport", CreatePayload(bytes), concurrency, repeat);
            var run = data.Result;
            runs.Add(run);
            await AppendSamplesCsvAsync(writer, data.Samples);
            var samples = run.Resources?.Evidence?.Samples;
            int? peak = samples?.Max(sample => sample.Nodes.Sum(node =>
                protocol == "HTTP/2" ? node.Http2Connections : node.Http11Connections));
            incomplete |= peak is null or 0 || run.Failed > 0;
            report.AppendLine(FormattableString.Invariant(
                $"| {bytes} | {concurrency} | {repeat} | {run.RatePerSecond:F1} | {run.P50Milliseconds:F3} | {run.P99Milliseconds:F3} | {run.Resources?.CpuMillisecondsPerRequest:F3} | {run.Resources?.PeakWorkingSetBytes / 1048576:F2} | {peak} | {run.Failed} |"));
        }
        await File.WriteAllTextAsync(Path.Combine(options.OutputDirectory, "transport.json"),
            JsonSerializer.Serialize(new { started, finished = DateTimeOffset.UtcNow, protocol, options, runs }, JsonOptions));
        await File.WriteAllTextAsync(Path.Combine(options.OutputDirectory, "summary.md"), report.ToString());
        Console.WriteLine(report);
        return incomplete ? 1 : 0;
    }

    private static async Task EnsureReadyAsync(HttpClient client, RunnerOptions options)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        await WaitUntilAsync(
            async () => await IsSuccessAsync(client, new Uri(options.SlimFaasUrl, "ready"), timeout.Token),
            TimeSpan.FromMilliseconds(500),
            "SlimFaas entrypoint did not become ready within 180 seconds.",
            timeout.Token);
        await WaitUntilAsync(
            async () => await IsSuccessAsync(client, new Uri(options.DirectUrl, "health"), timeout.Token),
            TimeSpan.FromMilliseconds(250),
            "The direct benchmark target did not become ready within 180 seconds.",
            timeout.Token);
        await WaitUntilAsync(
            async () =>
            {
                FunctionStatusDto? status = await GetFunctionStatusAsync(
                    client,
                    options.SlimFaasUrl,
                    options.Function,
                    timeout.Token);
                return status is { NumberReady: > 0 };
            },
            TimeSpan.FromMilliseconds(250),
            $"Function '{options.Function}' did not become ready within 180 seconds.",
            timeout.Token);

        // Let topology and Raft synchronization settle before collecting latency samples.
        await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token);
    }

    private static async Task<LatencyCaseData> RunLatencyCaseAsync(
        HttpClient client,
        RunnerOptions options,
        string mode,
        byte[] payload,
        int concurrency,
        int repetition)
    {
        Uri uri = mode switch
        {
            "transport" => new Uri(options.SlimFaasUrl, $"function/{options.Function}/echo?delayMs={options.DelayMilliseconds}"),
            "direct" => new Uri(options.DirectUrl, "echo"),
            "sync" => new Uri(options.SlimFaasUrl, $"function/{options.Function}/echo"),
            "async" => new Uri(options.SlimFaasUrl, $"async-function/{options.Function}/echo"),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null)
        };

        if (options.WarmupSeconds > 0)
        {
            await ExecuteTimedLoadAsync(
                client,
                uri,
                mode,
                payload,
                concurrency,
                TimeSpan.FromSeconds(options.WarmupSeconds),
                repetition,
                runId: null,
                samples: null);
            if (mode == "async")
                await WaitForQueueToDrainAsync(client, options.NodeUrls, options.Function, options.AsyncDrainTimeout);
        }

        string? runId = mode == "async"
            ? $"async-{payload.Length}-{concurrency}-{repetition}-{Guid.NewGuid():N}"
            : null;
        await using ClusterResourceMonitor? clusterResources = mode == "async"
            ? await ClusterResourceMonitor.StartAsync(client, options.NodeUrls)
            : null;
        await using var loadMonitor = await ClusterResourceMonitor.StartAsync(client, options.NodeUrls, diagnostics: false);
        long deliveryStarted = Stopwatch.GetTimestamp();
        var runSamples = new ConcurrentQueue<RequestSample>();
        TimeSpan elapsed = await ExecuteTimedLoadAsync(
            client,
            uri,
            mode,
            payload,
            concurrency,
            TimeSpan.FromSeconds(options.DurationSeconds),
            repetition,
            runId,
            runSamples);
        AsyncResourceUsage? loadResources = await loadMonitor.CompleteAsync(runSamples.LongCount(sample => sample.Success));
        RequestSample[] snapshot = runSamples.ToArray();
        double[] successful = snapshot
            .Where(sample => sample.Success)
            .Select(sample => sample.LatencyMilliseconds)
            .Order()
            .ToArray();
        long failed = snapshot.LongLength - successful.LongLength;

        var resources = loadResources is null ? null : new ProcessResourceUsage(
            loadResources.CpuSeconds!.Value, loadResources.CpuMillisecondsPerMessage!.Value,
            loadResources.PeakWorkingSetBytes!.Value, loadResources);
        TargetObservationSummary? asyncDelivery = null;
        AsyncResourceUsage? asyncResources = null;
        var asyncMissing = 0;
        var asyncDuplicates = 0;
        if (mode == "async" && runId is not null)
        {
            asyncDelivery = await WaitForAsyncDeliveryAsync(
                client,
                options.DirectUrl,
                runId,
                checked((int)successful.LongLength),
                options.AsyncDrainTimeout);
            await WaitForQueueToDrainAsync(client, options.NodeUrls, options.Function, options.AsyncDrainTimeout);
            asyncMissing = Math.Max(0, checked((int)successful.LongLength) - asyncDelivery.UniqueCount);
            asyncDuplicates = asyncDelivery.DuplicateCount;
        }

        double deliverySeconds = Stopwatch.GetElapsedTime(deliveryStarted).TotalSeconds;
        if (clusterResources is not null)
            asyncResources = await clusterResources.CompleteAsync(successful.LongLength);
        if (runId is not null)
        {
            using HttpResponseMessage _ = await client.DeleteAsync(new Uri(options.DirectUrl, $"benchmark/observations/{runId}"));
        }

        var result = new LatencyRunResult(
            mode,
            payload.Length,
            concurrency,
            repetition,
            successful.LongLength,
            failed,
            elapsed.TotalSeconds,
            successful.LongLength / Math.Max(0.001, elapsed.TotalSeconds),
            Statistics.Percentile(successful, 0.50),
            Statistics.Percentile(successful, 0.95),
            Statistics.Percentile(successful, 0.99),
            successful.Length == 0 ? 0 : successful[^1],
            asyncDelivery,
            successful.Length == 0 ? 0 : successful.Average(),
            asyncMissing,
            asyncDuplicates,
            asyncResources,
            Resources: resources,
            CompletionWindowSeconds: mode == "async" ? deliverySeconds : null,
            DrainSeconds: mode == "async" ? Math.Max(0, deliverySeconds - elapsed.TotalSeconds) : null);
        return new LatencyCaseData(result, snapshot);
    }

    internal static double ReadRequiredMetric(string metrics, string name)
        => ClusterResourceMonitor.ReadRequiredMetric(metrics, name);

    private static async Task<TimeSpan> ExecuteTimedLoadAsync(
        HttpClient client,
        Uri uri,
        string mode,
        byte[] payload,
        int concurrency,
        TimeSpan duration,
        int repetition,
        string? runId,
        ConcurrentQueue<RequestSample>? samples)
    {
        long started = Stopwatch.GetTimestamp();
        long deadline = started + (long)(duration.TotalSeconds * Stopwatch.Frequency);
        Task[] workers = Enumerable.Range(0, concurrency)
            .Select(_ => Task.Run(async () =>
            {
                while (Stopwatch.GetTimestamp() < deadline)
                {
                    long requestStarted = Stopwatch.GetTimestamp();
                    try
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
                        {
                            Content = new ByteArrayContent(payload)
                        };
                        if (mode == "transport")
                        {
                            request.Version = client.DefaultRequestVersion;
                            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
                            request.Headers.Add(BenchmarkTarget.ProtocolHeader, "observe");
                        }
                        request.Content.Headers.ContentType =
                            new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                        if (runId is not null)
                        {
                            string requestId = Guid.NewGuid().ToString("N");
                            request.Headers.TryAddWithoutValidation(BenchmarkTarget.RunIdHeader, runId);
                            request.Headers.TryAddWithoutValidation(BenchmarkTarget.RequestIdHeader, requestId);
                            request.Headers.TryAddWithoutValidation(
                                BenchmarkTarget.SentTicksHeader,
                                DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture));
                        }

                        using HttpResponseMessage response = await client.SendAsync(
                            request,
                            HttpCompletionOption.ResponseHeadersRead);
                        await response.Content.CopyToAsync(Stream.Null);
                        if (mode == "transport" && (response.Version != client.DefaultRequestVersion ||
                            !response.Headers.TryGetValues(BenchmarkTarget.ProtocolHeader, out var observed) ||
                            observed.Single() != (client.DefaultRequestVersion.Major == 2 ? "HTTP/2" : "HTTP/1.1")))
                            throw new HttpRequestException("The observed HTTP versions do not match the transport profile.");
                        if (!response.IsSuccessStatusCode)
                        {
                            throw new HttpRequestException(
                                $"HTTP {(int)response.StatusCode} ({response.StatusCode}) from {uri}");
                        }

                        samples?.Enqueue(new RequestSample(
                            mode,
                            payload.Length,
                            concurrency,
                            repetition,
                            true,
                            Stopwatch.GetElapsedTime(requestStarted).TotalMilliseconds,
                            null,
                            request.Headers.TryGetValues(BenchmarkTarget.RequestIdHeader, out var ids)
                                ? ids.Single()
                                : null));
                    }
                    catch (Exception exception)
                    {
                        samples?.Enqueue(new RequestSample(
                            mode,
                            payload.Length,
                            concurrency,
                            repetition,
                            false,
                            Stopwatch.GetElapsedTime(requestStarted).TotalMilliseconds,
                            exception.Message));
                    }
                }
            }))
            .ToArray();

        await Task.WhenAll(workers);
        return Stopwatch.GetElapsedTime(started);
    }

    private static async Task<TargetObservationSummary> WaitForAsyncDeliveryAsync(
        HttpClient client,
        Uri directUrl,
        string runId,
        int expected,
        TimeSpan timeout)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        TargetObservationSummary latest = TargetObservationSummary.Empty(runId);
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                latest = await client.GetFromJsonAsync<TargetObservationSummary>(
                             new Uri(directUrl, $"benchmark/observations/{runId}"),
                             JsonOptions,
                             cancellation.Token) ?? TargetObservationSummary.Empty(runId);
                int uniqueCount = latest.UniqueCount > 0 ? latest.UniqueCount : latest.Count;
                if (uniqueCount >= expected)
                    return latest;
                await Task.Delay(100, cancellation.Token);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }

        throw new TimeoutException(
            $"Async run '{runId}' delivered {latest.UniqueCount}/{expected} unique messages " +
            $"({latest.Count} total, {latest.DuplicateCount} duplicates) after {timeout.TotalSeconds:F0}s.");
    }

    internal static async Task WaitForQueueToDrainAsync(
        HttpClient client,
        IReadOnlyList<Uri> nodeUrls,
        string function,
        TimeSpan timeout)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        var stableZeros = 0;
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                QueueDepth depth = await GetQueueDepthAsync(client, nodeUrls, function, cancellation.Token);
                stableZeros = depth.HasValue && depth.Total <= 0 ? stableZeros + 1 : 0;
                if (stableZeros >= 2)
                    return;
                await Task.Delay(250, cancellation.Token);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        throw new TimeoutException($"Queue for '{function}' did not drain after {timeout.TotalSeconds:F0}s.");
    }

    private static LatencyAggregateResult[] AggregateLatency(
        IReadOnlyList<LatencyRunResult> runs)
    {
        return runs.GroupBy(run => new { run.Mode, run.PayloadBytes, run.Concurrency })
            .OrderBy(group => group.Key.PayloadBytes)
            .ThenBy(group => group.Key.Concurrency)
            .ThenBy(group => group.Key.Mode, StringComparer.Ordinal)
            .Select(group =>
            {
                LatencyRunResult[] groupedRuns = group.ToArray();
                TargetObservationSummary[] asyncDeliveries = group
                    .Select(run => run.AsyncDelivery)
                    .Where(summary => summary is not null)
                    .Cast<TargetObservationSummary>()
                    .ToArray();
                return new LatencyAggregateResult(
                    group.Key.Mode,
                    group.Key.PayloadBytes,
                    group.Key.Concurrency,
                    groupedRuns.Length,
                    group.Sum(run => run.Completed),
                    group.Sum(run => run.Failed),
                    group.Average(run => run.RatePerSecond),
                    Statistics.Median(groupedRuns.Select(run => run.P50Milliseconds)),
                    Statistics.Median(groupedRuns.Select(run => run.P95Milliseconds)),
                    Statistics.Median(groupedRuns.Select(run => run.P99Milliseconds)),
                    groupedRuns.Max(run => run.MaxMilliseconds),
                    AsyncMedian(asyncDeliveries, summary => summary.ArrivalP50Milliseconds),
                    AsyncMedian(asyncDeliveries, summary => summary.ArrivalP95Milliseconds),
                    AsyncMedian(asyncDeliveries, summary => summary.ArrivalP99Milliseconds),
                    AsyncMedian(asyncDeliveries, summary => summary.CompletionP50Milliseconds),
                    AsyncMedian(asyncDeliveries, summary => summary.CompletionP95Milliseconds),
                    AsyncMedian(asyncDeliveries, summary => summary.CompletionP99Milliseconds),
                    asyncDeliveries.Length == 0 ? null : asyncDeliveries.Sum(summary => summary.Count),
                    Statistics.Median(groupedRuns.Select(run => run.MeanMilliseconds)),
                    AsyncMedian(asyncDeliveries, summary => summary.ArrivalMeanMilliseconds),
                    AsyncMedian(asyncDeliveries, summary => summary.CompletionMeanMilliseconds),
                    groupedRuns.Sum(run => run.AsyncMissing),
                    groupedRuns.Sum(run => run.AsyncDuplicates),
                    MedianNullable(groupedRuns.Select(run => run.AsyncResources?.CpuMillisecondsPerMessage)),
                    MedianNullable(groupedRuns.Select(run => run.AsyncResources?.RaftEntriesPerMessage)),
                    MedianNullable(groupedRuns.Select(run => run.AsyncResources?.PeakWorkingSetBytes)));
            })
            .ToArray();
    }

    private static double? AsyncMedian(
        TargetObservationSummary[] values,
        Func<TargetObservationSummary, double> selector) =>
        values.Length == 0 ? null : Statistics.Median(values.Select(selector));

    private static double? MedianNullable(IEnumerable<double?> values)
    {
        double[] snapshot = values.Where(value => value.HasValue).Select(value => value!.Value).ToArray();
        return snapshot.Length == 0 ? null : Statistics.Median(snapshot);
    }

    private static SyncOverheadResult[] ComputeSyncOverhead(
        IReadOnlyList<LatencyAggregateResult> latency)
    {
        return latency.Where(result => result.Mode == "direct")
            .Select(direct =>
            {
                LatencyAggregateResult sync = latency.Single(result =>
                    result.Mode == "sync" &&
                    result.PayloadBytes == direct.PayloadBytes &&
                    result.Concurrency == direct.Concurrency);
                return new SyncOverheadResult(
                    direct.PayloadBytes,
                    direct.Concurrency,
                    direct.P50Milliseconds,
                    sync.P50Milliseconds,
                    sync.P50Milliseconds - direct.P50Milliseconds,
                    Statistics.PercentDelta(direct.P50Milliseconds, sync.P50Milliseconds),
                    direct.P95Milliseconds,
                    sync.P95Milliseconds,
                    sync.P95Milliseconds - direct.P95Milliseconds,
                    Statistics.PercentDelta(direct.P95Milliseconds, sync.P95Milliseconds),
                    direct.P99Milliseconds,
                    sync.P99Milliseconds,
                    sync.P99Milliseconds - direct.P99Milliseconds,
                    Statistics.PercentDelta(direct.P99Milliseconds, sync.P99Milliseconds),
                    direct.MeanRatePerSecond,
                    sync.MeanRatePerSecond,
                    direct.MeanRatePerSecond <= 0 ? 0 : sync.MeanRatePerSecond / direct.MeanRatePerSecond);
            })
            .OrderBy(result => result.PayloadBytes)
            .ThenBy(result => result.Concurrency)
            .ToArray();
    }

    private static async Task<IReadOnlyList<AsyncWorkloadResult>> RunFocusedAsyncWorkloadsAsync(
        HttpClient client,
        RunnerOptions options)
    {
        var results = new List<AsyncWorkloadResult>(options.Repetitions * 2);
        byte[] payload = CreatePayload(4 * 1024);
        for (var repetition = 1; repetition <= options.Repetitions; repetition++)
        {
            Console.WriteLine(
                $"Async paced messages={options.AsyncPacedMessages} interval={options.AsyncPacedIntervalMilliseconds}ms repetition={repetition}/{options.Repetitions}");
            results.Add(await RunFixedAsyncWorkloadAsync(
                client,
                options,
                "paced",
                payload,
                concurrency: 1,
                options.AsyncPacedMessages,
                options.AsyncPacedIntervalMilliseconds,
                repetition));

            Console.WriteLine(
                $"Async burst messages={options.AsyncBurstMessages} concurrency={options.AsyncBurstConcurrency} repetition={repetition}/{options.Repetitions}");
            results.Add(await RunFixedAsyncWorkloadAsync(
                client,
                options,
                "burst",
                payload,
                options.AsyncBurstConcurrency,
                options.AsyncBurstMessages,
                intervalMilliseconds: 0,
                repetition));
        }

        return results;
    }

    private static async Task<AsyncWorkloadResult> RunFixedAsyncWorkloadAsync(
        HttpClient client,
        RunnerOptions options,
        string loadShape,
        byte[] payload,
        int concurrency,
        int messages,
        int intervalMilliseconds,
        int repetition)
    {
        await WaitForQueueToDrainAsync(client, options.NodeUrls, options.Function, options.AsyncDrainTimeout);
        string runId = $"async-{loadShape}-{repetition}-{Guid.NewGuid():N}";
        Uri uri = new(options.SlimFaasUrl, $"async-function/{options.Function}/echo");
        var samples = new ConcurrentQueue<RequestSample>();
        await using var resourceMonitor = await ClusterResourceMonitor.StartAsync(client, options.NodeUrls);
        await using var loadMonitor = await ClusterResourceMonitor.StartAsync(client, options.NodeUrls, diagnostics: false);
        long started = Stopwatch.GetTimestamp();

        if (intervalMilliseconds > 0)
        {
            for (var index = 0; index < messages; index++)
            {
                samples.Enqueue(await SendOneAsync(
                    client, uri, loadShape, payload, concurrency, repetition, runId));
                if (index + 1 < messages)
                    await Task.Delay(intervalMilliseconds);
            }
        }
        else
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, messages),
                new ParallelOptions { MaxDegreeOfParallelism = concurrency },
                async (_, _) => samples.Enqueue(await SendOneAsync(
                    client, uri, loadShape, payload, concurrency, repetition, runId)));
        }

        TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
        RequestSample[] snapshot = samples.ToArray();
        double[] successful = snapshot
            .Where(sample => sample.Success)
            .Select(sample => sample.LatencyMilliseconds)
            .Order()
            .ToArray();
        int failed = snapshot.Length - successful.Length;
        AsyncResourceUsage? loadResources = await loadMonitor.CompleteAsync(successful.LongLength);
        TargetObservationSummary delivery = successful.Length == 0
            ? TargetObservationSummary.Empty(runId)
            : await WaitForAsyncDeliveryAsync(
                client, options.DirectUrl, runId, successful.Length, options.AsyncDrainTimeout);
        await WaitForQueueToDrainAsync(client, options.NodeUrls, options.Function, options.AsyncDrainTimeout);
        double completionSeconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
        AsyncResourceUsage? resources = await resourceMonitor.CompleteAsync(successful.LongLength);
        using HttpResponseMessage _ = await client.DeleteAsync(
            new Uri(options.DirectUrl, $"benchmark/observations/{runId}"));

        return new AsyncWorkloadResult(
            loadShape,
            payload.Length,
            concurrency,
            repetition,
            messages,
            successful.Length,
            failed,
            Math.Max(0, successful.Length - delivery.UniqueCount),
            delivery.DuplicateCount,
            elapsed.TotalSeconds,
            successful.Length / Math.Max(0.001, elapsed.TotalSeconds),
            successful.Length == 0 ? 0 : successful.Average(),
            Statistics.Percentile(successful, 0.50),
            Statistics.Percentile(successful, 0.95),
            Statistics.Percentile(successful, 0.99),
            delivery,
            resources, completionSeconds, Math.Max(0, completionSeconds - elapsed.TotalSeconds), loadResources);
    }

    private static async Task<RequestSample> SendOneAsync(
        HttpClient client,
        Uri uri,
        string mode,
        byte[] payload,
        int concurrency,
        int repetition,
        string runId)
    {
        string requestId = Guid.NewGuid().ToString("N");
        long requestStarted = Stopwatch.GetTimestamp();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new ByteArrayContent(payload)
            };
            request.Content.Headers.ContentType =
                new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            request.Headers.TryAddWithoutValidation(BenchmarkTarget.RunIdHeader, runId);
            request.Headers.TryAddWithoutValidation(BenchmarkTarget.RequestIdHeader, requestId);
            request.Headers.TryAddWithoutValidation(
                BenchmarkTarget.SentTicksHeader,
                DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture));

            using HttpResponseMessage response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead);
            await response.Content.CopyToAsync(Stream.Null);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"HTTP {(int)response.StatusCode} ({response.StatusCode}) from {uri}");
            }

            return new RequestSample(
                mode,
                payload.Length,
                concurrency,
                repetition,
                true,
                Stopwatch.GetElapsedTime(requestStarted).TotalMilliseconds,
                null,
                requestId);
        }
        catch (Exception exception)
        {
            return new RequestSample(
                mode,
                payload.Length,
                concurrency,
                repetition,
                false,
                Stopwatch.GetElapsedTime(requestStarted).TotalMilliseconds,
                exception.Message,
                requestId);
        }
    }

    internal static double ParseMetric(string metrics, string metricName)
    {
        foreach (string line in metrics.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.StartsWith(metricName + " ", StringComparison.Ordinal))
                continue;
            ReadOnlySpan<char> raw = line.AsSpan(metricName.Length + 1).Trim();
            return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                ? value
                : double.NaN;
        }
        return double.NaN;
    }

    private static async Task<ScaleResult> RunScaleBenchmarkAsync(
        HttpClient client,
        RunnerOptions options,
        List<ScaleTimelineSample> timeline)
    {
        using var waitForZero = new CancellationTokenSource(options.ScaleTimeout);
        await WaitUntilAsync(
            async () =>
            {
                (int requested, int ready) = await GetMaximumFunctionStatusAsync(
                    client,
                    options.NodeUrls,
                    options.ScaleFunction,
                    waitForZero.Token);
                return requested == 0 && ready == 0;
            },
            TimeSpan.FromMilliseconds(250),
            $"Scale function '{options.ScaleFunction}' did not reach zero before the burst.",
            waitForZero.Token);

        byte[] payload = CreatePayload(256);
        Uri scaleUri = new(options.SlimFaasUrl,
            $"async-function/{options.ScaleFunction}/work?delayMs=250");
        long started = Stopwatch.GetTimestamp();
        Task<BurstResult> burstTask = RunBurstAsync(
            client,
            scaleUri,
            payload,
            options.ScaleMessages,
            options.ScaleConcurrency,
            started);

        double? requestedOne = null;
        double? readyOne = null;
        double? requestedTarget = null;
        double? readyTarget = null;
        double? drained = null;
        double peakQueue = 0;
        bool sawPositiveQueue = false;
        bool timedOut = false;
        using var timeout = new CancellationTokenSource(options.ScaleTimeout);

        try
        {
            while (!timeout.IsCancellationRequested)
            {
                double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                Task<(int Requested, int Ready)> statusTask = GetMaximumFunctionStatusAsync(
                    client,
                    options.NodeUrls,
                    options.ScaleFunction,
                    timeout.Token);
                Task<QueueDepth> queueTask = GetQueueDepthAsync(
                    client,
                    options.NodeUrls,
                    options.ScaleFunction,
                    timeout.Token);
                await Task.WhenAll(statusTask, queueTask);
                (int requested, int ready) = await statusTask;
                QueueDepth queue = await queueTask;
                timeline.Add(new ScaleTimelineSample(
                    elapsed,
                    requested,
                    ready,
                    queue.Ready,
                    queue.InFlight,
                    queue.Retry));

                if (requested >= 1 && requestedOne is null)
                    requestedOne = elapsed;
                if (ready >= 1 && readyOne is null)
                    readyOne = elapsed;
                if (requested >= options.ScaleTargetReplicas && requestedTarget is null)
                    requestedTarget = elapsed;
                if (ready >= options.ScaleTargetReplicas && readyTarget is null)
                    readyTarget = elapsed;
                if (queue.Ready is { } readyQueue)
                    peakQueue = Math.Max(peakQueue, readyQueue);
                if (queue.HasValue && queue.Total > 0)
                    sawPositiveQueue = true;
                if (burstTask.IsCompleted && sawPositiveQueue && queue.HasValue && queue.Total <= 0)
                    drained ??= elapsed;

                if (burstTask.IsCompleted && readyTarget.HasValue && drained.HasValue)
                    break;
                await Task.Delay(100, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            timedOut = true;
        }

        if (!burstTask.IsCompleted)
        {
            try
            {
                await burstTask.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                timedOut = true;
            }
        }
        BurstResult burst = burstTask.IsCompletedSuccessfully
            ? await burstTask
            : new BurstResult(0, options.ScaleMessages, null, Stopwatch.GetElapsedTime(started).TotalMilliseconds);

        return new ScaleResult(
            options.ScaleMessages,
            options.ScaleConcurrency,
            options.ScaleTargetReplicas,
            burst.Accepted,
            burst.Failed,
            burst.FirstAcceptedMilliseconds,
            burst.AllAcceptedMilliseconds,
            requestedOne,
            readyOne,
            requestedTarget,
            readyTarget,
            drained,
            peakQueue,
            timedOut || !readyTarget.HasValue || !drained.HasValue);
    }

    private static async Task<BurstResult> RunBurstAsync(
        HttpClient client,
        Uri uri,
        byte[] payload,
        int messages,
        int concurrency,
        long benchmarkStarted)
    {
        long accepted = 0;
        long failed = 0;
        long firstAcceptedTimestamp = long.MaxValue;
        await Parallel.ForEachAsync(
            Enumerable.Range(0, messages),
            new ParallelOptions { MaxDegreeOfParallelism = concurrency },
            async (_, cancellationToken) =>
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, uri)
                    {
                        Content = new ByteArrayContent(payload)
                    };
                    request.Content.Headers.ContentType =
                        new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                    using HttpResponseMessage response = await client.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        cancellationToken);
                    await response.Content.CopyToAsync(Stream.Null, cancellationToken);
                    if (response.StatusCode != HttpStatusCode.Accepted)
                        throw new HttpRequestException($"Expected HTTP 202, received {(int)response.StatusCode}.");
                    Interlocked.Increment(ref accepted);
                    UpdateMinimum(ref firstAcceptedTimestamp, Stopwatch.GetTimestamp());
                }
                catch
                {
                    Interlocked.Increment(ref failed);
                }
            });

        double? firstAccepted = firstAcceptedTimestamp == long.MaxValue
            ? null
            : Stopwatch.GetElapsedTime(benchmarkStarted, firstAcceptedTimestamp).TotalMilliseconds;
        return new BurstResult(
            checked((int)accepted),
            checked((int)failed),
            firstAccepted,
            Stopwatch.GetElapsedTime(benchmarkStarted).TotalMilliseconds);
    }

    private static void UpdateMinimum(ref long target, long value)
    {
        long current = Volatile.Read(ref target);
        while (value < current)
        {
            long observed = Interlocked.CompareExchange(ref target, value, current);
            if (observed == current)
                return;
            current = observed;
        }
    }

    private static async Task<(int Requested, int Ready)> GetMaximumFunctionStatusAsync(
        HttpClient client,
        IReadOnlyList<Uri> nodeUrls,
        string function,
        CancellationToken cancellationToken)
    {
        FunctionStatusDto?[] statuses = await Task.WhenAll(nodeUrls.Select(node =>
            GetFunctionStatusAsync(client, node, function, cancellationToken)));
        FunctionStatusDto[] available = statuses.Where(status => status is not null)
            .Cast<FunctionStatusDto>()
            .ToArray();
        return available.Length == 0
            ? (0, 0)
            : (available.Max(status => status.NumberRequested), available.Max(status => status.NumberReady));
    }

    private static async Task<FunctionStatusDto?> GetFunctionStatusAsync(
        HttpClient client,
        Uri baseUri,
        string function,
        CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage response = await client.GetAsync(
                new Uri(baseUri, $"status-function/{function}"),
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;
            return await response.Content.ReadFromJsonAsync<FunctionStatusDto>(JsonOptions, cancellationToken);
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    internal static async Task<QueueDepth> GetQueueDepthAsync(
        HttpClient client,
        IReadOnlyList<Uri> nodeUrls,
        string function,
        CancellationToken cancellationToken)
    {
        QueueDepth[] depths = await Task.WhenAll(nodeUrls.Select(node =>
            GetNodeQueueDepthAsync(client, node, function, cancellationToken)));
        if (depths.Length == 0 || depths.Any(depth => depth.Ready is not >= 0 || depth.InFlight is not >= 0 || depth.Retry is not >= 0))
            return new QueueDepth(null, null, null);
        return new QueueDepth(
            MaxNullable(depths.Select(depth => depth.Ready)),
            MaxNullable(depths.Select(depth => depth.InFlight)),
            MaxNullable(depths.Select(depth => depth.Retry)));
    }

    private static async Task<QueueDepth> GetNodeQueueDepthAsync(
        HttpClient client,
        Uri nodeUrl,
        string function,
        CancellationToken cancellationToken)
    {
        try
        {
            string metrics = await client.GetStringAsync(new Uri(nodeUrl, "metrics"), cancellationToken);
            return new QueueDepth(
                ParseMetric(metrics, "slimfaas_function_queue_ready_items", function),
                ParseMetric(metrics, "slimfaas_function_queue_in_flight_items", function),
                ParseMetric(metrics, "slimfaas_function_queue_retry_pending_items", function));
        }
        catch (HttpRequestException)
        {
            return new QueueDepth(null, null, null);
        }
    }

    private static double? ParseMetric(string metrics, string metricName, string function)
    {
        string functionLabel = $"function=\"{function}\"";
        foreach (ReadOnlySpan<char> line in metrics.AsSpan().EnumerateLines())
        {
            if (!line.StartsWith(metricName, StringComparison.Ordinal) ||
                !line.Contains(functionLabel, StringComparison.Ordinal))
            {
                continue;
            }

            int separator = line.LastIndexOf(' ');
            if (separator >= 0 &&
                double.TryParse(line[(separator + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            {
                return value;
            }
        }
        return null;
    }

    private static double? MaxNullable(IEnumerable<double?> values)
    {
        double[] present = values.Where(value => value.HasValue).Select(value => value!.Value).ToArray();
        return present.Length == 0 ? null : present.Max();
    }

    private static async Task<bool> IsSuccessAsync(HttpClient client, Uri uri, CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage response = await client.GetAsync(
                uri,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    private static async Task WaitUntilAsync(
        Func<Task<bool>> predicate,
        TimeSpan delay,
        string timeoutMessage,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (await predicate())
                    return;
                await Task.Delay(delay, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        throw new TimeoutException(timeoutMessage);
    }

    private static byte[] CreatePayload(int length)
    {
        var payload = new byte[length];
        for (var index = 0; index < payload.Length; index++)
            payload[index] = (byte)('a' + (index % 26));
        return payload;
    }

    private static async Task WriteArtifactsAsync(
        string outputDirectory,
        BenchmarkReport report,
        IReadOnlyList<ScaleTimelineSample> timeline)
    {
        string jsonPath = Path.Combine(outputDirectory, "results.json");
        await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(report, JsonOptions));
        await WriteScaleTimelineCsvAsync(Path.Combine(outputDirectory, "scaling-timeline.csv"), timeline);
        await File.WriteAllTextAsync(Path.Combine(outputDirectory, "summary.md"), BuildMarkdown(report));
    }

    private static async Task AppendSamplesCsvAsync(
        StreamWriter writer,
        IReadOnlyList<RequestSample> samples)
    {
        foreach (RequestSample sample in samples)
        {
            await writer.WriteLineAsync(string.Join(',',
                sample.Mode,
                sample.PayloadBytes.ToString(CultureInfo.InvariantCulture),
                sample.Concurrency.ToString(CultureInfo.InvariantCulture),
                sample.Repetition.ToString(CultureInfo.InvariantCulture),
                sample.Success ? "true" : "false",
                sample.LatencyMilliseconds.ToString("F6", CultureInfo.InvariantCulture),
                EscapeCsv(sample.Error),
                EscapeCsv(sample.RequestId)));
        }
        await writer.FlushAsync();
    }

    private static async Task WriteScaleTimelineCsvAsync(
        string path,
        IReadOnlyList<ScaleTimelineSample> timeline)
    {
        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteLineAsync(
            "elapsed_ms,requested_replicas,ready_replicas,queue_ready,queue_in_flight,queue_retry");
        foreach (ScaleTimelineSample sample in timeline)
        {
            await writer.WriteLineAsync(string.Join(',',
                sample.ElapsedMilliseconds.ToString("F3", CultureInfo.InvariantCulture),
                sample.RequestedReplicas.ToString(CultureInfo.InvariantCulture),
                sample.ReadyReplicas.ToString(CultureInfo.InvariantCulture),
                NullableCsv(sample.ReadyQueue),
                NullableCsv(sample.InFlightQueue),
                NullableCsv(sample.RetryQueue)));
        }
    }

    private static string FormatCompleteResource(IEnumerable<double?> values, double divisor, string unit)
    {
        double?[] samples = values.ToArray();
        if (samples.Length == 0 || samples.Any(value => value is null || value <= 0 || !double.IsFinite(value.Value)))
            return "unavailable";
        double median = Statistics.Median(samples.Select(value => value!.Value));
        return string.Create(CultureInfo.InvariantCulture, $"{median / divisor:F3} {unit}");
    }

    private static string BuildMarkdown(BenchmarkReport report)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# SlimFaas local latency and scaling benchmark");
        builder.AppendLine();
        builder.AppendLine(CultureInfo.InvariantCulture, $"Generated at `{report.FinishedAtUtc:O}` on `{report.OperatingSystem}` with `{report.Framework}`.");
        builder.AppendLine();
        builder.AppendLine("## Runtime process resources");
        builder.AppendLine();
        builder.AppendLine("CPU and sampled peak working set are summed across all configured runtime nodes, excluding the local supervisor, target and load generator. Direct-route rows measure idle runtime activity, not target CPU. Sampling is every 500 ms; async CPU/RAM include queue drain. CPU/unit and RAM are medians across repetitions; throughput is the mean of per-repetition rates. Async throughput counts HTTP 202 accepts during load, not completed deliveries. Missing resource evidence in any repetition is unavailable. This descriptive table does not establish non-regression; retain source/build manifests and comparison verdicts with it.");
        builder.AppendLine();
        builder.AppendLine("| mode | payload | concurrency | repetitions | throughput | CPU/unit | sampled peak RAM | failed | missing/duplicates |");
        builder.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var group in report.LatencyRuns.GroupBy(run => (run.Mode, run.PayloadBytes, run.Concurrency)))
        {
            bool async = group.Key.Mode == "async";
            string cpu = FormatCompleteResource(group.Select(run => async
                ? run.AsyncResources?.CpuMillisecondsPerMessage : run.Resources?.CpuMillisecondsPerRequest), 1, "ms");
            string workingSet = FormatCompleteResource(group.Select(run => async
                ? run.AsyncResources?.PeakWorkingSetBytes : run.Resources?.PeakWorkingSetBytes), 1024 * 1024, "MiB");
            builder.AppendLine(FormattableString.Invariant(
                $"| {group.Key.Mode} | {FormatBytes(group.Key.PayloadBytes)} | {group.Key.Concurrency} | {group.Count()} | {group.Average(run => run.RatePerSecond):F1} {(async ? "accepted msg/s" : "req/s")} | {cpu} | {workingSet} | {group.Sum(run => run.Failed)} | {group.Sum(run => run.AsyncMissing)}/{group.Sum(run => run.AsyncDuplicates)} |"));
        }
        builder.AppendLine();
        builder.AppendLine("## Synchronous overhead");
        builder.AppendLine();
        builder.AppendLine("| payload | concurrency | direct p50 | SlimFaas p50 | added p50 | direct p95 | SlimFaas p95 | added p95 | direct p99 | SlimFaas p99 | added p99 | rate ratio |");
        builder.AppendLine("|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (SyncOverheadResult row in report.SyncOverhead)
        {
            builder.AppendLine(FormattableString.Invariant(
                $"| {FormatBytes(row.PayloadBytes)} | {row.Concurrency} | {row.DirectP50Milliseconds:F3} ms | {row.SlimFaasP50Milliseconds:F3} ms | {row.AddedP50Milliseconds:+0.000;-0.000;0.000} ms ({row.AddedP50Percent:+0.0;-0.0;0.0}%) | {row.DirectP95Milliseconds:F3} ms | {row.SlimFaasP95Milliseconds:F3} ms | {row.AddedP95Milliseconds:+0.000;-0.000;0.000} ms ({row.AddedP95Percent:+0.0;-0.0;0.0}%) | {row.DirectP99Milliseconds:F3} ms | {row.SlimFaasP99Milliseconds:F3} ms | {row.AddedP99Milliseconds:+0.000;-0.000;0.000} ms ({row.AddedP99Percent:+0.0;-0.0;0.0}%) | {row.RateRatio:P1} |"));
        }

        builder.AppendLine();
        builder.AppendLine("## Asynchronous ingress and delivery");
        builder.AppendLine();
        builder.AppendLine("The HTTP columns measure client-to-202 enqueue latency. Target columns measure client send to handler arrival and completion.");
        builder.AppendLine();
        builder.AppendLine("| payload | concurrency | accepted | failed | missing | duplicates | rate | HTTP mean | HTTP p50 | HTTP p95 | HTTP p99 | arrival mean | arrival p50 | arrival p95 | arrival p99 | CPU/msg | Raft/msg |");
        builder.AppendLine("|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (LatencyAggregateResult row in report.Latency.Where(result => result.Mode == "async"))
        {
            builder.AppendLine(FormattableString.Invariant(
                $"| {FormatBytes(row.PayloadBytes)} | {row.Concurrency} | {row.Completed} | {row.Failed} | {row.AsyncMissing} | {row.AsyncDuplicates} | {row.MeanRatePerSecond:F1}/s | {row.MeanMilliseconds:F3} ms | {row.P50Milliseconds:F3} ms | {row.P95Milliseconds:F3} ms | {row.P99Milliseconds:F3} ms | {FormatNullable(row.AsyncArrivalMeanMilliseconds)} | {FormatNullable(row.AsyncArrivalP50Milliseconds)} | {FormatNullable(row.AsyncArrivalP95Milliseconds)} | {FormatNullable(row.AsyncArrivalP99Milliseconds)} | {FormatNullable(row.AsyncCpuMillisecondsPerMessage)} | {FormatRatio(row.AsyncRaftEntriesPerMessage)} |"));
        }

        if (report.AsyncWorkloads is { Count: > 0 })
        {
            builder.AppendLine();
            builder.AppendLine("## Focused asynchronous workloads");
            builder.AppendLine();
            builder.AppendLine("| shape | repetition | messages | concurrency | failed | missing | duplicates | accepted msg/s | HTTP mean | HTTP p95 | arrival mean | arrival p95 | CPU/msg | sampled peak RAM | Raft/msg |");
            builder.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
            foreach (AsyncWorkloadResult row in report.AsyncWorkloads)
            {
                builder.AppendLine(FormattableString.Invariant(
                    $"| {row.LoadShape} | {row.Repetition} | {row.Requested} | {row.Concurrency} | {row.Failed} | {row.Missing} | {row.Duplicates} | {row.RatePerSecond:F1}/s | {row.MeanMilliseconds:F3} ms | {row.P95Milliseconds:F3} ms | {row.Delivery.ArrivalMeanMilliseconds:F3} ms | {row.Delivery.ArrivalP95Milliseconds:F3} ms | {FormatNullable(row.Resources?.CpuMillisecondsPerMessage)} | {FormatCompleteResource([row.Resources?.PeakWorkingSetBytes], 1024 * 1024, "MiB")} | {FormatRatio(row.Resources?.RaftEntriesPerMessage)} |"));
            }
        }

        ScaleResult scale = report.Scaling;
        builder.AppendLine();
        builder.AppendLine("## Scaling burst");
        builder.AppendLine();
        builder.AppendLine(CultureInfo.InvariantCulture, $"Burst: `{scale.Messages}` messages, concurrency `{scale.Concurrency}`, target `{scale.TargetReplicas}` replicas.");
        builder.AppendLine();
        builder.AppendLine("| milestone from first send | observed time |");
        builder.AppendLine("|---|---:|");
        builder.AppendLine(CultureInfo.InvariantCulture, $"| first HTTP 202 | {FormatNullable(scale.FirstAcceptedMilliseconds)} |");
        builder.AppendLine(FormattableString.Invariant(
            $"| all HTTP 202 responses | {scale.AllAcceptedMilliseconds:F3} ms |"));
        builder.AppendLine(CultureInfo.InvariantCulture, $"| desired replicas >= 1 | {FormatNullable(scale.RequestedOneMilliseconds)} |");
        builder.AppendLine(CultureInfo.InvariantCulture, $"| ready replicas >= 1 | {FormatNullable(scale.ReadyOneMilliseconds)} |");
        builder.AppendLine(CultureInfo.InvariantCulture, $"| desired replicas >= {scale.TargetReplicas} | {FormatNullable(scale.RequestedTargetMilliseconds)} |");
        builder.AppendLine(CultureInfo.InvariantCulture, $"| ready replicas >= {scale.TargetReplicas} | {FormatNullable(scale.ReadyTargetMilliseconds)} |");
        builder.AppendLine(CultureInfo.InvariantCulture, $"| queue drained | {FormatNullable(scale.QueueDrainedMilliseconds)} |");
        builder.AppendLine();
        builder.AppendLine(FormattableString.Invariant(
            $"Peak observed ready queue: `{scale.PeakReadyQueue:F0}`. Timed out: `{scale.TimedOut}`."));
        builder.AppendLine();
        builder.AppendLine("## Interpretation boundaries");
        builder.AppendLine();
        builder.AppendLine("- Direct and sync calls hit the exact same target process; their delta isolates the warm proxy path on this host.");
        builder.AppendLine("- Async delivery uses UTC timestamps across local processes and includes enqueue, queue wait, dispatch, and request-body transfer.");
        builder.AppendLine("- The async payload matrix includes 2 MiB, above SlimFaas' 1 MiB body-offload threshold.");
        builder.AppendLine("- Scaling uses native local processes. It measures SlimFaas decisions and process readiness, not Kubernetes scheduling or image pulls.");
        builder.AppendLine("- Function status endpoints have short caches; scaling milestones are observed values rather than internal nanosecond timestamps.");
        return builder.ToString();
    }

    private static void PrintSummary(
        IReadOnlyList<SyncOverheadResult> overhead,
        ScaleResult scaling,
        string outputDirectory)
    {
        Console.WriteLine();
        Console.WriteLine("payload,concurrency,added_p50_ms,added_p95_ms,added_p99_ms,rate_ratio");
        foreach (SyncOverheadResult row in overhead)
        {
            Console.WriteLine(FormattableString.Invariant(
                $"{row.PayloadBytes},{row.Concurrency},{row.AddedP50Milliseconds:F3},{row.AddedP95Milliseconds:F3},{row.AddedP99Milliseconds:F3},{row.RateRatio:F3}"));
        }
        Console.WriteLine(FormattableString.Invariant(
            $"Scaling: ready 1={FormatNullable(scaling.ReadyOneMilliseconds)}, ready {scaling.TargetReplicas}={FormatNullable(scaling.ReadyTargetMilliseconds)}, drained={FormatNullable(scaling.QueueDrainedMilliseconds)}"));
        Console.WriteLine($"Benchmark artifacts: {Path.GetFullPath(outputDirectory)}");
    }

    private static string FormatBytes(int bytes) => bytes switch
    {
        >= 1024 * 1024 when bytes % (1024 * 1024) == 0 => $"{bytes / (1024 * 1024)} MiB",
        >= 1024 when bytes % 1024 == 0 => $"{bytes / 1024} KiB",
        _ => $"{bytes} B"
    };

    private static string FormatNullable(double? value) =>
        value.HasValue ? FormattableString.Invariant($"{value.Value:F3} ms") : "not observed";

    private static string FormatRatio(double? value) =>
        value.HasValue ? value.Value.ToString("F4", CultureInfo.InvariantCulture) : "not observed";

    private static string NullableCsv(double? value) =>
        value?.ToString("F3", CultureInfo.InvariantCulture) ?? string.Empty;

    private static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        return $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private sealed record BurstResult(
        int Accepted,
        int Failed,
        double? FirstAcceptedMilliseconds,
        double AllAcceptedMilliseconds);

    internal static Stream CreateSamplesStream(string path, string format)
    {
        if (format is not ("csv" or "csv.gz"))
            throw new ArgumentException("--samples-format must be 'csv' or 'csv.gz'.", nameof(format));
        var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        try
        {
            return format == "csv.gz" ? new GZipStream(file, CompressionLevel.Fastest) : file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private sealed record RunnerOptions(
        Uri SlimFaasUrl,
        Uri DirectUrl,
        IReadOnlyList<Uri> NodeUrls,
        string Function,
        string ScaleFunction,
        int DurationSeconds,
        int WarmupSeconds,
        int Repetitions,
        IReadOnlyList<int> PayloadBytes,
        IReadOnlyList<int> Concurrency,
        TimeSpan AsyncDrainTimeout,
        int ScaleMessages,
        int ScaleConcurrency,
        int ScaleTargetReplicas,
        TimeSpan ScaleTimeout,
        string Profile,
        int AsyncPacedMessages,
        int AsyncPacedIntervalMilliseconds,
        int AsyncBurstMessages,
        int AsyncBurstConcurrency,
        string OutputDirectory,
        string SamplesFormat,
        int DelayMilliseconds)
    {
        public static RunnerOptions Parse(CommandArguments arguments)
        {
            Uri slimFaasUrl = ParseBaseUri(arguments.Get("slimfaas-url", "http://127.0.0.1:31020"));
            Uri directUrl = ParseBaseUri(arguments.Get("direct-url", "http://127.0.0.1:31080"));
            IReadOnlyList<Uri> nodeUrls = arguments.GetUriList(
                "node-urls",
                "http://127.0.0.1:31021,http://127.0.0.1:31022,http://127.0.0.1:31023");
            int asyncDrainSeconds = arguments.GetInt("async-drain-timeout", 180, 1, 3600);
            int scaleTimeoutSeconds = arguments.GetInt("scale-timeout", 120, 1, 3600);
            string profile = arguments.Get("profile", "standard").ToLowerInvariant();
            if (profile is not ("standard" or "async-queue" or "transport"))
                throw new ArgumentException("--profile must be 'standard', 'async-queue' or 'transport'.");
            if (profile != "transport" && (arguments.GetOptional("http-version") != null || arguments.GetOptional("delay-ms") != null))
                throw new ArgumentException("--http-version and --delay-ms require --profile transport.");
            string samplesFormat = arguments.Get("samples-format", "csv");
            if (samplesFormat is not ("csv" or "csv.gz"))
                throw new ArgumentException("--samples-format must be 'csv' or 'csv.gz'.");
            return new RunnerOptions(
                slimFaasUrl,
                directUrl,
                nodeUrls,
                arguments.Get("function", "benchmark-latency"),
                arguments.Get("scale-function", "benchmark-scale"),
                arguments.GetInt("duration", 10, 1, 3600),
                arguments.GetInt("warmup", 2, 0, 600),
                arguments.GetInt("repetitions", 3, 1, 100),
                arguments.GetIntList("payload-bytes", "64,4096,262144,2097152", 0, 32 * 1024 * 1024),
                arguments.GetIntList("concurrency", "1,16", 1, 1024),
                TimeSpan.FromSeconds(asyncDrainSeconds),
                arguments.GetInt("scale-messages", 200, 1, 1_000_000),
                arguments.GetInt("scale-concurrency", 32, 1, 1024),
                arguments.GetInt("scale-target-replicas", 4, 2, 1000),
                TimeSpan.FromSeconds(scaleTimeoutSeconds),
                profile,
                arguments.GetInt("async-paced-messages", 100, 1, 100_000),
                arguments.GetInt("async-paced-interval-ms", 100, 1, 60_000),
                arguments.GetInt("async-burst-messages", 1000, 1, 1_000_000),
                arguments.GetInt("async-burst-concurrency", 64, 1, 1024),
                Path.GetFullPath(arguments.Get(
                    "output",
                    Path.Combine("artifacts", "slimfaas-local-benchmark", "manual"))),
                samplesFormat,
                arguments.GetInt("delay-ms", 10, 0, 60_000));
        }

        private static Uri ParseBaseUri(string value) =>
            Uri.TryCreate(value.TrimEnd('/') + "/", UriKind.Absolute, out Uri? uri)
                ? uri
                : throw new ArgumentException($"Invalid URI '{value}'.");
    }
}
