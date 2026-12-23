using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace FastPdf.App;

/// <summary>
/// Tells Windows that this program can open PDF files, for the current user only. Windows lets nobody but the user
/// choose the default program, so the last step happens in the Windows settings.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class DefaultApp
{
    private const string Id = "FastPdf.Document";
    private const string Classes = @"Software\Classes\", Program = @"Software\FastPdf", Registered = @"Software\RegisteredApplications", OpenWith = @".pdf\OpenWithProgids";

    public static void Register(string program)
    {
        using (var type = Registry.CurrentUser.CreateSubKey(Classes + Id))
        {
            type.SetValue(null, "PDF 文件");
            using var icon = type.CreateSubKey("DefaultIcon");
            icon.SetValue(null, $"\"{program}\",0");
            using var command = type.CreateSubKey(@"shell\open\command");
            command.SetValue(null, $"\"{program}\" \"%1\"");
        }
        using (var with = Registry.CurrentUser.CreateSubKey(Classes + OpenWith)) with.SetValue(Id, "");
        using (var capabilities = Registry.CurrentUser.CreateSubKey(Program + @"\Capabilities"))
        {
            capabilities.SetValue("ApplicationName", "FastPdf");
            capabilities.SetValue("ApplicationDescription", "快速的 PDF 閱讀與標註工具");
            using var files = capabilities.CreateSubKey("FileAssociations");
            files.SetValue(".pdf", Id);
        }
        using (var list = Registry.CurrentUser.CreateSubKey(Registered)) list.SetValue("FastPdf", Program + @"\Capabilities");
        TellWindows();
    }

    public static bool IsRegistered(string program)
    {
        using var command = Registry.CurrentUser.OpenSubKey(Classes + Id + @"\shell\open\command");
        using var with = Registry.CurrentUser.OpenSubKey(Classes + OpenWith);
        using var list = Registry.CurrentUser.OpenSubKey(Registered);
        return command?.GetValue(null) as string == $"\"{program}\" \"%1\"" && with?.GetValue(Id) is not null && list?.GetValue("FastPdf") is not null;
    }

    public static void Unregister()
    {
        Registry.CurrentUser.DeleteSubKeyTree(Classes + Id, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(Program, throwOnMissingSubKey: false);
        using (var with = Registry.CurrentUser.OpenSubKey(Classes + OpenWith, writable: true)) with?.DeleteValue(Id, throwOnMissingValue: false);
        using (var list = Registry.CurrentUser.OpenSubKey(Registered, writable: true)) list?.DeleteValue("FastPdf", throwOnMissingValue: false);
        TellWindows();
    }

    public static void OpenSettings() =>
        Process.Start(new ProcessStartInfo("ms-settings:defaultapps?registeredAppUser=FastPdf") { UseShellExecute = true })?.Dispose();

    private static void TellWindows()
    {
        const int associationsChanged = 0x08000000;
        SHChangeNotify(associationsChanged, 0, 0, 0);
    }

    [LibraryImport("shell32")] private static partial void SHChangeNotify(int what, uint flags, nint first, nint second);
}
