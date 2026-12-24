using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace FastPdf.App;

/// <summary>Windows protections that are switched on before any PDF is read.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class ProcessHardening
{
    /// <summary>Names of the protections that Windows refused. The program still runs without them.</summary>
    public static IReadOnlyList<string> Apply()
    {
        const int extensionPoints = 6, imageLoad = 10;
        const uint applicationFolder = 0x200, system32 = 0x800, noHeap = 1;
        var refused = new List<string>();

        // Libraries come only from the program's own folder and from System32.
        if (SetDefaultDllDirectories(applicationFolder | system32) == 0) refused.Add("dll folders");
        // Not from the folder the program was started in either, whichever way a library is loaded.
        if (SetDllDirectory("") == 0) refused.Add("current folder");
        // No old-style plug-ins from other programs inside this process.
        if (!Set(extensionPoints, 0x1)) refused.Add("extension points");
        // No libraries from network folders or from low-trust files, and System32 wins when names match.
        if (!Set(imageLoad, 0x1 | 0x2 | 0x4)) refused.Add("image load");
        // A crash report must not carry the contents of open documents.
        if (WerSetFlags(noHeap) != 0) refused.Add("crash report");
        return refused;
    }

    private static bool Set(int policy, uint flags) => SetProcessMitigationPolicy(policy, &flags, sizeof(uint)) != 0;

    [LibraryImport("kernel32")] private static partial int SetDefaultDllDirectories(uint flags);
    [LibraryImport("kernel32", EntryPoint = "SetDllDirectoryW", StringMarshalling = StringMarshalling.Utf16)] private static partial int SetDllDirectory(string folder);
    [LibraryImport("kernel32")] private static partial int SetProcessMitigationPolicy(int policy, void* value, nuint size);
    [LibraryImport("kernel32")] private static partial int WerSetFlags(uint flags);
}
