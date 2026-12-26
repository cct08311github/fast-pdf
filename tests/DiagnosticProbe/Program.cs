using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FastPdf.App;

// A disposable test process. The viewer never contains a command for crashing it.
if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    args is not [var folder] || !Path.IsPathFullyQualified(folder) || !Directory.Exists(folder) ||
    Directory.EnumerateFileSystemEntries(folder).Any()) return 2;

Native.SetErrorMode(2); // No Windows error dialog on a headless runner.
if (ProblemLog.Install(folder) is null) return 3;
var worker = new Thread(StopWithError);
worker.Start();
worker.Join();
return 0;

[MethodImpl(MethodImplOptions.NoInlining)]
static void StopWithError() => throw new InvalidOperationException("PrivateProbeSecret");

internal static partial class Native
{
    [LibraryImport("kernel32")]
    internal static partial uint SetErrorMode(uint mode);
}
