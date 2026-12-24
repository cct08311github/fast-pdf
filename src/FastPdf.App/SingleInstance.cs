using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace FastPdf.App;

/// <summary>Keeps one running copy per user session. Later copies hand over their files and exit.</summary>
internal sealed partial class SingleInstance : IDisposable
{
    private static readonly string Name = $"FastPdf-{Environment.UserName}-{SessionId()}";

    private const int MaxMessageBytes = 64 * 1024;

    private readonly Mutex? _mutex;
    private readonly CancellationTokenSource _stop = new();

    private SingleInstance(Mutex? mutex) => _mutex = mutex;

    private static int SessionId()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return process.SessionId;
    }

    /// <summary>Null when another copy is running and took the files.</summary>
    public static SingleInstance? TryBecomeFirst(string[] files)
    {
        Mutex mutex;
        try
        {
            mutex = new Mutex(false, Name, out var created);
            if (created) return new SingleInstance(mutex);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            // The other copy runs as administrator, and Windows keeps the two apart.
            return new SingleInstance(null);
        }
        try
        {
            using var pipe = new NamedPipeClientStream(".", Name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(3000);
            if (OperatingSystem.IsWindows()) AllowSetForegroundWindow(-1);
            pipe.Write(Encoding.UTF8.GetBytes(string.Join('\n', files)));
            mutex.Dispose();
            return null;
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
        {
            // The other copy does not answer. Opening a second window is better than doing nothing.
            return new SingleInstance(mutex);
        }
    }

    public void Listen(Action<string[]> open) => _ = Task.Run(async () =>
    {
        const int shortest = 500, longest = 30_000;
        var pause = shortest;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(Name, PipeDirection.In, 4, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                pause = shortest;
                await pipe.WaitForConnectionAsync(_stop.Token);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                limit.CancelAfter(TimeSpan.FromSeconds(5));
                var buffer = new byte[MaxMessageBytes];
                var length = await pipe.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, limit.Token);
                open(Encoding.UTF8.GetString(buffer, 0, length).Split('\n', StringSplitOptions.RemoveEmptyEntries));
            }
            catch (OperationCanceledException)
            {
                // Either the program is closing, or the sender stopped half way.
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Another copy may hold the name, for a moment or as long as it runs.
                await Task.Delay(pause);
                pause = Math.Min(pause * 2, longest);
            }
        }
    });

    public void Dispose()
    {
        _stop.Cancel();
        _mutex?.Dispose();
    }

    [LibraryImport("user32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);
}
