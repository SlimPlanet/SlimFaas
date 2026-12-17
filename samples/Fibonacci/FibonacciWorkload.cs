namespace FibonacciSample;

internal sealed class RequestCounter
{
    private int _inProgress;
    private int _completed;

    public void Begin() => Interlocked.Increment(ref _inProgress);

    public void End()
    {
        Interlocked.Decrement(ref _inProgress);
        Interlocked.Increment(ref _completed);
    }

    public int  InProgress => _inProgress;
    public int  Completed  => _completed;
    public string State    => _inProgress > 0 ? "processing" : "idle";
}

internal sealed class Fibonacci
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Resolved from the DI container as an instance service by the endpoints.")]
    public long Run(int i)
    {
        if (i <= 2)
        {
            return 1;
        }

        return Run(i - 1) + Run(i - 2);
    }
}
