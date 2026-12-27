using System.Runtime.InteropServices;

namespace FastPdf.App;

/// <summary>Inspect local device mappings and existing connections only. A file probe could sign in.</summary>
internal sealed partial class RequestConnections
{
    private readonly HashSet<string> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _mapped = new(StringComparer.OrdinalIgnoreCase);

    internal void Add(string? drive, string remote, bool active)
    {
        if (Server(remote) is not { } server) return;
        if (active) _active.Add(server);
        if (drive is { Length: 2 } && drive[1] == ':') _mapped[drive] = server;
    }

    private static string? Server(string path)
    {
        if (!path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        var end = path.IndexOf('\\', 2);
        return end > 2 ? path[..end] : null;
    }

    // Return unknown drive letters as well: an unavailable mapping may not appear in the list.
    internal IEnumerable<string> ToConfirm(IEnumerable<string> locations)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var location in locations)
        {
            var server = _mapped.GetValueOrDefault(location, location);
            if (!_active.Contains(server) && seen.Add(server)) yield return server;
        }
    }

    internal static IEnumerable<string> Locations(IEnumerable<string> paths, Func<string, bool> isLocal)
    {
        var drives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (Server(path) is { } server) yield return server;
            else if (path.Length >= 2 && drives.Add(path[..2]) && !isLocal(path)) yield return path[..2];
        }
    }

    /// <summary>Reads the disk to follow links, so not on the UI thread.</summary>
    public static string[] Check(string[] paths)
    {
        // Elsewhere there are no links of this kind to follow and no list of connections: a server is always asked about.
        if (!OperatingSystem.IsWindows()) return [.. new RequestConnections().ToConfirm(Locations(paths, IsLocal))];
        var locations = LinkedLocations(paths, IsLocal, LinkAt);
        if (locations.Length == 0) return [];
        var connections = new RequestConnections();
        connections.ReadConnections();
        return [.. connections.ToConfirm(locations)];
    }

    /// <summary>The locations of where the paths lead. A drive with a path that cannot be told is unknown.</summary>
    internal static string[] LinkedLocations(string[] paths, Func<string, bool> isLocal, Func<string, string?> linkAt)
    {
        var known = new List<string>();
        var unknown = new List<string>();
        foreach (var path in paths)
        {
            if (Follow(path, isLocal, linkAt) is { } end) known.Add(end);
            else unknown.Add(path[..2]);
        }
        // Apart, because Locations looks at each drive only once, and another path on this one may be local.
        return [.. Locations(known, isLocal), .. unknown.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// Where the path leads when all links are followed: a local path, or the first one that is not local. Null when
    /// that cannot be told. Plain work on text with Windows separators, and nothing is asked about a place that is not
    /// local, because that alone could sign in.
    /// </summary>
    internal static string? Follow(string path, Func<string, bool> isLocal, Func<string, string?> linkAt)
    {
        if (!isLocal(path)) return path;
        if (!IsOnDrive(path)) return null;
        var drive = path[..2];
        var parts = Parts(path[3..]);
        var walked = drive;
        var links = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            var next = $@"{walked}\{parts[i]}";
            string? target;
            try { target = linkAt(next); }
            // Nothing there, so there is no link below either.
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { break; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
            if (target is null)
            {
                walked = next;
                continue;
            }
            // The limit ends a loop.
            if (++links > 63) return null;
            var rest = parts[(i + 1)..];
            if (target.StartsWith(@"\??\", StringComparison.Ordinal) || target.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                target = target[4..];
                if (target.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase)) target = @"\\" + target[4..];
                // What had the prefix is absolute: any other name, such as GLOBALROOT, can lead anywhere.
                else if (!IsOnDrive(target)) return null;
            }
            if (target.Contains('/')) return null;
            if (target.StartsWith(@"\\", StringComparison.Ordinal))
                return rest.Count == 0 ? target : $@"{target.TrimEnd('\\')}\{string.Join('\\', rest)}";
            if (target.Length == 0 || IsDeviceName(target.Split('\\', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault())) return null;
            if (target is [_, ':', ..])
            {
                if (!IsOnDrive(target)) return null;
                drive = target[..2];
                parts = [.. Parts(target[3..]), .. rest];
                if (!isLocal(target)) return Join(drive, parts);
            }
            else parts = [.. Parts(target[0] == '\\' ? target : $@"{walked[2..]}\{target}"), .. rest];
            // The new path may have links anywhere, so from its root again.
            walked = drive;
            i = -1;
        }
        return Join(drive, parts);
    }

    // Names of the system's own that lead out of the disk, when they are not merely folders.
    private static bool IsDeviceName(string? name) => name is not null
        && (name.StartsWith("Volume{", StringComparison.OrdinalIgnoreCase)
            || name.ToUpperInvariant() is "GLOBALROOT" or "GLOBAL" or "GLOBAL??" or "UNC");

    private static bool IsOnDrive(string path) => path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';

    private static string Join(string drive, List<string> parts) => $@"{drive}\{string.Join('\\', parts)}";

    /// <summary>The names in a path, with "." and ".." worked out. ".." never climbs above the root.</summary>
    private static List<string> Parts(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
            }
            else if (part != ".") parts.Add(part);
        }
        return parts;
    }

    // The attributes are those of the last part itself, and LinkTarget opens the link, not where it leads. It is null
    // for cloud placeholders and the like, which are not links.
    private static string? LinkAt(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) return null;
        var target = new FileInfo(path).LinkTarget;
        // LinkTarget drops the \??\ of an absolute target. One that then starts with a device's name gets it back.
        if (target is null or "" or ['\\', ..] or [_, ':', ..]) return target;
        return TargetOf(target.Split('\\')[0]) is null ? target : @"\??\" + target;
    }

    /// <summary>
    /// Local, and so is where its links lead. Reads the disk, so not on the UI thread, except at the start before there
    /// is a window.
    /// </summary>
    public static bool IsLocalFile(string path) =>
        !OperatingSystem.IsWindows() || Follow(path, IsLocal, LinkAt) is { } end && IsLocal(end);

    /// <summary>A drive can change while a question is open. Recheck all paths after the last answer.</summary>
    internal static async Task<bool> ConfirmAsync(Func<Task<string[]>> inspect, Func<string, Task<bool>> ask,
        HashSet<string>? confirmedServers = null)
    {
        confirmedServers ??= new(StringComparer.OrdinalIgnoreCase);
        // A letter whose target is unknown is never carried over to the next read.
        var drives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            var asked = false;
            foreach (var place in await inspect())
            {
                var approvals = place.StartsWith(@"\\", StringComparison.Ordinal) ? confirmedServers : drives;
                if (approvals.Contains(place)) continue;
                if (!await ask(place)) return false;
                approvals.Add(place);
                asked = true;
            }
            if (!asked) return true;
        }
    }

    /// <summary>A positive local device match only. Do not call GetDriveType or open a mapped drive.</summary>
    public static unsafe bool IsLocal(string path)
    {
        if (!OperatingSystem.IsWindows()) return true;
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\') return false;
        return IsLocalDrive(path[..2], TargetOf);
    }

    private static unsafe string? TargetOf(string drive)
    {
        const int size = 512;
        var buffer = stackalloc char[size];
        return QueryDosDeviceW(drive, buffer, size) == 0 ? null : new string(buffer);
    }

    /// <summary>A drive made with subst names a folder on another letter, which decides. Anything unknown is not local.</summary>
    internal static bool IsLocalDrive(string drive, Func<string, string?> targetOf)
    {
        // The limit also ends a loop.
        for (var step = 0; step <= 4; step++)
        {
            if (targetOf(drive) is not { } target) return false;
            if (target.StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase)
                || target.StartsWith(@"\Device\CdRom", StringComparison.OrdinalIgnoreCase)
                || target.StartsWith(@"\Device\Floppy", StringComparison.OrdinalIgnoreCase)) return true;
            // \??\C:\folder. Not \??\UNC\server, and not a volume name.
            if (target is not ['\\', '?', '?', '\\', var letter, ':', ..] || !char.IsAsciiLetter(letter)
                || target.Length > 6 && target[6] != '\\') return false;
            drive = target[4..6];
        }
        return false;
    }

    // USE_INFO_1. Only the local name, remote name and connection status are read.
    [StructLayout(LayoutKind.Sequential)]
    private struct Connection
    {
        public nint Local, Remote, Reserved;
        public uint Status, Type, References, Uses;
    }

    private unsafe void ReadConnections()
    {
        const uint useOk = 0;
        var result = NetUseEnum(0, 1, out var buffer, uint.MaxValue, out var count, out _, 0);
        try
        {
            if (result != 0 || buffer == 0) return;
            var entries = (Connection*)buffer;
            for (var i = 0u; i < count; i++)
            {
                var entry = entries[i];
                if (Marshal.PtrToStringUni(entry.Remote) is { } remote)
                    Add(Marshal.PtrToStringUni(entry.Local), remote, entry.Status == useOk);
            }
        }
        finally { if (buffer != 0) _ = NetApiBufferFree(buffer); }
    }

    [LibraryImport("kernel32", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint QueryDosDeviceW(string drive, char* result, uint size);
    [LibraryImport("netapi32")]
    private static partial uint NetUseEnum(nint local, uint level, out nint buffer, uint size, out uint read, out uint total, nint resume);
    [LibraryImport("netapi32")] private static partial uint NetApiBufferFree(nint buffer);
}
