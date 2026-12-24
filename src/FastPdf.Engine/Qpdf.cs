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
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = Path.GetDirectoryName(path)!,
        };
        // Every value is its own argument, and every path is a full one, so a file name can never act as an option.
        if (password is not null) start.ArgumentList.Add("--password-file=-");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        using var process = Start(start);
        var errors = ReadAsync(process, process.StandardError, most);
        var output = ReadAsync(process, process.StandardOutput, most);
        try
        {
            // The password goes through the input stream, because other programs can see the command line.
            try
            {
                if (password is not null) await process.StandardInput.WriteLineAsync(password.AsMemory(), ct).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // qpdf ended without reading the password. What it wrote says why.
            }
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await Task.WhenAll(output, errors).ConfigureAwait(false);
            throw;
        }
        var text = await output.ConfigureAwait(false);
        var problem = await errors.ConfigureAwait(false);
        if (text is null || problem is null) throw new PageToolException(PageToolError.TooMuch, "qpdf wrote too much.");
        return process.ExitCode is Finished or FinishedWithWarnings
            ? text
            : throw new PageToolException(PageToolError.Failed, Shorten(problem, process.ExitCode));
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

    /// <summary>Windows refuses to start a program that is missing or blocked, or whose command line is too long.</summary>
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
