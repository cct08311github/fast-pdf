using Avalonia.Threading;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>Looks into the watched folder again and again, away from the window, because a server can take long to answer.</summary>
internal sealed class InboxWatcher
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(30) };
    private Task? _looking;
    private int _changes;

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
        // A look into the folder from before may still wait for its server.
        _looking = null;
        _timer.Start();
        Changed?.Invoke();
        _ = LookAsync();
    }

    public void Change(Func<Inbox, bool> change)
    {
        if (change(Inbox)) Changed?.Invoke();
    }

    /// <summary>The user opened a file, or changed it here. The way it is now counts as read.</summary>
    public async Task SeenAsync(string path)
    {
        if (Inbox.NameOf(path) is not { } name) return;
        _changes++;
        var file = await Task.Run(() =>
        {
            try { return new FileInfo(path) is { Exists: true } info ? new FoundFile(name, info.LastWriteTimeUtc, info.Length) : default; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return default; }
        });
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
        int changes;
        do
        {
            (changes, found, problem) = (_changes, null, null);
            try { found = await Task.Run(() => Inbox.Look(folder)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { problem = e; }
            if (Inbox.Folder != folder) return;
            // What was seen can be older than a file that the user saved in the meantime.
        } while (changes != _changes);
        var different = !HasLooked || Problem?.GetType() != problem?.GetType();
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
