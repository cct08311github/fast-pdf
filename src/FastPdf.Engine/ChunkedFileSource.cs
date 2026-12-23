using Microsoft.Win32.SafeHandles;

namespace FastPdf.Engine;

/// <summary>
/// Reads a file in 1 MB blocks and keeps them in memory. PDFium asks for a few hundred bytes at a
/// time, which is very slow when the file is on a network server. Files up to
/// <see cref="FullCacheLimit"/> are read completely in the background, and the file is then
/// closed so that it is not locked on the server.
/// </summary>
public sealed class ChunkedFileSource : IDisposable
{
    public const int ChunkSize = 1 << 20;
    public const long FullCacheLimit = 256L << 20;

    private readonly object _gate = new();
    private readonly byte[]?[] _chunks;
    private readonly LinkedList<int> _recent = new();
    private readonly CancellationTokenSource _stop = new();
    private SafeFileHandle? _file;
    private int _loaded;

    public string FilePath { get; }
    public long Length { get; }
    public DateTime LastWriteUtc { get; }
    public Exception? LastError { get; private set; }
    public bool FullyCached { get { lock (_gate) return _loaded == _chunks.Length; } }
    public bool HoldsFileOpen { get { lock (_gate) return _file is not null; } }

    /// <summary>Completes when the background read ends, whether or not it read everything.</summary>
    public Task Prefetch { get; }

    public ChunkedFileSource(string path, bool prefetch = true)
    {
        FilePath = path;
        _file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.RandomAccess);
        Length = RandomAccess.GetLength(_file);
        LastWriteUtc = File.GetLastWriteTimeUtc(path);
        _chunks = new byte[(Length + ChunkSize - 1) / ChunkSize][];
        Prefetch = prefetch && Length > 0 && Length <= FullCacheLimit ? Task.Run(PrefetchAll) : Task.CompletedTask;
    }

    public bool Read(long position, Span<byte> target)
    {
        if (position < 0 || position + target.Length > Length) return false;
        while (target.Length > 0)
        {
            var index = (int)(position / ChunkSize);
            var offset = (int)(position % ChunkSize);
            byte[] chunk;
            try { chunk = GetChunk(index); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                LastError = e;
                return false;
            }
            var count = Math.Min(target.Length, chunk.Length - offset);
            chunk.AsSpan(offset, count).CopyTo(target);
            target = target[count..];
            position += count;
        }
        return true;
    }

    private byte[] GetChunk(int index)
    {
        SafeFileHandle file;
        lock (_gate)
        {
            if (_chunks[index] is { } hit)
            {
                if (Length > FullCacheLimit) { _recent.Remove(index); _recent.AddFirst(index); }
                return hit;
            }
            file = _file ?? throw new ObjectDisposedException(nameof(ChunkedFileSource));
        }

        // Read outside the lock, so a slow background read never blocks a page that is already cached.
        var start = (long)index * ChunkSize;
        var buffer = new byte[(int)Math.Min(ChunkSize, Length - start)];
        for (var done = 0; done < buffer.Length;)
        {
            var read = RandomAccess.Read(file, buffer.AsSpan(done), start + done);
            if (read == 0) throw new EndOfStreamException("The file became shorter while it was open.");
            done += read;
        }

        lock (_gate)
        {
            if (_chunks[index] is { } other) return other;
            _chunks[index] = buffer;
            _loaded++;
            if (Length > FullCacheLimit)
            {
                _recent.AddFirst(index);
                if (_recent.Count > FullCacheLimit / ChunkSize)
                {
                    _chunks[_recent.Last!.Value] = null;
                    _recent.RemoveLast();
                    _loaded--;
                }
            }
            else if (_loaded == _chunks.Length)
            {
                _file?.Dispose();
                _file = null;
            }
        }
        return buffer;
    }

    private void PrefetchAll()
    {
        try
        {
            for (var i = 0; i < _chunks.Length && !_stop.IsCancellationRequested; i++) GetChunk(i);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            LastError = e;
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        lock (_gate)
        {
            _file?.Dispose();
            _file = null;
        }
    }
}
