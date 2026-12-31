using System.Globalization;

namespace SlimFaasBenchmark;

internal sealed class CommandArguments
{
    private readonly Dictionary<string, string> _values;

    private CommandArguments(Dictionary<string, string> values) => _values = values;

    public static CommandArguments Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < args.Length; index++)
        {
            string argument = args[index];
            if (!argument.StartsWith("--", StringComparison.Ordinal) || argument.Length == 2)
                throw new ArgumentException($"Unexpected argument '{argument}'. Options must use --name value.");

            string key = argument[2..];
            if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Option '--{key}' requires a value.");
            values[key] = args[++index];
        }

        return new CommandArguments(values);
    }

    public string Get(string name, string defaultValue) =>
        _values.TryGetValue(name, out string? value) ? value : defaultValue;

    public string? GetOptional(string name) =>
        _values.TryGetValue(name, out string? value) ? value : null;

    internal Version HttpVersion(string defaultVersion = "1.1") => Get("http-version", defaultVersion) switch
    {
        "1.1" => System.Net.HttpVersion.Version11,
        "2" => System.Net.HttpVersion.Version20,
        _ => throw new ArgumentException("--http-version must be 1.1 or 2.")
    };

    public int GetInt(string name, int defaultValue, int minimum, int maximum)
    {
        string raw = Get(name, defaultValue.ToString(CultureInfo.InvariantCulture));
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ||
            value < minimum || value > maximum)
        {
            throw new ArgumentException($"--{name} must be between {minimum} and {maximum}.");
        }

        return value;
    }

    public IReadOnlyList<int> GetIntList(
        string name,
        string defaultValue,
        int minimum,
        int maximum)
    {
        string raw = Get(name, defaultValue);
        int[] result = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value =>
            {
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ||
                    parsed < minimum || parsed > maximum)
                {
                    throw new ArgumentException(
                        $"Every --{name} value must be between {minimum} and {maximum}.");
                }

                return parsed;
            })
            .Distinct()
            .ToArray();

        if (result.Length == 0)
            throw new ArgumentException($"--{name} must contain at least one value.");
        return result;
    }

    public IReadOnlyList<Uri> GetUriList(string name, string defaultValue)
    {
        Uri[] result = Get(name, defaultValue)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => Uri.TryCreate(value.TrimEnd('/') + "/", UriKind.Absolute, out Uri? uri)
                ? uri
                : throw new ArgumentException($"Invalid URI '{value}' in --{name}."))
            .ToArray();
        if (result.Length == 0)
            throw new ArgumentException($"--{name} must contain at least one URI.");
        return result;
    }
}

internal static class BenchmarkCli
{
    public static void PrintUsage() => Console.WriteLine(
        """
        SlimFaas.Benchmarks:
          peer-probe --mode poll|h2|duplex [--rounds 40] [--speedup 1]
          peer-probe --samples 5000|10000 [--rounds 8]
          queue-drain --mode Default|Strict [--messages 1000] [--concurrency 32]
                      [--dlq false] [--deferred false] [--timeout 60] [--grants false]
          admission --scenario warm|sse|chat|mixed [--node-urls <urls>] [--function fibonacci2]
                    [--stream-delay-ms 50] [--requests-per-second 0]
                    [--messages 200] [--concurrency 16] [--output artifacts/admission]
                    [--warmup-messages 0] [--distribution balanced|skewed] [--direct-url <worker-url>]
                    [--repetition 1] [--build <commit>] [--mode Default|Local|Strict] [--receipts <directory>]
          features --scenario streams|jobs|ws-sync|ws-async|http-async|ws-events --receipts <directory>
          features --scenario queue-depth --messages <3..1000000> --node-urls <three gateways> --output <directory>
                   [--node-urls <urls>] [--functions <names>] [--messages 200]
                   [--payload-bytes 4096] [--concurrency 1] [--output artifacts/features]
          sdk-target --url <ws-url> --function <name> --receipts <directory>
          micro [--extended] [BenchmarkDotNet options, for example --filter '*' or --list flat]
          target [--port 31080] [--host 127.0.0.1] [--http-version 1.1|2]
          report --input <results.json> --output <summary.md> (offline; no workload)
          report --campaign <directory> --output <summary.md> (offline JSON, CSV and Markdown)
          compare --baseline <baseline-results.json> --candidate <candidate-results.json>
                  [--profile sync|async]
                  [--criteria optimization|non-regression]
                  [--output artifacts/slimfaas-local-benchmark/comparison]
          run [--profile standard|async-queue|transport] [--http-version 1.1|2] [--delay-ms 10]
              [--slimfaas-url http://127.0.0.1:31020]
              [--direct-url http://127.0.0.1:31080]
              [--node-urls http://127.0.0.1:31021,http://127.0.0.1:31022,http://127.0.0.1:31023]
              [--function benchmark-latency] [--scale-function benchmark-scale]
              [--duration 10] [--warmup 2] [--repetitions 3]
              [--samples-format csv|csv.gz]
              [--journal-directory requests]
              [--payload-bytes 64,4096,262144,2097152]
              [--concurrency 1,16] [--async-drain-timeout 180]
              [--scale-messages 200] [--scale-concurrency 32]
              [--scale-target-replicas 4] [--scale-timeout 120]
              [--async-paced-messages 100] [--async-paced-interval-ms 100]
              [--async-burst-messages 1000] [--async-burst-concurrency 64]
              [--output artifacts/slimfaas-local-benchmark/manual]
        """);
}
