using Microsoft.Win32.SafeHandles;

namespace FastPdf.Engine;

/// <summary>
/// Reads a file in 1 MB blocks and keeps them in memory. PDFium asks for a few hundred bytes at a
/// time, which is very slow when the file is on a network server. Files up to
/// <see cref="FullCacheLimit"/> are normally read completely in the background, and the file is then
/// closed so that it is not locked on the server.
/// </summary>
public sealed class ChunkedFileSource : IDisposable, IByteSource
{
    public const int ChunkSize = 1 << 20;
    public const long FullCacheLimit = 256L << 20;

    /// <summary>All open files together keep at most this much in memory; further files keep only recent blocks.</summary>
    private const long SharedLimit = 1L << 30;
    /// <summary>A file on a server can claim any length without having it.</summary>
    private const long LongestFile = 1L << 40;
    private const int RecentChunks = 64;
    private const int PrefetchAttempts = 30;
    private static long _shared;

    /// <summary>How long to leave a server alone that did not answer.</summary>
    internal static TimeSpan RetryAfter { get; set; } = TimeSpan.FromSeconds(3);

    private readonly object _gate = new();
    private readonly byte[]?[] _chunks;
    private readonly LinkedList<int> _recent = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly object _reopening = new();
    private readonly List<SafeFileHandle> _broken = [];
    private SafeFileHandle? _file;
    private long _lastTry = long.MinValue;
    private readonly bool _keepAll;
    private int _loaded;
    private int _disposed;

    public string FilePath { get; }
    public long Length { get; }
    public DateTime LastWriteUtc { get; }
    public Exception? LastError { get; private set; }
    public bool FullyCached { get { lock (_gate) return _loaded == _chunks.Length; } }
    public bool HoldsFileOpen { get { lock (_gate) return _file is not null; } }

    /// <summary>Completes when the background read ends, whether or not it read everything.</summary>
    public Task Prefetch { get; }

    /// <param name="persist">Keeps trying in the background when the connection is lost before everything was read.</param>
    /// <param name="isLocal">A temporary file. It is quick to read again, so it does not take memory from files on a server.</param>
    public ChunkedFileSource(string path, bool prefetch = true, bool persist = false, bool isLocal = false)
    {
        FilePath = path;
        _file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.RandomAccess);
        try
        {
            Length = RandomAccess.GetLength(_file);
            if (Length > LongestFile) throw new IOException("The file is too large.");
            LastWriteUtc = File.GetLastWriteTimeUtc(_file);
            _chunks = new byte[(Length + ChunkSize - 1) / ChunkSize][];
        }
        catch
        {
            _file.Dispose();
            throw;
        }
        _keepAll = !isLocal && Length <= FullCacheLimit && Interlocked.Add(ref _shared, Length) <= SharedLimit;
        if (!isLocal && !_keepAll && Length <= FullCacheLimit) Interlocked.Add(ref _shared, -Length);
        Prefetch = prefetch && Length > 0 && _keepAll ? Task.Run(() => PrefetchAllAsync(persist)) : Task.CompletedTask;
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
                if (!_keepAll) { _recent.Remove(index); _recent.AddFirst(index); }
                return hit;
            }
            file = _file ?? throw new ObjectDisposedException(nameof(ChunkedFileSource));
        }

        // Read outside the lock, so a slow background read never blocks a page that is already cached.
        var start = (long)index * ChunkSize;
        var buffer = new byte[(int)Math.Min(ChunkSize, Length - start)];
        try { Fill(file, buffer, start); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // Another thread read this block at the same moment, and may have closed the file because it was the last one.
            lock (_gate)
                if (_chunks[index] is { } finished) return finished;
            // After a lost connection the open file stays useless, also when the server is back.
            if (Reopen(file) is not { } again) throw;
            Fill(again, buffer, start);
        }

        lock (_gate)
        {
            if (_chunks[index] is { } other) return other;
            _chunks[index] = buffer;
            _loaded++;
            if (!_keepAll)
            {
                _recent.AddFirst(index);
                if (_recent.Count > RecentChunks)
                {
                    _chunks[_recent.Last!.Value] = null;
                    _recent.RemoveLast();
                    _loaded--;
                }
            }
            else if (_loaded == _chunks.Length)
            {
                CloseFiles();
            }
        }
        return buffer;
    }

    private static void Fill(SafeFileHandle file, byte[] buffer, long start)
    {
        for (var done = 0; done < buffer.Length;)
        {
            var read = RandomAccess.Read(file, buffer.AsSpan(done), start + done);
            if (read == 0) throw new EndOfStreamException("The file became shorter while it was open.");
            done += read;
        }
    }

    /// <summary>Opens the file again in place of one that stopped working. Null when that fails or when it is another file by now.</summary>
    private SafeFileHandle? Reopen(SafeFileHandle broken)
    {
        lock (_reopening)
        {
            lock (_gate)
            {
                if (_disposed != 0 || _file is null) return null;
                if (_file != broken) return _file;
            }
            // Each attempt can take many seconds, and PDFium asks for one part after another.
            if (_lastTry != long.MinValue && Environment.TickCount64 - _lastTry < RetryAfter.TotalMilliseconds) return null;
            SafeFileHandle? file = null;
            try
            {
                file = File.OpenHandle(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.RandomAccess);
                if (RandomAccess.GetLength(file) == Length && File.GetLastWriteTimeUtc(file) == LastWriteUtc)
                {
                    lock (_gate)
                    {
                        if (_disposed == 0 && _file == broken)
                        {
                            // Another thread may still be in a read with the old one.
                            _broken.Add(broken);
                            _file = file;
                            _lastTry = long.MinValue;
                            return file;
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            _lastTry = Environment.TickCount64;
            file?.Dispose();
            return null;
        }
    }

    /// <summary>Makes the open file useless, like a lost connection does.</summary>
    internal void BreakForTest()
    {
        lock (_gate) _file?.Dispose();
    }

    private async Task PrefetchAllAsync(bool persist)
    {
        for (var attempt = 1; !_stop.IsCancellationRequested; attempt++)
        {
            try
            {
                for (var i = 0; i < _chunks.Length && !_stop.IsCancellationRequested; i++) GetChunk(i);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                LastError = e;
                if (!persist || attempt == PrefetchAttempts) return;
            }
            try { await Task.Delay(RetryAfter * Math.Min(attempt, 10), _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_keepAll) Interlocked.Add(ref _shared, -Length);
        _stop.Cancel();
        lock (_gate)
        {
            CloseFiles();
        }
    }

    private void CloseFiles()
    {
        _file?.Dispose();
        _file = null;
        foreach (var file in _broken) file.Dispose();
        _broken.Clear();
    }

    /// <summary>Closes the file and waits for a background read to let go of it, so that it can be changed right away.</summary>
    public async ValueTask DisposeAsync()
    {
        Dispose();
        await Prefetch.ConfigureAwait(false);
    }
}
