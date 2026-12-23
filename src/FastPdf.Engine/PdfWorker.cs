namespace FastPdf.Engine;

/// <summary>Lower value runs first.</summary>
public enum PdfPriority { Visible = 0, Neighbor = 1, Print = 2, Search = 3, Background = 4 }

/// <summary>
/// The single thread that may call PDFium. PDFium is not thread-safe, so every document
/// shares this queue and visible pages always go first.
/// </summary>
public sealed class PdfWorker
{
    private sealed record Job(PdfPriority Priority, Action Run);

    public static PdfWorker Shared { get; } = new();

    private readonly PriorityQueue<Job, (int, long)> _queue = new();
    private readonly object _gate = new();
    private long _sequence;
    private int _threadId;

    private PdfWorker()
    {
        var thread = new Thread(Loop) { IsBackground = true, Name = "PDFium" };
        thread.Start();
    }

    internal bool IsWorkerThread => Environment.CurrentManagedThreadId == _threadId;

    /// <summary>True when a more urgent job than <paramref name="current"/> is waiting.</summary>
    internal bool HasMoreUrgent(PdfPriority current)
    {
        lock (_gate) return _queue.TryPeek(out var next, out _) && next.Priority < current;
    }

    public Task<T> RunAsync<T>(PdfPriority priority, Func<T> work, CancellationToken ct = default)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Execute()
        {
            if (ct.IsCancellationRequested) { done.TrySetCanceled(ct); return; }
            try { done.TrySetResult(work()); }
            catch (YieldException) { Enqueue(new Job(priority, Execute)); }
            catch (OperationCanceledException) { done.TrySetCanceled(ct); }
            catch (Exception e) { done.TrySetException(e); }
        }
        Enqueue(new Job(priority, Execute));
        return done.Task;
    }

    public Task RunAsync(PdfPriority priority, Action work, CancellationToken ct = default) =>
        RunAsync(priority, () => { work(); return true; }, ct);

    private void Enqueue(Job job)
    {
        lock (_gate)
        {
            _queue.Enqueue(job, ((int)job.Priority, _sequence++));
            Monitor.Pulse(_gate);
        }
    }

    private void Loop()
    {
        _threadId = Environment.CurrentManagedThreadId;
        Native.FPDF_InitLibrary();
        while (true)
        {
            Job job;
            lock (_gate)
            {
                while (_queue.Count == 0) Monitor.Wait(_gate);
                job = _queue.Dequeue();
            }
            job.Run();
        }
    }
}

/// <summary>Thrown by a job that stopped early so a more urgent one can run; the job is queued again.</summary>
internal sealed class YieldException : Exception;
