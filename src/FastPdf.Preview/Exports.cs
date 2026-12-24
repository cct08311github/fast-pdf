using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using FastPdf.Engine;

namespace FastPdf.Preview;

/// <summary>The two functions that Windows calls to get the preview handler out of this library.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class Exports
{
    /// <summary>The program writes the same number into the registry (PreviewPane in FastPdf.App).</summary>
    public static readonly Guid HandlerId = new("a6d26903-a572-40c1-afe1-04f8976295ea");

    private static readonly Lazy<nint> Pdfium = new(LoadPdfium);

    public static StrategyBasedComWrappers Wrappers { get; } = new();
    public static nint Module { get; private set; }

    [UnmanagedCallersOnly(EntryPoint = "DllGetClassObject", CallConvs = [typeof(CallConvStdcall)])]
    private static int GetClassObject(Guid* classId, Guid* interfaceId, nint* result)
    {
        if (result is null || classId is null || interfaceId is null) return Win32.BadPointer;
        *result = 0;
        if (*classId != HandlerId) return Win32.ClassNotAvailable;
        try
        {
            _ = Pdfium.Value;
            return Give(new Factory(), interfaceId, result);
        }
        catch (Exception e) { return e.HResult < 0 ? e.HResult : Win32.Fail; }
    }

    /// <summary>Compiled .NET code cannot be unloaded from a running process.</summary>
    [UnmanagedCallersOnly(EntryPoint = "DllCanUnloadNow", CallConvs = [typeof(CallConvStdcall)])]
    private static int CanUnloadNow() => Win32.False;

    public static int Give(object instance, Guid* interfaceId, nint* result)
    {
        var unknown = Wrappers.GetOrCreateComInterfaceForObject(instance, CreateComInterfaceFlags.None);
        try { return Marshal.QueryInterface(unknown, in *interfaceId, out *result); }
        finally { Marshal.Release(unknown); }
    }

    /// <summary>
    /// Takes PDFium from the folder of this library. The normal search would look next to the Windows program that
    /// this library runs in.
    /// </summary>
    private static nint LoadPdfium()
    {
        const uint fromAddress = 4, keepCount = 2, system32 = 0x800;
        if (Win32.GetModuleHandleExW(fromAddress | keepCount, (delegate* unmanaged[Stdcall]<int>)&CanUnloadNow, out var module) == 0) throw new InvalidOperationException();
        Module = module;
        const int longest = 32768;
        var buffer = new char[longest];
        uint length;
        fixed (char* text = buffer) length = Win32.GetModuleFileNameW(module, text, longest);
        if (length is 0 or longest) throw new InvalidOperationException();
        var folder = Path.GetDirectoryName(new string(buffer, 0, (int)length))!;
        var pdfium = Win32.LoadLibraryExW(Path.Combine(folder, "pdfium.dll"), 0, system32);
        if (pdfium == 0) throw new DllNotFoundException("pdfium.dll");
        NativeLibrary.SetDllImportResolver(typeof(PdfDocument).Assembly, (name, _, _) => name == "pdfium" ? pdfium : 0);
        // Keeps COM ready for the threads that read the document, for as long as this process lives.
        Marshal.ThrowExceptionForHR(Win32.CoIncrementMTAUsage(out _));
        return pdfium;
    }
}

[GeneratedComClass]
[SupportedOSPlatform("windows")]
internal unsafe partial class Factory : IClassFactory
{
    public int CreateInstance(nint outer, Guid* id, nint* result)
    {
        if (result is null || id is null) return Win32.BadPointer;
        *result = 0;
        if (outer != 0) return Win32.NoAggregation;
        try { return Exports.Give(new PreviewHandler(), id, result); }
        catch (Exception e) { return e.HResult < 0 ? e.HResult : Win32.Fail; }
    }

    public int LockServer(int locked) => Win32.Ok;
}
