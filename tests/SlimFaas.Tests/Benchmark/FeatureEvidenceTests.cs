using System.Net;
using System.Text.Json;
using SlimFaas.Benchmarks;
using SlimFaas.Benchmarks.Support;
using SlimFaasBenchmark;

namespace SlimFaas.Tests.Benchmark;

public sealed class FeatureEvidenceTests
{
    [Theory]
    [InlineData("warm", 0, "hello/admission")]
    [InlineData("sse", 1, "tour/events?delay=50")]
    [InlineData("chat", 2, "v1/chat/completions?delay=50")]
    public void Isolated_routes_use_the_same_worker_path_as_mixed(string scenario, int position, string path)
    {
        var mixed = AdmissionRunner.Routes("mixed", "worker", false);
        Assert.Equal("function/worker/" + path, mixed[position]);
        Assert.Equal(mixed[position], Assert.Single(AdmissionRunner.Routes(scenario, "worker", false)));
        Assert.Equal(path, Assert.Single(AdmissionRunner.Routes(scenario, "worker", true)));
    }

    [Fact]
    public void Longer_streams_leave_http_and_durable_routes_unchanged()
    {
        Assert.Equal(["function/worker/hello/admission", "function/worker/tour/events?delay=5000",
            "function/worker/v1/chat/completions?delay=5000", "async-function/worker/compute"],
            AdmissionRunner.Routes("mixed", "worker", false, 5000));
    }

    [Theory]
    [InlineData("event: ready\ndata: hello\n\ndata: done\n\n", true)]
    [InlineData("event: ready\ndata: hello\n\n", false)]
    [InlineData("data: done\n\nevent: ready\ndata: hello\n\n", false)]
    [InlineData("event: ready\ndata: hello\n\ndata: done\n\nextra", false)]
    public async Task Depth_stream_checks_every_fragment(string text, bool valid)
    {
        using MemoryStream stream = new(System.Text.Encoding.UTF8.GetBytes(text));
        byte[] buffer = new byte[3];
        int read = await stream.ReadAsync(buffer);
        var check = AdmissionRunner.CheckResponseAsync(stream, buffer, read, false, false,
            System.Diagnostics.Stopwatch.GetTimestamp(), CancellationToken.None);
        if (valid)
        {
            var result = await check;
            Assert.NotNull(result.First);
            Assert.NotNull(result.Gap);
        }
        else await Assert.ThrowsAsync<InvalidDataException>(() => check);
    }

    [Fact]
    public void Depth_traffic_excludes_the_async_route()
    {
        Assert.Equal(AdmissionRunner.Routes("mixed", "worker", false)[..3],
            AdmissionRunner.Routes("streaming", "worker", false));
    }

    [Fact]
    public void Direct_requests_cannot_bypass_durable_delivery() =>
        Assert.Throws<ArgumentException>(() => AdmissionRunner.Routes("mixed", "worker", true));

    [Fact]
    public void Admission_load_skews_each_route_without_dropping_a_gateway()
    {
        for (int route = 0; route < 4; route++)
        {
            int[] targets = Enumerable.Range(0, 10)
                .Select(i => AdmissionRunner.NodeIndex(i * 4 + route, 3, true)).ToArray();
            Assert.Equal(8, targets.Count(n => n == 0));
            Assert.Single(targets, n => n == 1);
            Assert.Single(targets, n => n == 2);
        }
        Assert.Equal([0, 1, 2, 0], Enumerable.Range(0, 4).Select(i => AdmissionRunner.NodeIndex(i, 3, false)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(200)]
    [InlineData(2000)]
    public void Queue_variants_preserve_order_and_identity_at_timeout_and_retry_boundaries(int count)
    {
        long now = DateTime.UtcNow.Ticks;
        var queue = BenchData.BuildMixedStateQueue(count, now);
        foreach (long instant in new[] { now - TimeSpan.TicksPerMinute, now, now + TimeSpan.TicksPerSecond, now + TimeSpan.TicksPerMinute })
        foreach (bool retry in new[] { false, true })
        {
            var expected = QueuePipelineBenchmarks.SelectZLinq(queue, instant, retry);
            var linq = QueuePipelineBenchmarks.SelectLinq(queue, instant, retry);
            var loop = QueuePipelineBenchmarks.SelectLoop(queue, instant, retry);
            Assert.Equal(expected.Length, linq.Length);
            Assert.Equal(expected.Length, loop.Length);
            for (int index = 0; index < expected.Length; index++)
            { Assert.Same(expected[index], linq[index]); Assert.Same(expected[index], loop[index]); }
        }
    }

    [Fact]
    public async Task Official_sdk_echo_streams_and_hashes_the_complete_response()
    {
        byte[] bytes = new byte[131079];
        new Random(42).NextBytes(bytes);
        using var source = new MemoryStream(bytes);
        using var destination = new MemoryStream();
        (long length, string hash) = await BenchmarkSdkTarget.CopyAndHashAsync(source, destination);
        Assert.Equal(bytes.Length, length);
        Assert.Equal(bytes, destination.ToArray());
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), hash);
    }

    [Fact]
    public async Task A_missing_acceptance_header_and_a_fully_committed_backlog_remain_a_failure()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var client = new HttpClient(new HttpMessageHandlerStub((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("slimdata_state_queue_items 2\n") })));
            FeatureSample[] samples = [new("one", 0, 1, null, "id", null),
                new("two", 0, 1, null, null, "Missing SlimFaas-Element-Id")];
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            Assert.False(await FeatureRunner.VerifySeedAsync(client, [new Uri("http://gateway/")], samples,
                directory, "http-async", 128, 2, 1, 1, null, deadline.Token));
            Assert.False(File.Exists(Path.Combine(directory, "release")));
            using var raw = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "feature-results.json")));
            Assert.Contains("deadline", raw.RootElement.GetProperty("SeedError").GetString());
            Assert.Contains("SlimFaas-Element-Id", raw.RootElement.GetProperty("Samples")[1].GetProperty("Error").GetString());
            await CampaignReport.WriteAsync(directory, Path.Combine(directory, "report.md"));
            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "report.json")));
            Assert.Equal("FAIL", report.RootElement.GetProperty("Verdict").GetString());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Admission_rejects_reuse_before_traffic_and_preserves_a_racing_failure()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string path = Path.Combine(directory, "admission.json");
            const string failed = """{"Failures":1,"Integrity":false}""";
            await File.WriteAllTextAsync(path, failed);
            await Assert.ThrowsAsync<ArgumentException>(() => AdmissionRunner.RunAsync(
                CommandArguments.Parse(["--output", directory, "--node-urls", "http://127.0.0.1:1"])));
            await Assert.ThrowsAsync<IOException>(() => AdmissionRunner.PublishAsync(path, "{}", CancellationToken.None));
            Assert.Equal(failed, await File.ReadAllTextAsync(path));
            Assert.Single(Directory.GetFiles(directory));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public void Default_replay_rejects_deferred_callbacks_before_sending_an_immediate_ack(string dlq)
    {
        var error = Assert.Throws<ArgumentException>(() => QueueDrainProbe.Run(
            CommandArguments.Parse(["--mode", "Default", "--dlq", dlq, "--deferred", "true"])));
        Assert.Contains("immediate", error.Message);
    }

    [Fact]
    public async Task Virtual_queue_drain_requires_a_fresh_zero_on_every_node()
    {
        using var handler = new QueueDiagnosticsHandler();
        using var client = new HttpClient(handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await FeatureRunner.WaitForWebSocketQueueToDrainAsync(client,
            [new Uri("http://first/"), new Uri("http://second/")], deadline.Token);

        Assert.Equal(4, handler.SecondNodeReads);
    }

    private sealed class QueueDiagnosticsHandler : HttpMessageHandler
    {
        private int _firstNodeReads;
        public int SecondNodeReads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            bool second = request.RequestUri!.Host == "second";
            int sample = second ? ++SecondNodeReads : ++_firstNodeReads;
            int cpu = second && sample == 2 ? 1 : sample;
            int items = second && sample == 3 ? 1 : 0;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(FormattableString.Invariant(
                    $"slimdata_state_queue_items {items}\nslimdata_process_cpu_seconds_total {cpu}\n"))
            };
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task Job_submissions_use_the_public_API_field_names()
    {
        using var content = FeatureRunner.CreateJobContent("receipt-id");
        using var document = JsonDocument.Parse(await content.ReadAsStringAsync());
        Assert.Equal("receipt-id", document.RootElement.GetProperty("Args")[0].GetString());
        Assert.Equal(3600, document.RootElement.GetProperty("TtlSecondsAfterFinished").GetInt32());
    }

    [Fact]
    public void Receiver_reconciliation_detects_missing_fanout_duplicates_and_wrong_content()
    {
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string receipt = """{"id":"id","event":"started","function":"a","utc":1,"bytes":4,"sha256":"expected","status":200}""" + "\n";
            receipt += """{"id":"id","event":"completed","function":"a","utc":2,"bytes":4,"sha256":"expected","status":200}""" + "\n";
            File.WriteAllText(Path.Combine(directory, "receipts.jsonl"), receipt + "{\"partial\":");
            FeatureSample[] samples = [new("id", 0, 1, null, "queue", null)];
            FeatureReceipts result = FeatureRunner.ReadReceipts(directory, samples, "streams", ["a", "b"], 4, "expected");
            Assert.Equal(["id:b"], result.Missing);
            Assert.Empty(result.Duplicates);
            File.WriteAllText(Path.Combine(directory, "receipts.jsonl"), receipt + receipt.Replace("expected", "corrupted", StringComparison.Ordinal));
            result = FeatureRunner.ReadReceipts(directory, samples, "streams", ["a"], 4, "expected");
            Assert.Empty(result.Missing);
            Assert.Equal(["(id, a, started)", "(id, a, completed)"], result.Duplicates);
            Assert.Equal(2, result.Corrupt.Count);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void Http_receiver_reconciliation_detects_duplicate_start_and_misassociated_completion()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string start = """{"id":"id","event":"started","function":"a","utc":1,"bytes":4,"sha256":"expected","element_id":"queue"}""" + "\n";
            string end = """{"id":"id","event":"completed","function":"a","utc":2,"bytes":4,"sha256":"expected","element_id":"other","status":200}""" + "\n";
            File.WriteAllText(Path.Combine(directory, "receipts.jsonl"), start + start + end);
            FeatureSample[] samples = [new("id", 0, 1, null, "queue", null)];

            var result = FeatureRunner.ReadReceipts(directory, samples, "http-async", ["a"], 4, "expected");

            Assert.Equal(["(id, a, started)"], result.Duplicates);
            Assert.Equal(["id: wrong element ID"], result.Corrupt);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(null, "INCONCLUSIVE")]
    [InlineData(true, "OBSERVED")]
    [InlineData(false, "FAIL")]
    public async Task Admission_report_requires_explicit_receiver_evidence(bool? integrity, string verdict)
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "admission.json"), JsonSerializer.Serialize(new
            {
                Scenario = "mixed", Failures = 0, Concurrency = 16, RequestsPerSecond = 123, P95Ms = 19, P99Ms = 31,
                TtfbP99Ms = 12.5, WaitP95UpperMs = 4, WaitP99UpperMs = 8,
                Resources = new { CpuMillisecondsPerMessage = 1, CpuSeconds = 2, PeakWorkingSetBytes = 1048576 },
                Integrity = integrity
            }));
            string output = Path.Combine(directory, "export.md");
            Assert.Equal(0, await CampaignReport.WriteAsync(directory, output));
            using JsonDocument report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.ChangeExtension(output, ".json")));
            var row = report.RootElement.GetProperty("Rows")[0];
            Assert.Equal(verdict, row.GetProperty("Verdict").GetString());
            Assert.Equal(19, row.GetProperty("P95Milliseconds").GetDouble());
            Assert.Equal(31, row.GetProperty("P99Milliseconds").GetDouble());
            Assert.Equal(12.5, row.GetProperty("TtfbP99Milliseconds").GetDouble());
            Assert.Equal(4, row.GetProperty("WaitP95UpperMilliseconds").GetDouble());
            Assert.Equal(8, row.GetProperty("WaitP99UpperMilliseconds").GetDouble());
            string[] csv = await File.ReadAllLinesAsync(Path.ChangeExtension(output, ".csv"));
            Assert.EndsWith(",ttfb_p99_ms,wait_p95_upper_ms,wait_p99_upper_ms", csv[0]);
            Assert.Contains("\"19\",\"31\"", csv[1]);
            Assert.EndsWith("\"12.5\",\"4\",\"8\"", csv[1]);
            string markdown = await File.ReadAllTextAsync(output);
            Assert.Contains("| 19 | 31 |", markdown);
            Assert.Contains("| 12.5 | 4 | 8 |", markdown);
            Assert.Equal(JsonValueKind.Null, row.GetProperty("DeliveredPerSecond").ValueKind);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Admission_stream_requires_the_complete_trailer_across_reads(bool chat)
    {
        byte[] prefix = "data: partial\n\n"u8.ToArray();
        byte[] buffer = new byte[64];
        prefix.CopyTo(buffer, 0);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            AdmissionRunner.ValidateStreamAsync(Stream.Null, buffer, prefix.Length, chat, CancellationToken.None));
        byte[] marker = chat ? "data: [DONE]\n\n"u8.ToArray() : "data: done\n\n"u8.ToArray();
        for (int split = 1; split < marker.Length; split++)
        {
            prefix.CopyTo(buffer, 0);
            marker[..split].CopyTo(buffer, prefix.Length);
            using var remaining = new MemoryStream(marker[split..]);
            await AdmissionRunner.ValidateStreamAsync(remaining, buffer, prefix.Length + split, chat, CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(2, "candidate", "Strict", "OBSERVED")]
    [InlineData(1, "candidate", "Strict", "INCONCLUSIVE")]
    [InlineData(0, "candidate", "Strict", "INCONCLUSIVE")]
    [InlineData(2, "base", "Strict", "INCONCLUSIVE")]
    [InlineData(2, "candidate", "Local", "INCONCLUSIVE")]
    public async Task Admission_repetitions_must_be_complete_per_build_and_mode(int second, string build, string mode, string expected)
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "parameters.json"), """{"arguments":{"repetitions":2}}""");
            await WriteRunAsync(directory, "one", 1, "candidate", "Strict");
            if (second > 0) await WriteRunAsync(directory, "two", second, build, mode);
            string output = Path.Combine(directory, "export.md");
            Assert.Equal(0, await CampaignReport.WriteAsync(directory, output));
            using JsonDocument report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.ChangeExtension(output, ".json")));
            Assert.Equal(expected, report.RootElement.GetProperty("Verdict").GetString());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(0, true, "OBSERVED", "B")]
    [InlineData(0, true, "OBSERVED", "D")]
    [InlineData(0, true, "OBSERVED", "E")]
    [InlineData(1, true, "FAIL", "E")]
    [InlineData(0, false, "INCONCLUSIVE", "D")]
    public async Task Depth_report_separates_process_generations_and_checks_the_restore_barrier(
        int inFlight, bool samples, string expected, string mode)
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            object Boundary(int time, int generation, int count, int reserved = 0) => new
            {
                time,
                nodes = Enumerable.Range(1, 3).Select(i => new
                {
                    pid = generation + i, slimdata_process_id = generation + i, slimdata_snapshot_mode = mode[0] - 'A',
                    process_cpu_seconds_total = time, process_working_set_bytes = 1048576,
                    slimdata_state_queue_items = count, slimfaas_function_queue_ready_items = count,
                    slimfaas_function_queue_in_flight_items = reserved, slimfaas_function_queue_retry_pending_items = 0
                })
            };
            var empty = Boundary(1, 0, 0);
            var full = Boundary(3, 0, 100);
            var restored = Boundary(10, 10, 100, inFlight);
            var drained = Boundary(14, 10, 0);
            await File.WriteAllTextAsync(Path.Combine(directory, "feature-results.json"), JsonSerializer.Serialize(new
            {
                mode, messages = 100, received = 100, size = 128, Integrity = true,
                missing = 0, duplicate = 0, invalid = 0, http_ms = new[] { 1, 2, 3 }, fill_s = 2, drain_s = 4,
                empty, full, restored, drained
            }));
            if (samples)
                await File.WriteAllLinesAsync(Path.Combine(directory, "samples.jsonl"),
                    new[] { empty, full, restored, drained }.Select(item => JsonSerializer.Serialize(item)));
            if (samples && mode == "E")
            {
                string raw = Path.Combine(directory, "samples.jsonl");
                await using var target = File.Create(raw + ".gz");
                await using var gzip = new System.IO.Compression.GZipStream(target, System.IO.Compression.CompressionLevel.Fastest);
                await gzip.WriteAsync(await File.ReadAllBytesAsync(raw));
                File.Delete(raw);
            }
            string output = Path.Combine(directory, "export.md");
            await CampaignReport.WriteAsync(directory, output);
            using JsonDocument report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.ChangeExtension(output, ".json")));
            var rows = report.RootElement.GetProperty("Rows");
            Assert.Equal(2, rows.GetArrayLength());
            Assert.Equal(expected, report.RootElement.GetProperty("Verdict").GetString());
            Assert.Equal(50, rows[0].GetProperty("Rate").GetDouble());
            Assert.Equal(25, rows[1].GetProperty("DeliveredPerSecond").GetDouble());
            Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("P99Milliseconds").ValueKind);
            if (samples)
            {
                Assert.Equal(120, rows[1].GetProperty("CpuMillisecondsPerOperation").GetDouble());
                Assert.Equal(3, rows[1].GetProperty("PeakWorkingSetMiB").GetDouble());
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Streaming_control_uses_http_evidence_and_skips_the_parent_marker()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string control = Directory.CreateDirectory(Path.Combine(directory, "control")).FullName;
            await File.WriteAllTextAsync(Path.Combine(directory, "feature-results.json"),
                """{"mode":"A","messages":1000,"Integrity":true}""");
            await File.WriteAllTextAsync(Path.Combine(control, "admission.json"),
                """{"Scenario":"streaming","Failures":0,"Resources":{"CpuSeconds":1,"PeakWorkingSetBytes":1024}}""");
            string output = Path.Combine(directory, "export.md");
            await CampaignReport.WriteAsync(directory, output);
            using JsonDocument report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.ChangeExtension(output, ".json")));
            Assert.Equal("OBSERVED", report.RootElement.GetProperty("Verdict").GetString());
            Assert.Equal(1, report.RootElement.GetProperty("Rows").GetArrayLength());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Interrupted_backlog_run_remains_visible_beside_complete_results()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await WriteRunAsync(directory, "one", 1, "candidate", "Strict");
            string interrupted = Directory.CreateDirectory(Path.Combine(directory, "interrupted")).FullName;
            await File.WriteAllTextAsync(Path.Combine(interrupted, "status.json"), """{"passed":false}""");
            string output = Path.Combine(directory, "export.md");
            await CampaignReport.WriteAsync(directory, output);
            using JsonDocument report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.ChangeExtension(output, ".json")));
            Assert.Equal("INCONCLUSIVE", report.RootElement.GetProperty("Verdict").GetString());
            Assert.Contains("interrupted", report.RootElement.GetProperty("Gaps")[0].GetString());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static Task WriteRunAsync(string root, string name, int repetition, string build, string mode)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        return File.WriteAllTextAsync(Path.Combine(directory, "admission.json"), JsonSerializer.Serialize(new
        {
            Scenario = "mixed", Repetition = repetition, Build = build, Mode = mode,
            Failures = 0, Concurrency = 16, RequestsPerSecond = 123, Integrity = true,
            Resources = new { CpuSeconds = 2, PeakWorkingSetBytes = 1048576 }
        }));
    }

    [Fact]
    public async Task Campaign_export_keeps_failed_integrity_when_resources_are_missing_and_preserves_raw_bytes()
    {
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string input = Path.Combine(directory, "operations.json");
        string raw = """
            {"report":{"Scenario":"files","Concurrency":4,"PayloadBytes":1,"FileBytes":1048576,"Repetition":2,
            "Failed":1,"Rate":100,"ElapsedSeconds":10,"Operations":[{"Operation":"All","P50Milliseconds":1,"P95Milliseconds":2,"P99Milliseconds":3}]},"validationFailures":1}
            """;
        await File.WriteAllTextAsync(input, raw);
        try
        {
            string output = Path.Combine(directory, "export.md");
            Assert.Equal(0, await CampaignReport.WriteAsync(directory, output));
            using JsonDocument report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.ChangeExtension(output, ".json")));
            Assert.Equal("FAIL", report.RootElement.GetProperty("Verdict").GetString());
            JsonElement row = report.RootElement.GetProperty("Rows")[0];
            Assert.Equal(2, row.GetProperty("Repetition").GetInt32());
            Assert.Equal(1048576, row.GetProperty("PayloadBytes").GetInt32());
            Assert.Equal(100, row.GetProperty("MiBPerSecond").GetDouble());
            Assert.Equal(JsonValueKind.Null, row.GetProperty("CpuMillisecondsPerOperation").ValueKind);
            Assert.Equal(raw, await File.ReadAllTextAsync(input));
            Assert.Contains("operation/s", await File.ReadAllTextAsync(output));
            await Assert.ThrowsAsync<ArgumentException>(() => CampaignReport.WriteAsync(directory, Path.Combine(directory, "operations.md")));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
