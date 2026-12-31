using Avalonia.Threading;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>Looks into the watched folder again and again, away from the window, because a server can take long to answer.</summary>
internal sealed class InboxWatcher
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(30) };
    private Task? _looking;
    private int _changes;

    /// <summary>Which call of <see cref="Watch"/> is in force.</summary>
    private int _watch;

    /// <summary>The last call of <see cref="SeenAsync"/> for each file that is still on its way.</summary>
    private readonly Dictionary<string, Task<FoundFile>> _seeing = [];

    public Inbox Inbox { get; }
    public Exception? Problem { get; private set; }
    public bool HasLooked { get; private set; }

    /// <summary>The list, a mark or the state of the folder is different now.</summary>
    public event Action? Changed;

    /// <summary>Files that became unread.</summary>
    public event Action<IReadOnlyList<string>>? Arrived;

    public InboxWatcher(Inbox inbox)
    {
        Inbox = inbox;
        _timer.Tick += (_, _) => _ = LookAsync();
        if (inbox.Folder is not null) _timer.Start();
    }

    public void Watch(string folder)
    {
        Inbox.Watch(folder);
        (HasLooked, Problem) = (false, null);
        _changes++;
        _watch++;
        // A look into the folder from before may still wait for its server.
        _looking = null;
        _seeing.Clear();
        _timer.Start();
        Changed?.Invoke();
        _ = LookAsync();
    }

    public void Change(Func<Inbox, bool> change)
    {
        if (change(Inbox))
        {
            _changes++;
            Changed?.Invoke();
        }
    }

    /// <summary>The user opened a file, or changed it here. The way it is now counts as read.</summary>
    public async Task SeenAsync(string path)
    {
        if (Inbox.NameOf(path) is not { } name) return;
        _changes++;
        var reading = _seeing[path] = Task.Run(() =>
        {
            try { return new FileInfo(path) is { Exists: true } info ? new FoundFile(name, info.LastWriteTimeUtc, info.Length) : default; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException) { return default; }
        });
        var file = await reading;
        // A later call knows better.
        if (_seeing.GetValueOrDefault(path) != reading) return;
        _seeing.Remove(path);
        _changes++;
        if (file.Name is not null && Inbox.NameOf(path) == name) Change(i => i.Seen(file, DateTime.UtcNow));
    }

    /// <summary>One look at a time: the next one waits for a server that does not answer.</summary>
    public Task LookAsync() => _looking is { IsCompleted: false } running ? running : _looking = LookOnceAsync();

    private async Task LookOnceAsync()
    {
        if (Inbox.Folder is not { } folder) return;
        IReadOnlyList<FoundFile>? found;
        Exception? problem;
        int changes, watch = _watch;
        do
        {
            (changes, found, problem) = (_changes, null, null);
            var marked = Inbox.Marked();
            try { found = await Task.Run(() => Inbox.Look(folder, marked)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { problem = e; }
            if (_watch != watch) return;
            while (_seeing.Count > 0 && problem is null)
            {
                await Task.WhenAll(_seeing.Values);
                // Lets the calls that waited for these go on first.
                await Task.Yield();
                if (_watch != watch) return;
            }
            // What was seen can be older than a file that the user saved in the meantime.
        } while (changes != _changes && problem is null);
        var different = !HasLooked || Problem?.GetType() != problem?.GetType() || Problem?.HResult != problem?.HResult;
        // Report a change once, including a background check with no inbox window on screen.
        if (different && problem is not null) ProblemLog.Report(ProblemStage.Inbox, problem);
        (HasLooked, Problem) = (true, problem);
        IReadOnlyList<string> fresh = [];
        if (found is not null)
        {
            (fresh, var changed) = Inbox.Update(found, DateTime.UtcNow);
            different |= changed;
        }
        if (different) Changed?.Invoke();
        if (fresh.Count > 0) Arrived?.Invoke(fresh);
    }
}
