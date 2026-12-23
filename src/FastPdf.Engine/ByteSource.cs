namespace FastPdf.Engine;

/// <summary>Where PDFium reads a document from.</summary>
public interface IByteSource : IAsyncDisposable
{
    long Length { get; }

    /// <summary>The problem behind the most recent failed read.</summary>
    Exception? LastError { get; }

    bool Read(long position, Span<byte> target);
}

/// <summary>A copy of a document in memory. It is written once from start to end and then only read.</summary>
public sealed class MemorySource : Stream, IByteSource
{
    private const int BlockSize = 1 << 20;
    private readonly List<byte[]> _blocks = [];
    private long _length;

    public Exception? LastError => null;

    public bool Read(long position, Span<byte> target)
    {
        if (position < 0 || position + target.Length > _length) return false;
        while (target.Length > 0)
        {
            var offset = (int)(position % BlockSize);
            var count = Math.Min(target.Length, BlockSize - offset);
            _blocks[(int)(position / BlockSize)].AsSpan(offset, count).CopyTo(target);
            target = target[count..];
            position += count;
        }
        return true;
    }

    public override void Write(ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            var offset = (int)(_length % BlockSize);
            if (offset == 0) _blocks.Add(new byte[BlockSize]);
            var count = Math.Min(data.Length, BlockSize - offset);
            data[..count].CopyTo(_blocks[^1].AsSpan(offset));
            data = data[count..];
            _length += count;
        }
    }

    public override long Length => _length;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Position { get => _length; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
