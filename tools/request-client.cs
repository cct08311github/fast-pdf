using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

// The same executable is both caller and receiver. A second --request must go through its real pipe.
public static class RequestClient
{
    public static void Check(string program, string version, string data, string kept, string temporary, string locked)
    {
        using var user = WindowsIdentity.GetCurrent();
        if (!GetTokenInformation(user.AccessToken, 18, out var elevation, 4, out _) || elevation is not (1 or 3))
            throw new InvalidOperationException("Requests require a token that is not elevated by UAC.");

        void Run(string argument, Action<Process> check, int expectedExit = 0, bool useShell = false)
        {
            var redirect = !useShell && argument.Length != 0;
            using var process = Process.Start(new ProcessStartInfo(program, argument)
            {
                UseShellExecute = useShell, RedirectStandardInput = redirect, RedirectStandardOutput = redirect,
                WorkingDirectory = Path.GetDirectoryName(kept) ?? throw new InvalidDataException("Missing fixture directory.")
            }) ?? throw new InvalidOperationException("The viewer did not start.");
            try
            {
                check(process);
                if (!process.WaitForExit(8000)) throw new TimeoutException($"{argument} did not exit.");
                if (process.ExitCode != expectedExit) throw new InvalidOperationException($"{argument} exited with {process.ExitCode}.");
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    if (!process.WaitForExit(5000)) throw new TimeoutException("Could not stop the test process.");
                }
            }
        }

        Run("--capabilities", p =>
        {
            var info = Exchange(p, Array.Empty<byte>(), framed: false);
            if (info["actions"] is not JsonArray list) throw new InvalidDataException("Missing actions.");
            var actions = list.Select(a => a?.GetValue<string>() ?? throw new InvalidDataException("Missing action.")).OrderBy(a => a, StringComparer.Ordinal);
            if (info["program"]?.GetValue<string>() != "FastPdf" || info["program_version"]?.GetValue<string>() != version ||
                !actions.SequenceEqual(new[] { "batch", "compare", "find", "merge", "open", "show", "word" }))
                throw new InvalidDataException("Incorrect program, version or actions.");
        });

        void Send(string action, object fields, int code = 0) =>
            Run("--request", p => Request(p, action, fields, code));
        foreach (var invalid in new[] { "--request extra", "--capabilities extra" })
            Run(invalid, p => p.StandardInput.Close(), 2);
        // check-requests.ps1 also requires the fresh profile to have no error logs after these refusals.
        Run("--request", _ => { }, 2, useShell: true);
        Console.WriteLine("A launch without an input pipe was rejected.");
        // Even a complete JSON object is not a request until the caller closes its end of the pipe.
        // The five-second timer can start before we observe the protections. Bound it from both sides:
        // no early exit measured from launch, and no long wait after writing the unfinished input.
        var launched = Stopwatch.StartNew();
        Run("--request", p =>
        {
            const int extensionPoints = 6, imageLoad = 10;
            Wait(p, "startup protections", () =>
                GetProcessMitigationPolicy(p.SafeHandle, extensionPoints, out var extensions, 4) && (extensions & 1) == 1 &&
                GetProcessMitigationPolicy(p.SafeHandle, imageLoad, out var images, 4) && (images & 7) == 7);
            Console.WriteLine("Startup protections active before input.");
            var body = Encoding.UTF8.GetBytes("{\"version\":1,\"request_id\":\"unfinished\",\"action\":\"show\"}");
            p.StandardInput.BaseStream.Write(body, 0, body.Length);
            p.StandardInput.BaseStream.Flush();
            var waiting = Stopwatch.StartNew();
            if (launched.ElapsedMilliseconds >= 3000) throw new TimeoutException("Too late to measure the unfinished input timeout.");
            var output = Task.Run(() => p.StandardOutput.BaseStream.ReadByte());
            if (!p.WaitForExit(7000)) throw new TimeoutException("The viewer waited for unfinished input.");
            if (launched.ElapsedMilliseconds < 4000 || waiting.ElapsedMilliseconds < 1000 || !output.Wait(2000) || output.Result != -1)
                throw new InvalidDataException("Expected an input timeout with no reply.");
        }, 2);
        Console.WriteLine("Unfinished input timed out without a reply.");
        Run("--request", p => Reply(p, Array.Empty<byte>(), "", 1));
        Run("--request", p => Reply(p, new byte[] { 0xff }, "", 1));
        Run("--request", p => Reply(p, new byte[1048577], "", 2));
        Run("--request", p => Reply(p, Encoding.UTF8.GetBytes("{\"version\":2,\"request_id\":\"v2\",\"action\":\"show\"}"), "v2", 3));
        Send("search", new { text = "test", limit = 1 }, 4);
        Send("open", new { files = new[] { new { path = kept, page = 0 } } }, 1);
        foreach (var path in new[] { @"..\file.pdf", kept + ":stream", kept + "." })
            Send("open", new { files = new[] { new { path } } }, 5);
        Console.WriteLine("Capabilities and invalid requests passed.");

        var log = Path.Combine(data, "timing.log");
        IntPtr Rendered(Process process, string path, int count)
        {
            var title = Path.GetFileName(path) + " - FastPdf";
            var handle = IntPtr.Zero;
            Wait(process, title, () =>
            {
                handle = Window(process, title);
                if (handle == IntPtr.Zero || !File.Exists(log)) return false;
                // Do not prevent the viewer from appending the next measurement while polling.
                using var stream = File.Open(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd().Split('\n').Count(line => line.Contains(" to first page ")) >= count;
            });
            return handle;
        }

        void CheckState()
        {
            var lines = File.ReadAllLines(Path.Combine(data, "state.txt"));
            if (lines.Any(l => l.Contains(Path.GetFileName(temporary), StringComparison.OrdinalIgnoreCase)) ||
                !lines.Where(l => l.StartsWith("tab\t")).SequenceEqual(new[] { "tab\t" + kept }) ||
                !lines.Contains("current\t" + kept))
                throw new InvalidDataException("Temporary file remembered or persistent tab lost.");
            var seen = lines.Single(l => l.StartsWith("seen\t") && l.EndsWith("\t" + kept)).Split('\t');
            // The gap above page 2 may put the top edge just inside the end of page 1.
            if (double.Parse(seen[1], CultureInfo.InvariantCulture) is not (>= 0.99 and <= 1.01))
                throw new InvalidDataException("The viewer did not go to page 2.");
        }

        Run("--request", p =>
        {
            Request(p, "open", new { files = new[] { new { path = kept, page = 2 } } }, becomesWindow: true);
            var main = Rendered(p, kept, 1);
            Post(p, main, 0x112, 0xf020); // WM_SYSCOMMAND, SC_MINIMIZE
            Wait(p, "minimize", () => IsIconic(main));
            Send("show", new { });
            Wait(p, "show", () => !IsIconic(main) && IsWindowVisible(main));
            Send("open", new { files = new[] { new { path = temporary } }, temporary = true });
            Post(p, Rendered(p, temporary, 2), 0x10); // WM_CLOSE
        });
        CheckState();
        Console.WriteLine("First request, answer length, show, open and temporary passed.");

        Run("", p =>
        {
            var main = Rendered(p, kept, 3);
            CheckState();
            // The sender must get its reply before the viewer has an answer to the confirmation.
            Send("open", new { files = Enumerable.Repeat(new { path = temporary }, 101).ToArray(), temporary = true });
            const string question = "開啟多份文件";
            Wait(p, question, () => Window(p, question) != IntPtr.Zero && !IsWindowEnabled(main));
            Send("find", new { text = "queued" });
            Send("show", new { });
            if (Window(p, "搜尋資料夾") != IntPtr.Zero || IsWindowEnabled(main))
                throw new InvalidDataException("A request bypassed the confirmation.");
            Post(p, Window(p, question), 0x10);
            Wait(p, "queued find", () => Window(p, "搜尋資料夾") != IntPtr.Zero && IsWindowEnabled(main));
            Post(p, Window(p, "搜尋資料夾"), 0x10);
            Wait(p, "close queued find", () => Window(p, "搜尋資料夾") == IntPtr.Zero);
            if (Window(p, Path.GetFileName(kept) + " - FastPdf") != main)
                throw new InvalidDataException("Declining the request changed the selected tab.");
            Console.WriteLine("Prompt, cancellation and queued request passed.");
            void Tool(string action, object fields, string title)
            {
                Send(action, fields);
                Wait(p, title, () => Window(p, title) != IntPtr.Zero);
                Post(p, Window(p, title), 0x10);
                Wait(p, "close " + title, () => Window(p, title) == IntPtr.Zero && IsWindowEnabled(main));
                Console.WriteLine($"{action} opened {title}.");
            }
            var pair = new { files = new[] { new { path = kept }, new { path = temporary } } };
            Tool("find", new { folder = Path.GetDirectoryName(kept), text = "swap" }, "搜尋資料夾");
            Tool("compare", pair, "對照與比對");
            Tool("merge", pair, "合併 PDF");
            Tool("word", new { files = new[] { new { path = kept } } }, "轉成 Word");
            Tool("word", pair, "批次處理");
            Tool("batch", pair, "批次處理");
            Post(p, main, 0x10);
        });

        // A plain local open uses the early startup path. A cancelled password must not be requested
        // again by a second copy of that action in the queue. The following find marks its end.
        Run("--request", p =>
        {
            Request(p, "open", new { files = new[] { new { path = locked } } }, becomesWindow: true);
            var title = Path.GetFileName(locked) + " - FastPdf";
            Wait(p, "startup password", () => Window(p, title) != IntPtr.Zero && Window(p, "需要密碼") != IntPtr.Zero);
            var main = Window(p, title);
            Send("find", new { text = "after cancel" });
            Post(p, Window(p, "需要密碼"), 0x10);
            Wait(p, "find after cancel", () => Window(p, "搜尋資料夾") != IntPtr.Zero && IsWindowEnabled(main));
            if (Window(p, "需要密碼") != IntPtr.Zero) throw new InvalidDataException("Opening the file asked twice.");
            Post(p, Window(p, "搜尋資料夾"), 0x10);
            Wait(p, "close find", () => Window(p, "搜尋資料夾") == IntPtr.Zero);
            Post(p, main, 0x10);
        });
    }

    private static void Request(Process process, string action, object fields, int code = 0, bool becomesWindow = false)
    {
        var id = Guid.NewGuid().ToString("N");
        if (JsonSerializer.SerializeToNode(fields) is not JsonObject body) throw new InvalidDataException("Incorrect request fields.");
        body["version"] = 1;
        body["request_id"] = id;
        body["action"] = action;
        Console.WriteLine($"Checking {action} (code {code}).");
        Reply(process, JsonSerializer.SerializeToUtf8Bytes(body), id, code, becomesWindow);
    }

    private static void Reply(Process process, byte[] body, string id, int code, bool becomesWindow = false)
    {
        var reply = Exchange(process, body, becomesWindow: becomesWindow);
        if (reply["request_id"]?.GetValue<string>() != id) throw new InvalidDataException("Unexpected request_id.");
        var actual = reply["code"]?.GetValue<int>() ?? throw new InvalidDataException("Missing reply code.");
        if (actual != code) throw new InvalidDataException($"Expected code {code}, received {actual}.");
    }

    // Sending and receiving share one limit. A --request answer has its length in front and is complete without EOF;
    // --capabilities has no length and ends with the program. Neither waits for the GUI process to exit.
    private static JsonObject Exchange(Process process, byte[] body, bool framed = true, bool becomesWindow = false)
    {
        const int most = 1048576;
        var send = Task.Run(() => { using var input = process.StandardInput.BaseStream; input.Write(body); });
        var read = Task.Run(() =>
        {
            using var output = process.StandardOutput.BaseStream;
            if (!framed)
            {
                var buffer = new byte[most + 1];
                var count = output.ReadAtLeast(buffer, buffer.Length, false);
                if (count == 0 || count > most) throw new InvalidDataException("Empty or oversized reply.");
                return buffer.AsSpan(0, count).ToArray();
            }
            var prefix = new byte[4];
            output.ReadExactly(prefix);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
            if (length == 0 || length > most) throw new InvalidDataException("Empty or oversized reply.");
            var answer = new byte[length];
            output.ReadExactly(answer);
            // A program that only answers must end without writing more. One that becomes the window stays open.
            if (!becomesWindow && output.ReadByte() != -1) throw new InvalidDataException("Bytes after the reply.");
            return answer;
        });
        if (!Task.WaitAll(new Task[] { send, read }, 15000)) throw new TimeoutException("No complete exchange in 15 s.");
        if (JsonNode.Parse(read.Result) is not JsonObject reply) throw new InvalidDataException("Expected a reply object.");
        if (reply["version"]?.GetValue<int>() != 1) throw new InvalidDataException("Incorrect protocol version.");
        return reply;
    }

    private static void Wait(Process p, string what, Func<bool> ready)
    {
        var clock = Stopwatch.StartNew();
        while (!ready())
        {
            if (p.HasExited) throw new InvalidOperationException("Viewer exited before " + what);
            if (clock.ElapsedMilliseconds > 15000) throw new TimeoutException("Waiting for " + what);
            Thread.Sleep(50);
        }
    }

    private static IntPtr Window(Process p, string title)
    {
        var found = IntPtr.Zero;
        EnumWindows((window, _) =>
        {
            if (GetWindowThreadProcessId(window, out var owner) != 0 && owner == p.Id && IsWindowVisible(window))
            {
                var text = new StringBuilder(256);
                GetWindowTextW(window, text, text.Capacity);
                if (text.ToString() == title) found = window;
            }
            return found == IntPtr.Zero;
        }, IntPtr.Zero);
        return found;
    }

    private static void Post(Process p, IntPtr window, uint message, int command = 0)
    {
        if (p.HasExited || GetWindowThreadProcessId(window, out var owner) == 0 || owner != p.Id ||
            !PostMessageW(window, message, (IntPtr)command, IntPtr.Zero))
            throw new InvalidOperationException("Cannot control the test window.");
    }

    private delegate bool Visit(IntPtr window, IntPtr parameter);
    [DllImport("kernel32")] private static extern bool GetProcessMitigationPolicy(SafeProcessHandle process, int policy, out uint flags, nuint size);
    [DllImport("user32")] private static extern bool EnumWindows(Visit visit, IntPtr parameter);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetWindowTextW(IntPtr window, StringBuilder title, int count);
    [DllImport("user32", ExactSpelling = true)] private static extern bool PostMessageW(IntPtr window, uint message, IntPtr command, IntPtr data);
    [DllImport("user32")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("advapi32")] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out uint value, uint count, out uint length);
}
