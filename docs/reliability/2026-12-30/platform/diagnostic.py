"""Add timing and connection labels to a disposable source tree. No request bodies."""
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "2026-12-29/ready"))
import ready
from ready import replace


def install(root):
    ready.install(root)
    base = root / "src/SlimData"
    snapshots = base / "SlimPersistentState.Snapshots.cs"
    anchor = "            // Snapshotting owns its lifetime once the log entry has been applied."
    replace(snapshots, anchor, '''            WalStudy.Record("trigger", WalStudy.Start(), entry.Index, (long)LastSnapshotTrigger);
''' + anchor)
    anchor = "            _committedSnapshot = new StateSnapshot(writer.Destination);"
    # The second occurrence has different indentation.
    replace(snapshots, "            writer.Commit();\n" + anchor, '''            long publishing = WalStudy.Start();
            writer.Commit();
''' + anchor + '''
            WalStudy.Record("publish", publishing, _committedSnapshot.Index, writer.Destination.Length);''')
    anchor = "                candidate.File.Delete();"
    replace(snapshots, anchor, '''            {
                long removing = WalStudy.Start();
''' + anchor + '''
                WalStudy.Record("retireSnapshot", removing, candidate.Index);
            }''')
    coordinator = base / "SlimDataCommandBatchCoordinator.cs"
    anchor = "            if (responses.Length != batch.Count)"
    replace(coordinator, anchor, '''            WalStudy.Record("replicate", startedAt, operationCount, payloadBytes,
                FormattableString.Invariant($"{batch.Count},{maxQueueWait}"));
''' + anchor)

    http = root / "src/SlimFaas/ApplicationHttpMetrics.cs"
    replace(http, "    private static string? SlimDataOperation", "    internal static string? SlimDataOperation")
    program = root / "src/SlimFaas/Program.cs"
    anchor = "WebApplication app = builder.Build();"
    replace(program, anchor, anchor + '''
app.Use(async (context, next) =>
{
    var connection = context.Connection;
    var request = context.Request;
    string? label = null;
    if (connection.LocalPort == uri.Port)
    {
        label = ApplicationHttpMetrics.SlimDataOperation(request) ?? "private";
        if (label == "raft")
        {
            label = request.Headers["X-Raft-Message-Type"].ToString() switch
            {
                "AppendEntries" => request.Headers["X-Raft-Entries-Count"].ToString() == "0" ? "heartbeat" : "appendRpc",
                "InstallSnapshot" => "snapshotRpc",
                "Vote" or "PreVote" or "RequestVote" => "election",
                _ => "otherRaft"
            };
        }
    }
    else if (request.Path == "/metrics")
        label = "metrics";
    else if (request.Path.StartsWithSegments("/function", StringComparison.OrdinalIgnoreCase))
        label = "gatewaySync";
    if (label is null)
    {
        await next(context);
        return;
    }
    long begin = WalStudy.Start();
    await next(context);
    WalStudy.Record("http", begin, connection.LocalPort, connection.RemotePort,
        FormattableString.Invariant($"{label},{context.Response.StatusCode},{request.ContentLength ?? -1},{context.Response.ContentLength ?? -1}"));
});''')


if __name__ == "__main__":
    install(Path(sys.argv[1]))
