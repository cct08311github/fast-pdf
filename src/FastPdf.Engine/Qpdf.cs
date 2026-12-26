using System.Diagnostics;
using System.Text;

namespace FastPdf.Engine;

/// <summary>Runs the separate program qpdf.</summary>
public sealed class Qpdf(string path)
{
    private const int Finished = 0, FinishedWithWarnings = 3;

    /// <summary>A few bytes in a PDF can unpack to very many. No useful answer is longer than this.</summary>
    private const int MaxOutput = 150 << 20;

    /// <summary>The copy that comes with the program. Set once at start-up.</summary>
    public static Qpdf? Shared { get; set; }

    public bool IsInstalled => File.Exists(path);

    /// <summary>Returns what qpdf wrote to its output. Every argument is passed on its own, so give full paths.</summary>
    /// <param name="most">How many characters it may write.</param>
    public async Task<string> RunAsync(IEnumerable<string> arguments, string? password, CancellationToken ct = default, int most = MaxOutput)
    {
        var (start, input) = Prepare(arguments, password, ct);
        ct.ThrowIfCancellationRequested();
        using var process = Start(start);
        using var stderr = process.StandardError;
        using var stdout = process.StandardOutput;
        var errors = ReadAsync(process, stderr, most);
        var output = ReadAsync(process, stdout, most);
        var sent = false;
        // Killing the reader also unblocks a write when a long list has filled the pipe.
        using (ct.Register(process.Kill))
        {
            try
            {
                using (var writer = process.StandardInput)
                    await writer.WriteAsync(input).ConfigureAwait(false);
                sent = true;
            }
            catch (IOException)
            {
                // Never accept a job that received only part of the list.
                if (!process.HasExited) process.Kill();
            }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        var text = await output.ConfigureAwait(false);
        var problem = await errors.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (text is null || problem is null) throw new PageToolException(PageToolError.TooMuch, "qpdf wrote too much.");
        if (sent && process.ExitCode is Finished or FinishedWithWarnings) return text;
        // Diagnostics can quote arguments. Never show them for a password-protected job.
        throw new PageToolException(PageToolError.Failed, password is null ? Shorten(problem, process.ExitCode) : $"qpdf {process.ExitCode}");
    }

    /// <summary>Only @- is visible to other programs. qpdf takes one argument per line from standard input.</summary>
    internal (ProcessStartInfo Start, string Input) Prepare(IEnumerable<string> arguments, string? password, CancellationToken ct)
    {
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = Path.GetDirectoryName(path)!,
            ArgumentList = { "@-" },
        };
        var input = new StringBuilder();
        // @- consumes the whole stream, so --password-file=- cannot read from it as well.
        if (password is not null) Add($"--password={password}");
        foreach (var argument in arguments) Add(argument);
        return (start, input.ToString());

        void Add(string value)
        {
            ct.ThrowIfCancellationRequested();
            // Reject nested argument files, extra lines, C string terminators and Windows text-mode EOF.
            if (value.StartsWith('@') || value.AsSpan().ContainsAny("\0\r\n\u001a"))
                throw new PageToolException(PageToolError.Failed, "Invalid qpdf argument.");
            input.Append(value).Append('\n');
        }
    }

    /// <summary>Reads everything that qpdf writes. Stops qpdf and returns null when it is too much.</summary>
    private static async Task<string?> ReadAsync(Process process, StreamReader reader, int most)
    {
        var text = new StringBuilder();
        var buffer = new char[1 << 16];
        for (int count; (count = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0;)
        {
            if (text.Length + count > most)
            {
                process.Kill();
                return null;
            }
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }

    /// <summary>Windows refuses to start a program that is missing or blocked.</summary>
    private static Process Start(ProcessStartInfo start)
    {
        try { return Process.Start(start) ?? throw new PageToolException(PageToolError.NotStarted, start.FileName); }
        catch (System.ComponentModel.Win32Exception e) { throw new PageToolException(PageToolError.NotStarted, $"{start.FileName}: {e.NativeErrorCode}"); }
    }

    private static string Shorten(string errors, int code)
    {
        var last = errors.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
        return $"qpdf {code}: {(last.Length > 300 ? last[..300] : last)}";
    }
}
