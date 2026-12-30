using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FastPdf.Engine;

namespace FastPdf.Preview;

/// <summary>
/// Reads the document from the stream that File Explorer or Outlook provides. Every call goes to their process, so it
/// reads large blocks and keeps the recent ones.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class StreamSource : IByteSource
{
    private const int BlockSize = 1 << 19;
    private const int BlocksKept = 64;
    private const int ReadSlot = 3, SeekSlot = 5;

    private readonly object _gate = new();
    private readonly Dictionary<long, byte[]> _blocks = [];
    private readonly LinkedList<long> _recent = new();
    private nint _stream;

    public long Length { get; }
    public Exception? LastError { get; private set; }

    /// <summary>Takes over the reference. Must run on a thread without its own apartment, like every later read.</summary>
    public StreamSource(nint stream)
    {
        _stream = stream;
        try { Length = Seek(0, SeekOrigin.End); }
        catch
        {
            Marshal.Release(stream);
            _stream = 0;
            throw;
        }
    }

    public bool Read(long position, Span<byte> target)
    {
        if (position < 0 || position > Length || target.Length > Length - position)
        {
            LastError = new EndOfStreamException();
            return false;
        }
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_stream == 0, this);
                while (target.Length > 0)
                {
                    var block = Block(position / BlockSize);
                    var offset = (int)(position % BlockSize);
                    var count = Math.Min(target.Length, block.Length - offset);
                    block.AsSpan(offset, count).CopyTo(target);
                    target = target[count..];
                    position += count;
                }
            }
            return true;
        }
        catch (Exception e)
        {
            LastError = e;
            return false;
        }
    }

    private byte[] Block(long index)
    {
        if (_blocks.TryGetValue(index, out var block))
        {
            _recent.Remove(index);
            _recent.AddFirst(index);
            return block;
        }
        ObjectDisposedException.ThrowIf(_stream == 0, this);
        var start = index * BlockSize;
        block = new byte[(int)Math.Min(BlockSize, Length - start)];
        if (Seek(start, SeekOrigin.Begin) != start) throw new IOException("無法移到要讀取的位置。");
        fixed (byte* target = block)
        {
            for (var done = 0; done < block.Length;)
            {
                uint read = 0;
                var result = ((delegate* unmanaged[Stdcall]<nint, byte*, uint, uint*, int>)Win32.Method(_stream, ReadSlot))(_stream, target + done, (uint)(block.Length - done), &read);
                Marshal.ThrowExceptionForHR(result);
                if (read == 0 || read > block.Length - done) throw new EndOfStreamException();
                done += (int)read;
            }
        }
        _blocks[index] = block;
        _recent.AddFirst(index);
        if (_recent.Count > BlocksKept)
        {
            _blocks.Remove(_recent.Last!.Value);
            _recent.RemoveLast();
        }
        return block;
    }

    private long Seek(long offset, SeekOrigin origin)
    {
        ulong position = 0;
        var result = ((delegate* unmanaged[Stdcall]<nint, long, uint, ulong*, int>)Win32.Method(_stream, SeekSlot))(_stream, offset, (uint)origin, &position);
        Marshal.ThrowExceptionForHR(result);
        return checked((long)position);
    }

    public ValueTask DisposeAsync() => new(Task.Run(() =>
    {
        lock (_gate)
        {
            if (_stream != 0) Marshal.Release(_stream);
            _stream = 0;
            _blocks.Clear();
        }
    }));
}
