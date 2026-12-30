using System.ComponentModel;
using System.Threading.Channels;
using Fast.Protocol;

namespace FastPdf.App;

/// <summary>Accept work while the window is starting. Never block a pipe on a dialog or a slow file.</summary>
internal sealed class ToolRequests : IReceiver
{
    private static readonly string[] Actions = ["open", "compare", "merge", "word", "batch", "find", "show"];

    // Each request can be a megabyte, so what waits is limited by size, not only by number. A full queue must
    // return Busy, not discard a previously accepted request.
    private const int MaxWaiting = 512, MaxCharacters = 8_000_000, PerFile = 64;
    private readonly Channel<RequestAction> _pending = Channel.CreateUnbounded<RequestAction>(
        new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
    private readonly Lock _room = new();
    private int _waiting;
    private long _characters;
    // Foreground requests have no payload or side effects. One wake-up suffices even during a modal dialog.
    private readonly Channel<ShowAction> _show = Channel.CreateBounded<ShowAction>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });

    public static string Capabilities() =>
        Format.Capabilities(FastProgram.FastPdf, typeof(ToolRequests).Assembly.GetName().Version!.ToString(3), Actions);

    public static bool Offers(string action) => Array.IndexOf(Actions, action) >= 0;

    // A failed exchange ends this launch. Only unexpected errors warrant a local startup diagnostic.
    internal static int ReadFailure(Exception error, Action<Exception> fatal)
    {
        if (error is not (Win32Exception or UnauthorizedAccessException or IOException)) fatal(error);
        return 2;
    }

    bool IReceiver.Offers(string action) => Offers(action);

    // FastPdf never needs to identify a foreground window by the caller's process id.
    public ValueTask<Answer> Take(Request request, int caller) => new(Enqueue(request.Action));

    /// <summary>Use the early drawing path or the queue, never both for the same request.</summary>
    internal (Answer Answer, string? FirstFile) PrepareStart(RequestAction action, Func<string, bool> isLocal) =>
        action is OpenAction { Temporary: false, Files: [{ Page: null } file] } && isLocal(file.Path)
            ? (new Answer(Code.Taken), file.Path)
            : (Enqueue(action), null);

    private Answer Enqueue(RequestAction action)
    {
        var queued = action is ShowAction show ? _show.Writer.TryWrite(show) : TryQueue(action);
        return new(queued ? Code.Taken : Code.Busy);
    }

    private bool TryQueue(RequestAction action)
    {
        var weight = Weight(action);
        // Several pool threads can be here at once. The room is checked and taken in one step.
        lock (_room)
        {
            if (_waiting >= MaxWaiting || weight > MaxCharacters - _characters || !_pending.Writer.TryWrite(action)) return false;
            _waiting++;
            _characters += weight;
            return true;
        }
    }

    private static long Weight(RequestAction action) => action switch
    {
        OpenAction open => Weight(open.Files),
        FilesAction files => Weight(files.Files),
        FindAction find => (find.Text?.Length ?? 0) + (find.Folder?.Length ?? 0),
        _ => 0,
    };

    private static long Weight(IReadOnlyList<FileRef> files) =>
        files.Sum(f => (long)f.Path.Length + (f.Volume?.Length ?? 0) + (f.FileId?.Length ?? 0) + PerFile);

    /// <summary>Accepted requests that the window has not taken up yet, not counting the wish to be shown.</summary>
    internal bool HasWaiting => Volatile.Read(ref _waiting) > 0;

    public async IAsyncEnumerable<RequestAction> ReadAllAsync()
    {
        await foreach (var action in _pending.Reader.ReadAllAsync())
        {
            lock (_room)
            {
                _waiting--;
                _characters -= Weight(action);
            }
            yield return action;
        }
    }

    public IAsyncEnumerable<ShowAction> ReadShowsAsync() => _show.Reader.ReadAllAsync();

    public void Stop()
    {
        _pending.Writer.TryComplete();
        _show.Writer.TryComplete();
    }

    public static RequestAction FromFiles(string[] files) =>
        files.Length == 0 ? new ShowAction() : new OpenAction([.. files.Select(f => new Place(f))]);

    /// <summary>Only for an ordinary launch. The shared library handles forwarding --request itself.</summary>
    public static bool MayOpenHere(Delivery delivery) =>
        delivery is Delivery.NotRunning or Delivery.Invalid or Delivery.NotAllowed or Delivery.NotSent;

    /// <summary>
    /// What an ordinary launch does when it could not make the pipe. A busy window accepted nothing, so it is asked
    /// again for a few seconds; it may also have closed by then, and this launch takes its place. When there is no
    /// window but the pipe cannot be made, another launch may be taking it, so that one is asked for a moment.
    /// A pipe that can be made after all means the other window has closed.
    /// </summary>
    /// <param name="own">Tries to make the pipe.</param>
    /// <param name="ask">Sends a new request.</param>
    /// <param name="now">In milliseconds.</param>
    internal static Handover HandOver(Func<bool> own, Func<Reply> ask, Func<long> now, Action<int> sleep)
    {
        var until = now() + 3000;
        long? gone = null;
        while (true)
        {
            var reply = ask();
            if (reply.Delivery == Delivery.NotRunning)
            {
                if (own()) return Handover.Owner;
                gone ??= now() + 1000;
                if (now() >= gone) return Handover.OwnWindow;
                if (now() >= until) return Handover.Refused;
                sleep(100);
                continue;
            }
            gone = null;
            if (MayOpenHere(reply.Delivery)) return own() ? Handover.Owner : Handover.SecondWindow;
            if (reply.Delivery == Delivery.NoAnswer || reply.Answer?.Code == Code.NoAnswer)
            {
                // With the pipe free, the window that may have had the request has closed: the file cannot open twice.
                sleep(100);
                return own() ? Handover.Owner : Handover.NoAnswer;
            }
            if (reply.Answer?.Code == Code.Taken) return Handover.Taken;
            if (reply.Answer?.Code != Code.Busy || now() >= until) return Handover.Refused;
            sleep(100);
            if (own()) return Handover.Owner;
        }
    }
}

internal enum Handover
{
    /// <summary>The other window has the request.</summary>
    Taken,

    /// <summary>This process now owns the pipe and opens the window.</summary>
    Owner,

    /// <summary>Open a window without the pipe; no other window is there.</summary>
    OwnWindow,

    /// <summary>Open a window beside the one that owns the pipe.</summary>
    SecondWindow,

    Refused,

    /// <summary>The request may have arrived and the pipe is still taken. Do not send it again or open it here.</summary>
    NoAnswer,
}
