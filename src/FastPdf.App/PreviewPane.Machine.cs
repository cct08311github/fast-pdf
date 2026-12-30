using System.ComponentModel;
using System.Diagnostics;
using FastPdf.Engine;
using Microsoft.Win32;

namespace FastPdf.App;

/// <summary>
/// The part of the registration that covers the whole computer. Outlook 2019 only finds previewers that are listed
/// there; File Explorer also takes the ones of the user. It needs an administrator once, and the library is copied to a
/// folder that only administrators can change, because other people on the computer may load it too.
/// </summary>
internal static partial class PreviewPane
{
    public const string InstallCommand = "--install-preview", RemoveCommand = "--remove-preview";
    private static readonly RegistryView[] Views = [RegistryView.Registry64, RegistryView.Registry32];
    private static readonly string[] MachineFiles = ["FastPdfPreview.dll", "pdfium.dll"];

    private static string MachineFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FastPdf Preview");
    private static string VersionFolder => Path.Combine(MachineFolder, typeof(PreviewPane).Assembly.GetName().Version!.ToString(4));

    /// <summary>Whether Outlook as a 64-bit and as a 32-bit program finds the previewer.</summary>
    public static bool IsOnMachine() => Views.All(view =>
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        using var server = machine.OpenSubKey(Class + @"\InprocServer32");
        using var all = machine.OpenSubKey(AllHandlers);
        return all?.GetValue(Handler) is not null && server?.GetValue(null) is string library && File.Exists(library);
    });

    /// <summary>Whether the copy for the whole computer came from an older version of the program.</summary>
    public static bool IsOldOnMachine() => Views.Any(view =>
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        using var server = machine.OpenSubKey(Class + @"\InprocServer32");
        return server?.GetValue(null) is string library && !(Version.TryParse(Path.GetFileName(Path.GetDirectoryName(library)), out var version) && version >= Version.Parse(Path.GetFileName(VersionFolder)));
    });

    /// <summary>
    /// Handles the two commands that change the whole computer. Null when the command line has neither. They run as
    /// administrator, so they never write into a folder of the user, not even a log. The exit code tells what went wrong.
    /// </summary>
    public static int? RunCommand(string[] args)
    {
        if (args is not [InstallCommand or RemoveCommand]) return null;
        try
        {
            if (args[0] == InstallCommand) InstallOnMachine();
            else RemoveFromMachine();
            return 0;
        }
        catch (Exception e)
        {
            return e.HResult != 0 ? e.HResult : 1;
        }
    }

    /// <summary>Runs one of the commands as administrator. Windows asks the user first. False when it did not happen.</summary>
    public static async Task<bool> RunAsAdministratorAsync(string command)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, command) { UseShellExecute = true, Verb = "runas" });
            if (process is null) return false;
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) ProblemLog.ReportCode(ProblemStage.Preview, process.ExitCode);
            return process.ExitCode == 0;
        }
        catch (Win32Exception e)
        {
            const int cancelled = 1223; // The user declined the elevation prompt.
            if (e.NativeErrorCode != cancelled) ProblemLog.Report(ProblemStage.Preview, e);
            return false;
        }
    }

    private static void InstallOnMachine()
    {
        // Both are checked before anything changes.
        var files = MachineFiles.Select(name => (Name: name, Bytes: OriginalFiles.Read(name))).ToArray();
        // Each version has its own folder, because Windows may still be using the files of an older one.
        var folder = VersionFolder;
        Directory.CreateDirectory(folder);
        foreach (var (name, bytes) in files)
        {
            var to = Path.Combine(folder, name);
            if (!File.Exists(to) || !bytes.AsSpan().SequenceEqual(File.ReadAllBytes(to))) File.WriteAllBytes(to, bytes);
        }
        foreach (var view in Views)
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            WriteClass(machine, Path.Combine(folder, MachineFiles[0]));
        }
        foreach (var other in Directory.GetDirectories(MachineFolder))
            if (!string.Equals(other, folder, StringComparison.OrdinalIgnoreCase)) TryDelete(other);
        DefaultApp.TellWindows();
    }

    private static void RemoveFromMachine()
    {
        foreach (var view in Views)
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            DeleteClass(machine);
        }
        if (Directory.Exists(MachineFolder)) TryDelete(MachineFolder);
        DefaultApp.TellWindows();
    }

    /// <summary>Files that a preview still uses stay behind. Nothing refers to them any more.</summary>
    private static void TryDelete(string folder)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static void WriteClass(RegistryKey root, string library)
    {
        using (var type = root.CreateSubKey(Class))
        {
            type.SetValue(null, Name);
            type.SetValue("DisplayName", Name);
            type.SetValue("AppID", Host);
            using var server = type.CreateSubKey("InprocServer32");
            server.SetValue(null, library);
            server.SetValue("ThreadingModel", "Apartment");
        }
        using (var host = root.CreateSubKey(HostKey)) host.SetValue("DllSurrogate", @"%SystemRoot%\system32\prevhost.exe", RegistryValueKind.ExpandString);
        using var all = root.CreateSubKey(AllHandlers);
        all.SetValue(Handler, Name);
    }

    private static void DeleteClass(RegistryKey root)
    {
        using (var all = root.OpenSubKey(AllHandlers, writable: true)) all?.DeleteValue(Handler, throwOnMissingValue: false);
        root.DeleteSubKeyTree(HostKey, throwOnMissingSubKey: false);
        root.DeleteSubKeyTree(Class, throwOnMissingSubKey: false);
    }
}
