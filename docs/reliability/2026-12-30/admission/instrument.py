"""Add timing points to a source archive. Do not compare this binary to an official role."""
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "platform"))
import diagnostic
from diagnostic import replace


def install(root):
    if (root / ".git").exists():
        raise ValueError("Use git archive")
    diagnostic.install(root)
    data = root / "src/SlimData"
    app = root / "src/SlimFaas"
    path = data / "ClusterFiles/ClusterFileSync.cs"
    anchor = "        await using var _ = await _idLock.AcquireAsync(id, contentLengthBytes, ct);"
    replace(path, anchor, '''        long waitingForTransfer = WalStudy.Start();
''' + anchor + '''
        WalStudy.Record("transfer", waitingForTransfer, 1, contentLengthBytes, id);
        long saving = WalStudy.Start();''')
    anchor = '        // 2) Broadcast "announce-only"'
    replace(path, anchor, '''        WalStudy.Record("save", saving, 0, put.Length, id);
        long announcing = WalStudy.Start();
''' + anchor)
    anchor = "        return put;"
    replace(path, anchor, '''        WalStudy.Record("announce", announcing, 0, put.Length, id);
''' + anchor)
    path = data / "ClusterFiles/DiskFileRepository.cs"
    anchor = "                        hash.AppendData(buffer, 0, read);"
    replace(path, anchor, '''                        long hashing = WalStudy.Start();
''' + anchor + '''
                        WalStudy.Record("hash", hashing, 0, read, id);
                        long writing = WalStudy.Start();''')
    anchor = "                        total += read;"
    replace(path, anchor, '''                        WalStudy.Record("write", writing, 0, read, id);
''' + anchor)
    anchor = "                _durability.FlushFile(fs);"
    replace(path, anchor, '''                long syncing = WalStudy.Start();
''' + anchor + '''
                WalStudy.Record("fsync", syncing, 0, total, id);''')
    path = app / "Data/FileAdmissionService.cs"
    anchor = "            FileReplicaProof[] copies;"
    replace(path, anchor, anchor + '''
            long confirming = WalStudy.Start();''')
    anchor = "            var result = new PreparedFileAdmission("
    replace(path, anchor, '''            WalStudy.Record("copies", confirming, copies.Length, put.Length, fileId);
''' + anchor)
    path = app / "Endpoints/FunctionEndpointsHelpers.cs"
    anchor = "                await db!.SetQueueMetadataAsync(metaKey, metaBytes);"
    replace(path, anchor, '''            {
                long publishing = SlimData.WalStudy.Start();
''' + anchor + '''
                SlimData.WalStudy.Record("metadata", publishing, 0, put.Length, offloadedFileId);
            }''')
    path = app / "Endpoints/AsyncFunctionEndpoints.cs"
    anchor = "        string id;"
    replace(path, anchor, '''        long admitting = WalStudy.Start();
''' + anchor)
    anchor = '''        if (logger.IsEnabled(LogLevel.Trace))
            logger.LogAsyncAdmissionStage("commit-confirmed"'''
    replace(path, anchor, '''        WalStudy.Record("admitted", admitting, 0, bin.Length, id + "," + customRequest.OffloadedFileId);
''' + anchor)
    path = app / "Workers/SlimQueuesWorker.cs"
    anchor = "            FilePullResult pulled = await fileSync.PullFileIfMissingAsync("
    replace(path, anchor, '''            long retrieving = WalStudy.Start();
''' + anchor)
    anchor = "            if (pulled.Stream is null)"
    replace(path, anchor, '''            WalStudy.Record("pull", retrieving, 0, metadata.Length, queueElementId);
''' + anchor)
    anchor = "                        var owner = settled.Request;"
    replace(path, anchor, anchor + '''
                        if (result.Applied && settled.StatusCode == 204)
                            WalStudy.Record("confirmed", WalStudy.Start(), 0, 0, owner.Id);''')
    anchor = '                    logger.LogAsyncDeliveryStage("ack-command-confirmed",'
    replace(path, anchor, '''                    if (completed.StatusCode == 204)
                        WalStudy.Record("confirmed", WalStudy.Start(), 0, 0, request.Id);
''' + anchor)
    anchor = "            await fileSync.BroadcastFileDeleteAsync(fileId, CancellationToken.None).ConfigureAwait(false);"
    replace(path, anchor, '''            long deleting = WalStudy.Start();
''' + anchor + '''
            WalStudy.Record("cleanup", deleting, 0, 0, fileId);''')
    path = data / "SlimPersistentState.cs"
    anchor = '            WalStudy.Record("apply", applying,'
    replace(path, anchor, '''            var observed = _state.Queue("Queue:benchmark-latency");
            WalStudy.Record("stock", WalStudy.Start(), observed.Count, observed.Bytes,
                FormattableString.Invariant($"{observed.Items.FirstOrDefault()?.InsertTimeStamp ?? 0},{observed.Active.Count()}"));
''' + anchor)


if __name__ == "__main__":
    install(Path(sys.argv[1]))
