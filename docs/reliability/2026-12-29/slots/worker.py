"""Trace proof-bearing worker responses in an archived Native AOT runtime."""
import sys
from pathlib import Path

from probe import install as probe, replace


def install(root):
    probe(root)
    runtime = root / "src/SlimFaas"
    path = root / "src/SlimData/TailProbe.cs"
    anchor = "case SlimDataBatchOperationKind.ListCallback:"
    replace(path, anchor, '''case SlimDataBatchOperationKind.HttpAdmission:
                    Mark("admission", operation.RequestId, start, batch.RequestId);
                    break;
                ''' + anchor)
    anchor = "else if (result.Kind == SlimDataBatchOperationKind.ListCallback)"
    replace(path, anchor, '''else if (result.Kind == SlimDataBatchOperationKind.HttpAdmission)
                    Mark("settled", result.RequestId, end,
                        FormattableString.Invariant($"{response.RequestId},{result.Applied},{result.ElementId}"));
                ''' + anchor)
    anchor = 'var operation = NewOperation(SlimDataBatchOperationKind.HttpAdmission, "Queue:" + mutation.Function);'
    replace(runtime / "Database/SlimDataService.cs", anchor, anchor + '''
        if (mutation.Action == HttpAdmissionAction.WorkerResponse)
            TailProbe.Mark("response", mutation.Id, 0, operation.RequestId);''')
    worker = runtime / "Workers/SlimQueuesWorker.cs"
    anchor = "pending.Add(admission!.CompleteAsync(owner.FunctionName, owner.Id, next.StatusCode,"
    replace(worker, anchor, '''TailProbe.Mark("collected", owner.Id, 0,
                            FormattableString.Invariant($"{pending.Count},{remaining + 1}"));
                        ''' + anchor)
    anchor = "                            owned.Remove(owner.Id);"
    replace(worker, anchor, '''                        {
                            owned.Remove(owner.Id);
                            TailProbe.Mark("released", owner.Id, 0,
                                FormattableString.Invariant($"{owner.TryNumber},{owner.Generation}"));
                        }''')


if __name__ == "__main__":
    install(Path(sys.argv[1]))
