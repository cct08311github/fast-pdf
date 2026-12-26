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

    public static string[] Check(string[] paths)
    {
        var locations = Locations(paths, IsLocal).ToArray();
        if (locations.Length == 0) return [];
        var connections = new RequestConnections();
        if (OperatingSystem.IsWindows()) connections.ReadConnections();
        return [.. connections.ToConfirm(locations)];
    }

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
        const int size = 512;
        var buffer = stackalloc char[size];
        if (QueryDosDeviceW(path[..2], buffer, size) == 0) return false;
        var target = new string(buffer);
        return target.StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith(@"\Device\CdRom", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith(@"\Device\Floppy", StringComparison.OrdinalIgnoreCase);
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
