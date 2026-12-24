using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace FastPdf.App;

/// <summary>What was dropped on a window. The problem says why something could not be used.</summary>
internal sealed record Dropped(string[] Paths, string? Problem);

/// <summary>
/// Accepts files dropped on a window. Avalonia only knows files that are on a disk. An attachment dragged out of
/// Outlook is not: it comes as a name and a stream of bytes. On Windows this class therefore takes Avalonia's place.
/// </summary>
internal static partial class FileDrop
{
    public static void Accept(Window window, Action<Dropped> dropped)
    {
        DragDrop.SetAllowDrop(window, true);
        window.AddHandler(DragDrop.DropEvent, (_, e) =>
            dropped(new Dropped(e.DataTransfer.TryGetFiles()?.Select(i => i.TryGetLocalPath()).OfType<string>().ToArray() ?? [], null)));
        if (!OperatingSystem.IsWindows()) return;
        // Not worth holding back the first page for.
        window.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (OperatingSystem.IsWindows()) Replace(window, dropped);
        }, DispatcherPriority.Background);
    }

    [SupportedOSPlatform("windows")]
    private static void Replace(Window window, Action<Dropped> dropped)
    {
        if (window.TryGetPlatformHandle()?.Handle is not { } handle || handle == 0) return;
        var target = new DropTarget(handle, dropped);
        var unknown = new StrategyBasedComWrappers().GetOrCreateComInterfaceForObject(target, CreateComInterfaceFlags.None);
        try
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, typeof(IDropTarget).GUID, out var pointer));
            _ = RevokeDragDrop(handle);
            var result = RegisterDragDrop(handle, pointer);
            Marshal.Release(pointer);
            if (result < 0) Timing.Log($"drop target refused: {result:X8}");
        }
        finally { Marshal.Release(unknown); }
    }

    [LibraryImport("ole32")] private static partial int RegisterDragDrop(nint window, nint target);
    [LibraryImport("ole32")] private static partial int RevokeDragDrop(nint window);
}

[GeneratedComInterface, Guid("00000122-0000-0000-c000-000000000046")]
internal unsafe partial interface IDropTarget
{
    // The point is two 32-bit numbers, which Windows passes like one number of 64 bits.
    [PreserveSig] int DragEnter(nint data, uint keys, long point, uint* effect);
    [PreserveSig] int DragOver(uint keys, long point, uint* effect);
    [PreserveSig] int DragLeave();
    [PreserveSig] int Drop(nint data, uint keys, long point, uint* effect);
}

[GeneratedComClass]
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class DropTarget(nint window, Action<Dropped> dropped) : IDropTarget
{
    private const uint Copy = 1;
    private const int Ok = 0;
    private bool _useful;

    public int DragEnter(nint data, uint keys, long point, uint* effect)
    {
        _useful = DroppedData.HasFiles(data);
        return DragOver(keys, point, effect);
    }

    public int DragOver(uint keys, long point, uint* effect)
    {
        *effect &= _useful && IsWindowEnabled(window) != 0 ? Copy : 0;
        return Ok;
    }

    public int DragLeave() => Ok;

    public int Drop(nint data, uint keys, long point, uint* effect)
    {
        DragEnter(data, keys, point, effect);
        if (*effect == 0) return Ok;
        Dropped result;
        try { result = DroppedData.Read(data); }
        catch (Exception e)
        {
            // No exception may reach the program that the files come from.
            Timing.Log($"drop failed: {e.GetType().Name} {e.HResult:X8}");
            result = new Dropped([], e is IOException or UnauthorizedAccessException
                ? $"無法暫存附件：{Problems.Explain(e)}" : "沒有收到檔案內容，請先把附件另存新檔再開啟。");
        }
        // Afterwards, because the other program waits until this method returns.
        Dispatcher.UIThread.Post(() => dropped(result));
        return Ok;
    }

    [LibraryImport("user32")] private static partial int IsWindowEnabled(nint window);
}

/// <summary>Reads files out of the data object of a drag, either their paths or their contents.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class DroppedData
{
    private const ushort FilePaths = 15;
    private const uint Memory = 1, Stream = 4;
    private const int MaxFiles = 100;
    private static readonly ushort Descriptors = (ushort)RegisterClipboardFormatW("FileGroupDescriptorW");
    private static readonly ushort Contents = (ushort)RegisterClipboardFormatW("FileContents");

    [StructLayout(LayoutKind.Sequential)]
    private struct Format
    {
        public ushort Id;
        public nint Device;
        public uint Aspect;
        public int Index;
        public uint Kinds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Medium
    {
        public uint Kind;
        public nint Handle, Owner;
    }

    public static bool HasFiles(nint data) => Has(data, FilePaths) || Has(data, Descriptors);

    public static Dropped Read(nint data)
    {
        if (Has(data, FilePaths) && ReadPaths(data) is { Length: > 0 } paths) return new Dropped(paths, null);
        if (!Has(data, Descriptors)) return new Dropped([], null);
        var files = ReadDescriptors(data);
        var wanted = files.Where(f => f.Name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (wanted.Length == 0) return new Dropped([], "拖進來的內容不是 PDF 檔案。");
        return new Dropped([.. wanted.Select(f => SaveContents(data, f.Index, f.Name, f.Size))], null);
    }

    private static string[] ReadPaths(nint data)
    {
        var medium = Get(data, FilePaths, -1, Memory);
        try
        {
            var paths = new string[DragQueryFileW(medium.Handle, uint.MaxValue, null, 0)];
            for (var i = 0u; i < paths.Length; i++)
            {
                var text = new char[DragQueryFileW(medium.Handle, i, null, 0) + 1];
                fixed (char* target = text) paths[i] = new string(target, 0, (int)DragQueryFileW(medium.Handle, i, target, (uint)text.Length));
            }
            return paths;
        }
        finally { ReleaseStgMedium(&medium); }
    }

    /// <summary>The names, and the sizes where they are given. See FILEGROUPDESCRIPTORW in the Windows documentation.</summary>
    private static List<(int Index, string Name, long? Size)> ReadDescriptors(nint data)
    {
        const int size = 592, sizeAt = 64, nameAt = 72;
        const uint sizeGiven = 0x40;
        var medium = Get(data, Descriptors, -1, Memory);
        try
        {
            return WithMemory(medium.Handle, bytes =>
            {
                var files = new List<(int, string, long?)>();
                var count = Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(bytes), MaxFiles);
                for (var i = 0; i < count && 4 + (i + 1) * size <= bytes.Length; i++)
                {
                    var file = bytes.Slice(4 + i * size, size);
                    var name = MemoryMarshal.Cast<byte, char>(file[nameAt..]);
                    var end = name.IndexOf('\0');
                    long? length = (BinaryPrimitives.ReadUInt32LittleEndian(file) & sizeGiven) == 0 ? null
                        : (long)BinaryPrimitives.ReadUInt32LittleEndian(file[sizeAt..]) << 32 | BinaryPrimitives.ReadUInt32LittleEndian(file[(sizeAt + 4)..]);
                    files.Add((i, new string(end < 0 ? name : name[..end]), length));
                }
                return files;
            });
        }
        finally { ReleaseStgMedium(&medium); }
    }

    private static string SaveContents(nint data, int index, string name, long? size)
    {
        var medium = Get(data, Contents, index, Memory | Stream);
        string? unfinished = null;
        try
        {
            using var file = Attachments.Create(name);
            unfinished = file.Name;
            if (medium.Kind == Stream) CopyStream(medium.Handle, file);
            else if (medium.Kind == Memory)
                // The memory can be a little larger than the file.
                WithMemory(medium.Handle, bytes => { file.Write(size < bytes.Length ? bytes[..(int)size] : bytes); return 0; });
            else throw new NotSupportedException();
            unfinished = null;
            return file.Name;
        }
        finally
        {
            ReleaseStgMedium(&medium);
            if (unfinished is not null) File.Delete(unfinished);
        }
    }

    private static void CopyStream(nint stream, FileStream file)
    {
        const long longest = 4L << 30;
        if (stream == 0) throw new InvalidDataException();
        const int readSlot = 3, seekSlot = 5;
        // Some streams cannot do this. They are at the start already.
        ((delegate* unmanaged[Stdcall]<nint, long, uint, ulong*, int>)Method(stream, seekSlot))(stream, 0, 0, null);
        var buffer = new byte[1 << 18];
        fixed (byte* target = buffer)
        {
            while (true)
            {
                uint read = 0;
                Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, byte*, uint, uint*, int>)Method(stream, readSlot))(stream, target, (uint)buffer.Length, &read));
                if (read == 0) return;
                if (file.Length + read > longest) throw new InvalidDataException();
                file.Write(buffer, 0, (int)read);
            }
        }
    }

    private delegate T MemoryReader<out T>(ReadOnlySpan<byte> bytes);

    private static T WithMemory<T>(nint handle, MemoryReader<T> read)
    {
        var start = GlobalLock(handle);
        if (start is null) throw new InvalidDataException();
        try { return read(new ReadOnlySpan<byte>(start, checked((int)GlobalSize(handle)))); }
        finally { GlobalUnlock(handle); }
    }

    private static Format Describe(ushort id, int index, uint kinds) => new() { Id = id, Aspect = 1, Index = index, Kinds = kinds };

    private static bool Has(nint data, ushort id)
    {
        const int querySlot = 5;
        var format = Describe(id, -1, Memory);
        return data != 0 && ((delegate* unmanaged[Stdcall]<nint, Format*, int>)Method(data, querySlot))(data, &format) == 0;
    }

    private static Medium Get(nint data, ushort id, int index, uint kinds)
    {
        const int getSlot = 3;
        var format = Describe(id, index, kinds);
        Medium medium = default;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, Format*, Medium*, int>)Method(data, getSlot))(data, &format, &medium));
        return medium;
    }

    /// <summary>One entry of a COM object's method table.</summary>
    private static nint Method(nint instance, int slot) => (*(nint**)instance)[slot];

    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)] private static partial uint RegisterClipboardFormatW(string name);
    [LibraryImport("shell32")] private static partial uint DragQueryFileW(nint drop, uint index, char* buffer, uint size);
    [LibraryImport("ole32")] private static partial void ReleaseStgMedium(Medium* medium);
    [LibraryImport("kernel32")] private static partial void* GlobalLock(nint handle);
    [LibraryImport("kernel32")] private static partial int GlobalUnlock(nint handle);
    [LibraryImport("kernel32")] private static partial nuint GlobalSize(nint handle);
}
