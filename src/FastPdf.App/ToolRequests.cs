using System.Threading.Channels;
using Fast.Protocol;

namespace FastPdf.App;

/// <summary>Accept work while the window is starting. Never block a pipe on a dialog or a slow file.</summary>
internal sealed class ToolRequests : IReceiver
{
    private static readonly string[] Actions = ["open", "compare", "merge", "word", "batch", "find", "show"];

    // Each request can be a megabyte. A full queue must return Busy, not discard a previously accepted request.
    private readonly Channel<RequestAction> _pending = Channel.CreateBounded<RequestAction>(
        new BoundedChannelOptions(8) { SingleReader = true, AllowSynchronousContinuations = false });
    // Foreground requests have no payload or side effects. One wake-up suffices even during a modal dialog.
    private readonly Channel<ShowAction> _show = Channel.CreateBounded<ShowAction>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });

    public static string Capabilities() =>
        Format.Capabilities(FastProgram.FastPdf, typeof(ToolRequests).Assembly.GetName().Version!.ToString(3), Actions);

    public bool Offers(string action) => Array.IndexOf(Actions, action) >= 0;

    public ValueTask<Answer> Take(RequestAction action) => new(Enqueue(action));

    /// <summary>Use the early drawing path or the queue, never both for the same request.</summary>
    internal (Answer Answer, string? FirstFile) PrepareStart(RequestAction action, Func<string, bool> isLocal) =>
        action is OpenAction { Temporary: false, Files: [{ Page: null } file] } && isLocal(file.Path)
            ? (new Answer(Code.Taken), file.Path)
            : (Enqueue(action), null);

    private Answer Enqueue(RequestAction action)
    {
        var queued = action is ShowAction show ? _show.Writer.TryWrite(show) : _pending.Writer.TryWrite(action);
        return new(queued ? Code.Taken : Code.Busy);
    }

    public IAsyncEnumerable<RequestAction> ReadAllAsync() => _pending.Reader.ReadAllAsync();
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
}
