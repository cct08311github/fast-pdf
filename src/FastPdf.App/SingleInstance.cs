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
                // Reserve the first request before other callers can reach the server. A local startup
                // file goes straight to OpenStartTabs, never through the queue as a second open.
                if (input.Action is OpenAction { Temporary: false, Files: [{ Page: null } file] } && RequestConnections.IsLocal(file.Path))
                    FirstLocalFile = file.Path;
                else if (Requests.Enqueue(input.Action).Code != Code.Taken)
                {
                    input.Reply(new Answer(Code.Busy));
                    return 0;
                }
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
            var request = new Request(ToolRequests.FromFiles(files));
            var reply = PipeClient.Ask(FastProgram.FastPdf, program, request).GetAwaiter().GetResult();
            if (ToolRequests.MayOpenHere(reply.Delivery)) return null;
            if (reply.Answer?.Code == Code.Taken) return 0;

            // The file may already be on screen. Do not send again or open another copy.
            var message = reply.Delivery == Delivery.NoAnswer
                ? "沒有收到回覆。請先查看已開啟的 FastPdf 視窗，確認文件是否已經開啟。"
                : "已開啟的 FastPdf 目前無法接收這項要求。請稍後再試。";
            _ = MessageBox(0, message, "FastPdf", 0x30);
            return 1;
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
