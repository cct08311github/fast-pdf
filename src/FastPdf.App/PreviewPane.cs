using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace FastPdf.App;

/// <summary>
/// Shows PDF files in the preview pane of File Explorer and Outlook, for the current user only. Windows loads
/// FastPdfPreview.dll into its own preview program, which has few rights.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class PreviewPane
{
    /// <summary>The same number as in FastPdf.Preview.</summary>
    private const string Handler = "{A6D26903-A572-40C1-AFE1-04F8976295EA}";

    /// <summary>Gives the handler its own copy of the preview program, apart from the handlers of other programs.</summary>
    private const string Host = "{86FD2740-71EF-4F4A-926E-E004C3D643C7}";
    private const string PreviewKind = "{8895b1c6-b41f-4c1c-a562-0d564250836f}";
    private const string Name = "FastPdf 預覽", Previous = "PreviousHandler";
    private const string Classes = @"Software\Classes\", Class = Classes + @"CLSID\" + Handler, HostKey = Classes + @"AppID\" + Host;
    private const string PdfPreview = Classes + @".pdf\shellex\" + PreviewKind;
    private const string AllHandlers = @"Software\Microsoft\Windows\CurrentVersion\PreviewHandlers";

    /// <summary>The preview library next to the program, or null when it is missing.</summary>
    public static string? Library => Path.Combine(AppContext.BaseDirectory, "FastPdfPreview.dll") is var path && File.Exists(path) ? path : null;

    public static void Register(string library)
    {
        string? before;
        using (var pdf = Registry.CurrentUser.OpenSubKey(PdfPreview)) before = pdf?.GetValue(null) as string;
        using (var type = Registry.CurrentUser.CreateSubKey(Class))
        {
            type.SetValue(null, Name);
            type.SetValue("DisplayName", Name);
            type.SetValue("AppID", Host);
            if (before is not null && !Same(before, Handler)) type.SetValue(Previous, before);
            using var server = type.CreateSubKey("InprocServer32");
            server.SetValue(null, library);
            server.SetValue("ThreadingModel", "Apartment");
        }
        using (var host = Registry.CurrentUser.CreateSubKey(HostKey)) host.SetValue("DllSurrogate", @"%SystemRoot%\system32\prevhost.exe", RegistryValueKind.ExpandString);
        using (var all = Registry.CurrentUser.CreateSubKey(AllHandlers)) all.SetValue(Handler, Name);
        using (var pdf = Registry.CurrentUser.CreateSubKey(PdfPreview)) pdf.SetValue(null, Handler);
        DefaultApp.TellWindows();
    }

    public static bool IsRegistered(string library)
    {
        using var server = Registry.CurrentUser.OpenSubKey(Class + @"\InprocServer32");
        using var pdf = Registry.CurrentUser.OpenSubKey(PdfPreview);
        return Same(server?.GetValue(null) as string, library) && Same(pdf?.GetValue(null) as string, Handler);
    }

    /// <summary>Puts back the preview that was there before.</summary>
    public static void Unregister()
    {
        string? before, now;
        using (var type = Registry.CurrentUser.OpenSubKey(Class)) before = type?.GetValue(Previous) as string;
        using (var pdf = Registry.CurrentUser.OpenSubKey(PdfPreview)) now = pdf?.GetValue(null) as string;
        // Another program may have taken over since then.
        if (Same(now, Handler))
        {
            if (before is null) Registry.CurrentUser.DeleteSubKeyTree(PdfPreview, throwOnMissingSubKey: false);
            else
            {
                using var pdf = Registry.CurrentUser.CreateSubKey(PdfPreview);
                pdf.SetValue(null, before);
            }
        }
        using (var all = Registry.CurrentUser.OpenSubKey(AllHandlers, writable: true)) all?.DeleteValue(Handler, throwOnMissingValue: false);
        Registry.CurrentUser.DeleteSubKeyTree(HostKey, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(Class, throwOnMissingSubKey: false);
        DefaultApp.TellWindows();
    }

    /// <summary>
    /// Whether Windows really uses this handler. A preview that belongs to the default PDF program goes first.
    /// </summary>
    public static unsafe bool IsUsed()
    {
        const int shellExtension = 16, longest = 64;
        var buffer = stackalloc char[longest];
        uint length = longest;
        return AssocQueryStringW(0, shellExtension, ".pdf", PreviewKind, buffer, ref length) == 0 && Same(new string(buffer), Handler);
    }

    private static bool Same(string? one, string? other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    [LibraryImport("shlwapi", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int AssocQueryStringW(uint flags, int what, string type, string extra, char* result, ref uint length);
}
