using System.Collections.Concurrent;

namespace SlimFaas.Kubernetes;

public interface IRequestedMetricsRegistry
{
    void RegisterFromQuery(string promql);
    bool IsRequestedKey(string metricKey);

    IReadOnlyCollection<string> GetRequestedMetricNames();
}

public sealed class RequestedMetricsRegistry : IRequestedMetricsRegistry
{
    private readonly ConcurrentDictionary<string, byte> _metrics =
        new(StringComparer.Ordinal);

    public void RegisterMetricName(string metricName)
    {
        if (string.IsNullOrWhiteSpace(metricName))
            return;

        _metrics.TryAdd(metricName, 0);
    }

    // Already-parsed queries: registration is purely additive, so re-parsing an
    // identical query is always a no-op. Bounded in practice by the number of
    // distinct configured trigger queries.
    private readonly ConcurrentDictionary<string, byte> _processedQueries =
        new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, byte> _debugMetrics = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _externalDebug = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _externalNames = new(StringComparer.Ordinal);

    internal IEnumerable<string> DebugMetrics(string? source) => source is null ? _debugMetrics.Keys :
        _externalDebug.TryGetValue(source, out var metrics) ? metrics.Keys : [];

    internal void RegisterExternalDebugQuery(string source, string query)
    {
        var metrics = _externalDebug.GetOrAdd(source, static _ => new(StringComparer.Ordinal));
        foreach (var name in PromQlQueryCompiler.Compile(query).ReferencedMetricNames)
        {
            _externalNames.TryAdd(name, 0);
            metrics.TryAdd(name, 0);
        }
    }

    internal void RegisterDebugQuery(string promql) => RegisterQuery(promql, true);
    public void RegisterFromQuery(string promql) => RegisterQuery(promql, false);

    private void RegisterQuery(string promql, bool debug)
    {
        if (string.IsNullOrWhiteSpace(promql))
            return;

        if (!debug && _processedQueries.ContainsKey(promql)) return;
        try
        {
            foreach (var name in PromQlQueryCompiler.Compile(promql).ReferencedMetricNames)
            {
                RegisterMetricName(name);
                if (debug) _debugMetrics.TryAdd(name, 0);
            }
            _processedQueries.TryAdd(promql, 0);
        }
        catch (FormatException)
        {
            // Query evaluation reports the error. An invalid query requests no samples.
        }
    }

    public IReadOnlyCollection<string> GetRequestedMetricNames()
        => _metrics.Keys.ToArray();

    public bool IsRequestedKey(string metricKey)
    {
        if (string.IsNullOrWhiteSpace(metricKey))
            return false;

        // metricKey peut être "metric_name{label="x"}"
        var braceIndex = metricKey.IndexOf('{', StringComparison.Ordinal);
        var name = braceIndex < 0 ? metricKey : metricKey[..braceIndex];

        return _metrics.ContainsKey(name) || _externalNames.ContainsKey(name);
    }

}
