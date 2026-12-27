using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Fast.Protocol;

namespace FastPdf.App;

/// <summary>The first window owns the pipe. Later launches forward a request and leave.</summary>
internal sealed partial class SingleInstance : IDisposable
{
    private IDisposable? _server;
    public ToolRequests Requests { get; } = new();
    public string? FirstLocalFile { get; private set; }

    /// <summary>Another window owns the pipe and this process opens its own all the same.</summary>
    public bool IsSecondWindow { get; private set; }

    /// <summary>Null means this process should open a window. Only a checked request can reach it.</summary>
    [SupportedOSPlatform("windows")]
    public int? Start(string[] files, bool requested)
    {
        StandardRequest? input = null;
        try
        {
            if (requested)
            {
                var (request, result) = StandardRequest.Read(FastProgram.FastPdf, Requests.Offers);
                if (request is null) return result;
                input = request;
                // Reserve the first request before other callers can reach the server.
                var (answer, first) = Requests.PrepareStart(input.Request.Action, RequestConnections.IsLocalFile);
                if (answer.Code != Code.Taken)
                {
                    input.Reply(answer);
                    return 0;
                }
                FirstLocalFile = first;
            }

            _server = new PipeServer(FastProgram.FastPdf, Requests);
            input?.Reply(new Answer(Code.Taken));
            return null;
        }
        catch (Exception e) when (e is Win32Exception or UnauthorizedAccessException or IOException)
        {
            // Another program may have claimed the name between Read and creation of the server.
            if (input is not null)
            {
                input.Reply(new Answer(Code.Busy));
                return 0;
            }
            if (requested) return 2;
            // A raised process cannot be a client either. A regular double-click can still open its own window.
            if (e is UnauthorizedAccessException || Environment.ProcessPath is not { } program) return null;
            var action = ToolRequests.FromFiles(files);
            var outcome = ToolRequests.HandOver(TryOwn,
                () => PipeClient.Ask(FastProgram.FastPdf, program, new Request(action)).GetAwaiter().GetResult(),
                () => Environment.TickCount64, Thread.Sleep);
            if (outcome is Handover.Taken) return 0;
            IsSecondWindow = outcome is Handover.SecondWindow;
            if (outcome is Handover.Owner or Handover.OwnWindow or Handover.SecondWindow) return null;

            // The file may already be on screen. Do not send again or open another copy.
            var message = outcome is Handover.NoAnswer
                ? "沒有收到回覆。請先查看已開啟的 FastPdf 視窗，確認文件是否已經開啟。"
                : "已開啟的 FastPdf 目前無法接收這項要求。請稍後再試。";
            _ = MessageBox(0, message, "FastPdf", 0x30);
            return 1;
        }
    }

    [SupportedOSPlatform("windows")]
    private bool TryOwn()
    {
        try
        {
            _server = new PipeServer(FastProgram.FastPdf, Requests);
            return true;
        }
        catch (Exception e) when (e is Win32Exception or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        Requests.Stop();
        _server?.Dispose();
    }

    [LibraryImport("user32", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint owner, string message, string title, uint type);
}
