"""Trace queue boundaries on a disposable native build. No changes to the protocol."""
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "account"))
import ledger
from ledger import replace


def install(root):
    ledger.install(root)
    base = root / "src/SlimData"
    # Join the exact set and order of producer batches on each replica.
    replace(base / "WalStudy.cs", "{rejected},{counts}", """{rejected},{counts},{string.Join('|', Array.ConvertAll(envelope.Requests, static r => r.RequestId))}""")
    producer = base / "MultiRateAdaptiveBatcher.cs"
    replace(producer, "        long? FlushDeadlineTimestamp);", """        long? FlushDeadlineTimestamp)
    {
        public long Admitted { get; } = WalStudy.Start();
    }""")
    replace(producer, "DrainBatch(readyKind);", """DrainBatch(readyKind, out var end, out var left, out var bytes);
                if (batch.Count > 0)
                {
                    var items = new System.Text.StringBuilder();
                    foreach (var item in batch)
                        items.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"{item.Admitted}:{(int)((SlimDataBatchOperation)item.Request).Kind}|");
                    WalStudy.Record("drain", end, batch.Count, bytes,
                        FormattableString.Invariant($"{end},{left},{items}"));
                }""")
    replace(producer, "DrainBatch(Kind kind)", "DrainBatch(Kind kind, out long end, out int left, out long bytes)")
    replace(producer, "            return batch;", """            left = kind.Queue.Count;
            bytes = usedBytes;
            end = WalStudy.Start();
            return batch;""")
    service = root / "src/SlimFaas/Database/SlimDataService.cs"
    anchor = "        var payload = MemoryPackExactSerializer.Serialize(request);"
    replace(service, anchor, """        long sealing = WalStudy.Start();
""" + anchor + """
        long sent = WalStudy.Start();
        WalStudy.Record("sealed", sealing, sequence, payload.Length,
            FormattableString.Invariant($"{request.RequestId},{sealing},{sent},{Stopwatch.Frequency},{batch.Count}"));""")
    anchor = "                partition.LastSuccessfulSequence = sequence;"
    replace(service, anchor, """                WalStudy.Record("ack", sent, sequence, attempt,
                    FormattableString.Invariant($"{request.RequestId},{WalStudy.Start()}"));
""" + anchor)
    coordinator = base / "SlimDataCommandBatchCoordinator.cs"
    anchor = "                await Task.Delay(CoalesceWindow, _shutdown.Token).ConfigureAwait(false);"
    replace(coordinator, anchor, """                int initial = _channel.Reader.Count;
                long begin = WalStudy.Start();
""" + anchor + """
                int ready = _channel.Reader.Count;""")
    anchor = "                RemoveFromQueueStatistics(batch, payloadBytes);"
    replace(coordinator, anchor, """                long selected = WalStudy.Start();
                int left = _channel.Reader.Count;
                string ids = string.Join('|', batch.ConvertAll(static item => item.Request.RequestId));
                WalStudy.Record("select", begin, batch.Count, payloadBytes,
                    FormattableString.Invariant($"{begin},{selected},{initial},{ready},{left},{ids}"));
""" + anchor)


if __name__ == "__main__":
    install(Path(sys.argv[1]))
