"""Add worker boundaries to an unpacked D runtime, never to the checkout."""
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tails"))
from instrument import overlay


def replace(path, anchor, code):
    source = path.read_text()
    if source.count(anchor) != 1:
        raise ValueError(f"{path}: absent or ambiguous anchor {anchor!r}")
    path.write_text(source.replace(anchor, code))


def install(root):
    overlay(root)
    runtime = root / "src/SlimFaas"
    probe = root / "src/SlimData/TailProbe.cs"
    replace(probe, "case SlimDataBatchOperationKind.ListRightPop: pops++; break;",
            '''case SlimDataBatchOperationKind.ListRightPop:
                    pops++;
                    Mark("pop", operation.RequestId, start, batch.RequestId);
                    break;''')
    replace(probe, "case SlimDataBatchOperationKind.ListCallback: callbacks++; break;",
            '''case SlimDataBatchOperationKind.ListCallback:
                    callbacks++;
                    Mark("callback", operation.RequestId, start, batch.RequestId);
                    foreach (var item in operation.CallbackItems)
                        Mark("ack", item.Id, start, operation.RequestId);
                    break;''')
    replace(probe, 'Mark("reserved", item.Id, end, response.RequestId);',
            '''Mark("reserved", item.Id, end, FormattableString.Invariant(
                            $"{response.RequestId},{result.RequestId},{item.TryNumber}"));
                else if (result.Kind == SlimDataBatchOperationKind.ListCallback)
                    Mark("confirmed", result.RequestId, end, response.RequestId);''')
    anchor = 'TailProbe.Mark("queued", operation.ElementId);'
    replace(runtime / "Database/SlimDataService.cs", anchor, anchor + '''
            else if (operation.Kind == SlimDataBatchOperationKind.ListCallback)
                TailProbe.Mark("submitted", operation.RequestId, 0,
                    operation.CallbackItems.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
            else if (operation.Kind == SlimDataBatchOperationKind.ListRightPop)
                TailProbe.Mark("submitted", operation.RequestId, 0,
                    operation.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));''')
    replace(runtime / "SendClient.cs", 'TailProbe.Mark("transport", elementId);',
            'TailProbe.Mark("transport", QueueElementId(customRequest));')
    worker = runtime / "Workers/SlimQueuesWorker.cs"
    anchor = "int availableSlots = Math.Max(0, maximumParallelism - inFlight);"
    replace(worker, anchor, anchor + '''
                if (functionName == "benchmark-latency")
                    TailProbe.Mark("slots", "-", 0, FormattableString.Invariant(
                        $"{maximumParallelism},{queueState.Available},{queueState.Running},{active.Count},{availableSlots}"));''')
    anchor = "_completedRequests.Enqueue(new CompletedHttpRequest(request, statusCode, error));"
    replace(worker, anchor, '''TailProbe.Mark("done", request.Id, 0,
                FormattableString.Invariant($"{statusCode},{request.TryNumber},{request.Generation}"));
            ''' + anchor)
    anchor = "statuses.Add(new QueueItemStatus(request.Id, completed.StatusCode));"
    replace(worker, anchor, '''TailProbe.Mark("collected", request.Id);
                ''' + anchor)
    anchor = '''if (processingRequests.TryGetValue(functionName, out var active))
                        active.Remove(request.Id);'''
    replace(worker, anchor, '''if (processingRequests.TryGetValue(functionName, out var active) && active.Remove(request.Id))
                        TailProbe.Mark("released", request.Id, 0,
                            FormattableString.Invariant($"{request.TryNumber},{request.Generation}"));''')


if __name__ == "__main__":
    install(Path(sys.argv[1]))
