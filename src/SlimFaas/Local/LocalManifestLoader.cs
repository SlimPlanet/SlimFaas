using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using SlimFaas.Jobs;
using SlimFaas.Kubernetes;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace SlimFaas.Local;

public static partial class LocalManifestLoader
{
    public const string DefaultFileName = "slimfaas.local.yaml";

    public static LoadedLocalManifest Load(string path) => Load([path], []);

    public static LoadedLocalManifest Load(
        IReadOnlyList<string> paths,
        IReadOnlyList<string> environmentFilePaths)
    {
        MergedLocalYaml merged = LocalYamlConfiguration.Load(paths, environmentFilePaths);
        string manifestPath = merged.ManifestPaths[0];

        IDeserializer deserializer = new StaticDeserializerBuilder(new LocalManifestYamlContext())
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .WithCaseInsensitivePropertyMatching()
            .WithDuplicateKeyChecking()
            .Build();

        LocalManifest manifest;
        try
        {
            manifest = deserializer.Deserialize<LocalManifest>(merged.Yaml)
                       ?? throw new LocalManifestException("The local manifest is empty.");
        }
        catch (LocalManifestException)
        {
            throw;
        }
        catch (Exception exception)
        {
            string location = exception is YamlException yamlException
                ? $" at line {yamlException.Start.Line + 1}, column {yamlException.Start.Column + 1}"
                : "";
            throw new LocalManifestException(
                $"Unable to parse the merged local configuration{location}: " +
                merged.Sanitize(exception.Message),
                exception);
        }

        try
        {
            string baseDirectory = Path.GetDirectoryName(manifestPath) ?? Directory.GetCurrentDirectory();
            NormalizeDictionaries(manifest);
            Validate(manifest, baseDirectory);

            bool persistent = manifest.State.Mode.Equals("persistent", StringComparison.OrdinalIgnoreCase);
            string stateDirectory = persistent
                ? Path.GetFullPath(manifest.State.Directory ?? Path.Combine(".slimfaas", manifest.Name), baseDirectory)
                : Path.Combine(Path.GetTempPath(), "SlimFaas", "local", manifest.Name, Guid.NewGuid().ToString("N"));
            if (persistent)
                ValidateStateDirectorySafety(stateDirectory, baseDirectory);

            return new LoadedLocalManifest(manifest, manifestPath, baseDirectory, stateDirectory, persistent)
            {
                ManifestPaths = merged.ManifestPaths
            };
        }
        catch (LocalManifestException exception)
        {
            string sanitized = merged.Sanitize(exception.Message);
            if (string.Equals(sanitized, exception.Message, StringComparison.Ordinal))
                throw;
            throw new LocalManifestException(sanitized, exception);
        }
    }

    public static string ExpandTemplate(string value, int port, int replicaIndex)
        => value.Replace("{port}", port.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{replica}", replicaIndex.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    private static void NormalizeDictionaries(LocalManifest manifest)
    {
        manifest.Name ??= "";
        manifest.Cluster ??= new LocalClusterManifest();
        manifest.Cluster.NodeLogLevel ??= "";
        manifest.ProcessPorts ??= new LocalPortRangeManifest();
        manifest.State ??= new LocalStateManifest();
        manifest.State.Mode ??= "";
        manifest.Functions = new Dictionary<string, LocalFunctionManifest>(
            manifest.Functions ?? new Dictionary<string, LocalFunctionManifest>(),
            StringComparer.OrdinalIgnoreCase);
        manifest.Jobs = new Dictionary<string, LocalJobManifest>(
            manifest.Jobs ?? new Dictionary<string, LocalJobManifest>(),
            StringComparer.OrdinalIgnoreCase);
        manifest.Processes = new Dictionary<string, LocalProcessManifest>(
            manifest.Processes ?? new Dictionary<string, LocalProcessManifest>(),
            StringComparer.OrdinalIgnoreCase);

        foreach (string name in manifest.Functions.Keys.ToArray())
        {
            LocalFunctionManifest function = manifest.Functions[name] ?? new LocalFunctionManifest();
            manifest.Functions[name] = function;
            function.Command ??= [];
            function.WorkingDirectory ??= "";
            function.DebugUrl = string.IsNullOrWhiteSpace(function.DebugUrl)
                ? null
                : function.DebugUrl.Trim();
            function.Health ??= new LocalHealthManifest();
            function.Health.Path ??= "";
            if (function.Shutdown is not null)
                function.Shutdown.Path ??= "";
            function.Annotations = new Dictionary<string, string>(
                function.Annotations ?? new Dictionary<string, string>(),
                StringComparer.Ordinal);
            function.Environment = new Dictionary<string, string>(
                function.Environment ?? new Dictionary<string, string>(),
                StringComparer.Ordinal);
        }

        foreach (string name in manifest.Jobs.Keys.ToArray())
        {
            LocalJobManifest job = manifest.Jobs[name] ?? new LocalJobManifest();
            manifest.Jobs[name] = job;
            job.Command ??= [];
            job.WorkingDirectory ??= "";
            job.RestartPolicy ??= "";
            job.Annotations = new Dictionary<string, string>(
                job.Annotations ?? new Dictionary<string, string>(),
                StringComparer.Ordinal);
            job.Environment = new Dictionary<string, string>(
                job.Environment ?? new Dictionary<string, string>(),
                StringComparer.Ordinal);
            if (job.Resources is not null)
            {
                job.Resources.Requests = new Dictionary<string, string>(
                    job.Resources.Requests ?? new Dictionary<string, string>(),
                    StringComparer.OrdinalIgnoreCase);
                job.Resources.Limits = new Dictionary<string, string>(
                    job.Resources.Limits ?? new Dictionary<string, string>(),
                    StringComparer.OrdinalIgnoreCase);
            }
        }

        foreach (string name in manifest.Processes.Keys.ToArray())
        {
            LocalProcessManifest process = manifest.Processes[name] ?? new LocalProcessManifest();
            manifest.Processes[name] = process;
            process.Command ??= [];
            process.WorkingDirectory ??= "";
            process.RestartPolicy ??= "";
            process.Environment = new Dictionary<string, string>(
                process.Environment ?? new Dictionary<string, string>(),
                StringComparer.Ordinal);
        }
    }

    private static void Validate(LocalManifest manifest, string baseDirectory)
    {
        var errors = new List<string>();
        if (manifest.SchemaVersion != 1)
            errors.Add("schemaVersion must be 1.");
        if (!NamePattern().IsMatch(manifest.Name))
            errors.Add("name must contain only letters, digits, '.', '_' or '-'.");
        if (manifest.Cluster.Nodes is < 1 or > 3)
            errors.Add("cluster.nodes must be between 1 and 3.");
        if (!Enum.GetNames<LogLevel>().Contains(
                manifest.Cluster.NodeLogLevel,
                StringComparer.OrdinalIgnoreCase))
        {
            errors.Add(
                "cluster.nodeLogLevel must be Trace, Debug, Information, Warning, Error, Critical, or None.");
        }

        ValidatePort("cluster.entrypointPort", manifest.Cluster.EntrypointPort, errors);
        ValidatePortRange(
            "cluster.nodeHttpPortBase",
            manifest.Cluster.NodeHttpPortBase,
            manifest.Cluster.Nodes,
            errors);
        if (manifest.Cluster.NodeH2cPortBase is int h2c)
            ValidatePortRange("cluster.nodeH2cPortBase", h2c, manifest.Cluster.Nodes, errors);
        ValidatePortRange("cluster.raftPortBase", manifest.Cluster.RaftPortBase, manifest.Cluster.Nodes, errors);
        ValidatePort("processPorts.from", manifest.ProcessPorts.From, errors);
        ValidatePort("processPorts.to", manifest.ProcessPorts.To, errors);
        if (manifest.ProcessPorts.From > manifest.ProcessPorts.To)
            errors.Add("processPorts.from must be less than or equal to processPorts.to.");

        var reservedPorts = new HashSet<int> { manifest.Cluster.EntrypointPort };
        for (int index = 0; index < manifest.Cluster.Nodes; index++)
        {
            reservedPorts.UnionWith(manifest.Cluster.NodePorts(index));
        }

        int portsPerNode = manifest.Cluster.NodeH2cPortBase.HasValue ? 3 : 2;
        if (reservedPorts.Count != 1 + manifest.Cluster.Nodes * portsPerNode)
            errors.Add("entrypoint, node HTTP and Raft port ranges must not overlap.");
        if (reservedPorts.Any(p => p >= manifest.ProcessPorts.From && p <= manifest.ProcessPorts.To))
            errors.Add("processPorts must not overlap entrypoint, node HTTP or Raft ports.");

        int requiredProcessPorts = 0;
        var localDebugPorts = new Dictionary<int, string>();
        foreach ((string name, LocalFunctionManifest function) in manifest.Functions)
        {
            Uri? debugUri = null;
            if (!FunctionNamePattern().IsMatch(name))
                errors.Add($"functions.{name}: name must match [a-z0-9_-] and contain 3 to 63 characters.");
            if (function.DebugUrl is not null)
            {
                if (!TryParseDebugUrl(function.DebugUrl, out debugUri, out string? debugError))
                {
                    errors.Add($"functions.{name}.debugUrl {debugError}");
                }
                else if (reservedPorts.Contains(debugUri!.Port))
                {
                    errors.Add(
                        $"functions.{name}.debugUrl port must not overlap entrypoint, node HTTP, or Raft ports.");
                }
                else if (IsLocalDebugUrl(debugUri))
                {
                    if (localDebugPorts.TryGetValue(debugUri.Port, out string? existingFunction))
                    {
                        errors.Add(
                            $"functions.{name}.debugUrl duplicates functions.{existingFunction}.debugUrl " +
                            $"port ({debugUri.Port}).");
                    }
                    else
                    {
                        localDebugPorts.Add(debugUri.Port, name);
                        if (debugUri.Port >= manifest.ProcessPorts.From &&
                            debugUri.Port <= manifest.ProcessPorts.To)
                        {
                            requiredProcessPorts = checked(requiredProcessPorts + 1);
                        }
                    }
                }
            }
            else
            {
                if (function.Command.Count == 0 || function.Command.Any(string.IsNullOrWhiteSpace))
                    errors.Add($"functions.{name}.command must contain an executable and non-empty arguments.");
                string workingDirectory = string.IsNullOrWhiteSpace(function.WorkingDirectory)
                    ? ""
                    : Path.GetFullPath(function.WorkingDirectory, baseDirectory);
                if (string.IsNullOrEmpty(workingDirectory) || !Directory.Exists(workingDirectory))
                    errors.Add($"functions.{name}.workingDirectory '{workingDirectory}' does not exist.");
            }
            if (!FunctionMetadataParser.IsFunction(function.Annotations))
                errors.Add($"functions.{name}.annotations must contain SlimFaas/Function: \"true\".");

            try
            {
                FunctionMetadata metadata = FunctionMetadataParser.Parse(function.Annotations, name);
                ValidateLocalProcessDependencies(
                    $"functions.{name}.annotations",
                    metadata.DependsOn,
                    manifest.Processes,
                    errors);
                int largestMinimum = metadata.LargestReplicaMinimum();
                int maximum = metadata.Scale?.ReplicaMax ?? largestMinimum;
                if (debugUri is null &&
                    metadata.Scale?.ReplicaMax is int replicaMax &&
                    replicaMax < largestMinimum)
                {
                    errors.Add(
                        $"functions.{name}.annotations: SlimFaas/Scale.ReplicaMax must be greater than or " +
                        "equal to all configured and scheduled replica minimums.");
                }
                if (debugUri is null && maximum < 0)
                    errors.Add($"functions.{name}.annotations: ReplicaMax must not be negative.");
                if (debugUri is null)
                    requiredProcessPorts = checked(requiredProcessPorts + maximum);
            }
            catch (Exception exception)
            {
                errors.Add($"functions.{name}.annotations: {exception.Message}");
            }

            ValidateHttpSettings($"functions.{name}.health", function.Health.Path,
                function.Health.PeriodSeconds, function.Health.TimeoutSeconds,
                function.Health.StartupTimeoutSeconds, errors);
            if (function.Shutdown is not null)
            {
                if (!function.Shutdown.Path.StartsWith('/', StringComparison.Ordinal))
                    errors.Add($"functions.{name}.shutdown.path must start with '/'.");
                if (function.Shutdown.TimeoutSeconds < 1)
                    errors.Add($"functions.{name}.shutdown.timeoutSeconds must be positive.");
            }
        }

        var fixedProcessPorts = new Dictionary<int, string>();
        foreach ((string name, LocalProcessManifest process) in manifest.Processes)
        {
            string prefix = $"processes.{name}";
            if (!ProcessNamePattern().IsMatch(name))
            {
                errors.Add(
                    $"{prefix}: name must start with [a-z0-9], contain only [a-z0-9_.-], " +
                    "and contain at most 63 characters.");
            }
            if (process.Command.Count == 0 || process.Command.Any(string.IsNullOrWhiteSpace))
                errors.Add($"{prefix}.command must contain an executable and non-empty arguments.");

            string workingDirectory = string.IsNullOrWhiteSpace(process.WorkingDirectory)
                ? ""
                : Path.GetFullPath(process.WorkingDirectory, baseDirectory);
            if (string.IsNullOrEmpty(workingDirectory) || !Directory.Exists(workingDirectory))
                errors.Add($"{prefix}.workingDirectory '{workingDirectory}' does not exist.");

            if (!LocalProcessRestartPolicyParser.TryParse(process.RestartPolicy, out _))
                errors.Add($"{prefix}.restartPolicy must be 'always', 'onFailure', or 'never'.");

            bool usesPortTemplate = process.Command.Any(ContainsPortTemplate) ||
                                    process.Environment.Values.Any(ContainsPortTemplate);
            if (process.Port is null)
            {
                if (usesPortTemplate)
                    errors.Add($"{prefix} uses '{{port}}' but does not configure port.");
                continue;
            }

            if (process.Port.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                requiredProcessPorts = checked(requiredProcessPorts + 1);
                continue;
            }

            if (!int.TryParse(process.Port, NumberStyles.None, CultureInfo.InvariantCulture, out int fixedPort) ||
                fixedPort is < IPEndPoint.MinPort or > IPEndPoint.MaxPort)
            {
                errors.Add($"{prefix}.port must be 'auto' or an integer between 1 and 65535.");
                continue;
            }

            if (reservedPorts.Contains(fixedPort))
                errors.Add($"{prefix}.port must not overlap entrypoint, node HTTP, or Raft ports.");
            if (localDebugPorts.TryGetValue(fixedPort, out string? debugFunction))
            {
                errors.Add(
                    $"{prefix}.port conflicts with functions.{debugFunction}.debugUrl ({fixedPort}).");
            }
            if (fixedProcessPorts.TryGetValue(fixedPort, out string? existingProcess))
            {
                errors.Add(
                    $"{prefix}.port duplicates processes.{existingProcess}.port ({fixedPort}).");
            }
            else
            {
                fixedProcessPorts.Add(fixedPort, name);
            }

            if (fixedPort >= manifest.ProcessPorts.From && fixedPort <= manifest.ProcessPorts.To)
                requiredProcessPorts = checked(requiredProcessPorts + 1);
        }

        int availableProcessPorts = manifest.ProcessPorts.To - manifest.ProcessPorts.From + 1;
        if (requiredProcessPorts > availableProcessPorts)
        {
            errors.Add(
                $"processPorts contains {availableProcessPorts} ports but function maxima and local processes " +
                $"require {requiredProcessPorts}.");
        }

        foreach ((string name, LocalJobManifest job) in manifest.Jobs)
        {
            if (!FunctionNamePattern().IsMatch(name))
                errors.Add($"jobs.{name}: name must match [a-z0-9_-] and contain 3 to 63 characters.");
            if (job.Command.Count == 0 || job.Command.Any(string.IsNullOrWhiteSpace))
                errors.Add($"jobs.{name}.command must contain an executable and non-empty arguments.");
            string workingDirectory = string.IsNullOrWhiteSpace(job.WorkingDirectory)
                ? ""
                : Path.GetFullPath(job.WorkingDirectory, baseDirectory);
            if (string.IsNullOrEmpty(workingDirectory) || !Directory.Exists(workingDirectory))
                errors.Add($"jobs.{name}.workingDirectory '{workingDirectory}' does not exist.");
            if (job.TtlSecondsAfterFinished < 0)
                errors.Add($"jobs.{name}.ttlSecondsAfterFinished must be non-negative.");
            if (job.BackoffLimit < 0)
                errors.Add($"jobs.{name}.backoffLimit must be non-negative.");

            if (!JobMetadataParser.IsJob(job.Annotations))
            {
                errors.Add($"jobs.{name}.annotations must contain SlimFaas/Job: \"true\".");
            }

            try
            {
                JobMetadata metadata = JobMetadataParser.Parse(job.Annotations);
                ValidateLocalProcessDependencies(
                    $"jobs.{name}.annotations",
                    metadata.DependsOn,
                    manifest.Processes,
                    errors);
                foreach (ScheduleCreateJob schedule in metadata.Schedules)
                {
                    if (schedule is null)
                    {
                        errors.Add($"jobs.{name}.annotations: SlimFaas/Schedules must not contain null entries.");
                        continue;
                    }

                    ValidateLocalProcessDependencies(
                        $"jobs.{name}.annotations: SlimFaas/Schedules",
                        schedule.DependsOn ?? [],
                        manifest.Processes,
                        errors);

                    if (string.IsNullOrWhiteSpace(schedule.Schedule))
                    {
                        errors.Add(
                            $"jobs.{name}.annotations: SlimFaas/Schedules.Schedule must not be empty.");
                        continue;
                    }

                    if (schedule.Args is null)
                    {
                        errors.Add(
                            $"jobs.{name}.annotations: SlimFaas/Schedules.Args must be an array.");
                    }
                    if (schedule.BackoffLimit < 0)
                    {
                        errors.Add(
                            $"jobs.{name}.annotations: SlimFaas/Schedules.BackoffLimit must be non-negative.");
                    }
                    if (schedule.TtlSecondsAfterFinished < 0)
                    {
                        errors.Add(
                            $"jobs.{name}.annotations: SlimFaas/Schedules.TtlSecondsAfterFinished " +
                            "must be non-negative.");
                    }

                    try
                    {
                        ResultWithError<long> result = Cron.GetNextJobExecutionTimestamp(
                            schedule.Schedule,
                            DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                            schedule.TimeZone);
                        if (result.Error?.Key == Cron.InvalidTimeZone)
                        {
                            errors.Add(
                                $"jobs.{name}.annotations: SlimFaas/Schedules.TimeZone: {result.Error.Description}");
                        }
                        else if (!result.IsSuccess)
                        {
                            errors.Add(
                                $"jobs.{name}.annotations: SlimFaas/Schedules.Schedule " +
                                $"'{schedule.Schedule}' is invalid: {result.Error?.Description}");
                        }
                    }
                    catch (Exception exception) when (
                        exception is FormatException or OverflowException or DivideByZeroException)
                    {
                        errors.Add(
                            $"jobs.{name}.annotations: SlimFaas/Schedules.Schedule " +
                            $"'{schedule.Schedule}' is invalid: {exception.Message}");
                    }
                }
            }
            catch (Exception exception)
            {
                errors.Add($"jobs.{name}.annotations: {exception.Message}");
            }
        }

        if (!manifest.State.Mode.Equals("persistent", StringComparison.OrdinalIgnoreCase) &&
            !manifest.State.Mode.Equals("ephemeral", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("state.mode must be 'persistent' or 'ephemeral'.");
        }

        if (errors.Count > 0)
            throw new LocalManifestException(string.Join(Environment.NewLine, errors));
    }

    private static void ValidateStateDirectorySafety(string stateDirectory, string baseDirectory)
    {
        string trimmed = Path.TrimEndingDirectorySeparator(stateDirectory);
        string root = Path.TrimEndingDirectorySeparator(Path.GetPathRoot(trimmed) ?? "");
        string userProfile = Path.TrimEndingDirectorySeparator(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (string.Equals(trimmed, root, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, Path.TrimEndingDirectorySeparator(baseDirectory), StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(userProfile) &&
             string.Equals(trimmed, userProfile, StringComparison.OrdinalIgnoreCase)))
        {
            throw new LocalManifestException(
                $"state.directory '{stateDirectory}' is too broad; choose a dedicated subdirectory.");
        }
    }

    public static bool IsTcpPortAvailable(int port)
        => IsTcpPortAvailable(port, checkAllInterfaces: false);

    internal static bool IsTcpPortAvailable(int port, bool checkAllInterfaces)
    {
        try
        {
            using (var loopback = new TcpListener(IPAddress.Loopback, port))
                loopback.Start();

            if (!checkAllInterfaces)
                return true;

            // A dual-mode bind can miss an IPv4-only listener on macOS or an
            // IPv6-only listener on Windows. Release each probe before the next.
            using (var ipv4 = new TcpListener(IPAddress.Any, port))
                ipv4.Start();

            if (Socket.OSSupportsIPv6)
            {
                using (var ipv6 = new TcpListener(IPAddress.IPv6Any, port))
                {
                    ipv6.Server.DualMode = false;
                    ipv6.Start();
                }

                // Also match Kestrel's ListenAnyIP for node ports.
                using var dualMode = TcpListener.Create(port);
                dualMode.Start();
            }
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    internal static Uri GetDebugUri(string debugUrl)
    {
        if (TryParseDebugUrl(debugUrl, out Uri? uri, out _))
            return uri!;
        throw new InvalidOperationException($"Invalid validated debugUrl '{debugUrl}'.");
    }

    internal static bool IsLocalDebugUrl(Uri uri)
    {
        if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        return IPAddress.TryParse(uri.Host, out IPAddress? address) &&
               IPAddress.IsLoopback(address);
    }

    private static bool TryParseDebugUrl(
        string value,
        [NotNullWhen(true)] out Uri? uri,
        out string? error)
    {
        uri = null;
        error = null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? parsed) ||
            !parsed.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(parsed.Host))
        {
            error = "must be an absolute HTTP URL.";
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            error = "must not contain user information.";
            return false;
        }

        if (!HasExplicitPort(value, parsed))
        {
            error = "must contain an explicit port.";
            return false;
        }

        if (parsed.Port is < 1 or > IPEndPoint.MaxPort)
        {
            error = "port must be between 1 and 65535.";
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.Query))
        {
            error = "must not contain a query.";
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.Fragment))
        {
            error = "must not contain a fragment.";
            return false;
        }

        uri = parsed;
        return true;
    }

    private static bool HasExplicitPort(string value, Uri uri)
    {
        int authorityStart = value.IndexOf("://", StringComparison.Ordinal);
        if (authorityStart < 0)
            return false;
        authorityStart += 3;
        int authorityEnd = value.IndexOfAny(['/', '?', '#'], authorityStart);
        string authority = authorityEnd < 0
            ? value[authorityStart..]
            : value[authorityStart..authorityEnd];

        if (authority.StartsWith('[', StringComparison.Ordinal))
        {
            int closingBracket = authority.IndexOf(']', StringComparison.Ordinal);
            return closingBracket >= 0 &&
                   closingBracket + 1 < authority.Length &&
                   authority[closingBracket + 1] == ':' &&
                   int.TryParse(
                       authority[(closingBracket + 2)..],
                       NumberStyles.None,
                       CultureInfo.InvariantCulture,
                       out int ipv6Port) &&
                   ipv6Port == uri.Port;
        }

        int separator = authority.LastIndexOf(':', StringComparison.Ordinal);
        return separator > 0 &&
               int.TryParse(
                   authority[(separator + 1)..],
                   NumberStyles.None,
                   CultureInfo.InvariantCulture,
                   out int port) &&
               port == uri.Port;
    }

    private static void ValidateHttpSettings(
        string prefix,
        string path,
        int period,
        int timeout,
        int startupTimeout,
        List<string> errors)
    {
        if (string.IsNullOrEmpty(path) || !path.StartsWith('/', StringComparison.Ordinal))
            errors.Add($"{prefix}.path must start with '/'.");
        if (period < 1)
            errors.Add($"{prefix}.periodSeconds must be positive.");
        if (timeout < 1)
            errors.Add($"{prefix}.timeoutSeconds must be positive.");
        if (startupTimeout < 1)
            errors.Add($"{prefix}.startupTimeoutSeconds must be positive.");
    }

    private static void ValidateLocalProcessDependencies(
        string source,
        IEnumerable<string> dependencies,
        Dictionary<string, LocalProcessManifest> processes,
        List<string> errors)
    {
        foreach (string dependency in dependencies)
        {
            if (!DependencyReference.TryGetLocalProcessName(dependency, out string processName))
                continue;

            if (string.IsNullOrWhiteSpace(processName))
            {
                errors.Add(
                    $"{source}: SlimFaas/DependsOn '{dependency}' must name a process after " +
                    $"'{DependencyReference.LocalProcessPrefix}'.");
            }
            else if (!processes.ContainsKey(processName))
            {
                errors.Add(
                    $"{source}: SlimFaas/DependsOn '{dependency}' does not match an entry under processes.");
            }
        }
    }

    private static void ValidatePort(string name, int port, List<string> errors)
    {
        if (port is < IPEndPoint.MinPort or > IPEndPoint.MaxPort)
            errors.Add($"{name} must be between 1 and 65535.");
    }

    private static void ValidatePortRange(string name, int firstPort, int count, List<string> errors)
    {
        ValidatePort(name, firstPort, errors);
        if (firstPort > IPEndPoint.MaxPort - count + 1)
            errors.Add($"{name} range exceeds 65535.");
    }

    private static bool ContainsPortTemplate(string value)
        => value.Contains("{port}", StringComparison.Ordinal);

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^[a-z0-9_-]{3,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex FunctionNamePattern();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_.-]{0,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProcessNamePattern();
}

public sealed class LocalManifestException : Exception
{
    public LocalManifestException()
    {
    }

    public LocalManifestException(string message) : base(message)
    {
    }

    public LocalManifestException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
