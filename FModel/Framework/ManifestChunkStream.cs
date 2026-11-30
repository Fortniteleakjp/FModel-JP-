using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using EpicManifestParser;
using EpicManifestParser.UE;
using Microsoft.Win32.SafeHandles;
using OffiUtils;
using Serilog;

namespace FModel.Framework;

/// <summary>
/// BuildPatch マニフェスト上のファイルをランダムアクセスで読むストリーム（Fortnite [LIVE] 用）。
/// <para>
/// EpicManifestParser の <see cref="FFileManifestStream"/> は同期読み込みでも中で非同期処理を待ち、
/// キャッシュ済みチャンクでも読むたびにファイルを開き直してスレッドプールへ読み込みを回す。
/// CUE4Parse は IoStore の圧縮ブロック（64KB）ごとに同期で読むので、並列に読むとスレッドプールが枯渇し、
/// マウントやエクスポートが数十秒止まる。ここではキャッシュ済みチャンクを開いたままのハンドルから同期で直接読み、
/// キャッシュに無いチャンクだけをライブラリに任せて（ダウンロード＋キャッシュ保存）並列に取得する。
/// </para>
/// </summary>
public sealed class ManifestChunkStream : RandomAccessStream
{
    private readonly FFileManifest _file;
    private readonly IReadOnlyList<FChunkPart> _parts;
    private readonly ManifestChunkCache _cache;
    private FFileManifestStream _fallback;
    private long _position;

    public ManifestChunkStream(FFileManifest file, ManifestChunkCache cache)
    {
        _file = file;
        _parts = file.ChunkParts;
        _cache = cache;
    }

    public string FileName => _file.FileName;

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _file.FileSize;

    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    public override int ReadAt(long position, byte[] buffer, int offset, int count)
        => ReadAt(position, buffer.AsSpan(offset, count));

    public override int ReadAt(long position, Span<byte> destination)
    {
        if (position < 0) throw new ArgumentOutOfRangeException(nameof(position));
        if (position >= Length || destination.IsEmpty) return 0;

        var count = (int) Math.Min(destination.Length, Length - position);
        if (!_file.TryFindChunkPart(position, out var partIndex, out var offsetInPart))
            return 0;

        List<MissingSegment> missing = null;
        var done = 0;
        while (done < count && partIndex < _parts.Count)
        {
            var part = _parts[partIndex++];
            var length = (int) Math.Min(part.Size - offsetInPart, (uint) (count - done));
            var segment = destination.Slice(done, length);

            if (!_cache.TryRead(part.Chunk, (long) part.Offset + offsetInPart, segment))
                (missing ??= []).Add(new MissingSegment(part.Chunk, position + done, done, length));

            done += length;
            offsetInPart = 0;
        }

        if (missing is not null)
            ReadMissing(missing, destination);

        return done;
    }

    public override Task<int> ReadAtAsync(long position, byte[] buffer, int offset, int count, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ReadAt(position, buffer.AsSpan(offset, count)));
    }

    public override ValueTask<int> ReadAtAsync(long position, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(ReadAt(position, buffer.Span));
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = ReadAt(_position, buffer.AsSpan(offset, count));
        _position += read;
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        var read = ReadAt(_position, buffer);
        _position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        return _position;
    }

    /// <summary>ファイル全体を読む。キャッシュに無いチャンクは並列にダウンロードされる</summary>
    public byte[] ReadAllBytes()
    {
        var data = GC.AllocateUninitializedArray<byte>(checked((int) Length));
        var read = ReadAt(0, data);
        if (read != data.Length)
            throw new EndOfStreamException($"Read {read} of {data.Length} bytes from '{FileName}'");
        return data;
    }

    /// <summary>
    /// キャッシュに無い部分をライブラリ経由で取得する（チャンク単位のロック・ダウンロード・キャッシュ保存はライブラリ任せ）。
    /// 複数チャンクにまたがる場合はまとめて並列に取りに行く
    /// </summary>
    private void ReadMissing(List<MissingSegment> missing, Span<byte> destination)
    {
        var fallback = Volatile.Read(ref _fallback);
        if (fallback is null)
        {
            var created = _file.GetStream();
            fallback = Interlocked.CompareExchange(ref _fallback, created, null) ?? created;
            if (!ReferenceEquals(fallback, created)) created.Dispose();
        }
        var buffers = new byte[missing.Count][];
        try
        {
            var tasks = new Task[missing.Count];
            for (var i = 0; i < missing.Count; i++)
            {
                var segment = missing[i];
                var buffer = buffers[i] = ArrayPool<byte>.Shared.Rent(segment.Length);
                tasks[i] = ReadExactlyAsync(fallback, segment.FilePosition, buffer, segment.Length);
            }

            Task.WaitAll(tasks);

            for (var i = 0; i < missing.Count; i++)
            {
                var segment = missing[i];
                buffers[i].AsSpan(0, segment.Length).CopyTo(destination.Slice(segment.DestinationOffset, segment.Length));
            }
        }
        catch (AggregateException e) when (e.InnerExceptions.Count == 1)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException!).Throw();
        }
        finally
        {
            foreach (var buffer in buffers)
                if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
        }

        _cache.OnDownloaded(missing.ConvertAll(static x => x.Chunk));
    }

    private static async Task ReadExactlyAsync(FFileManifestStream stream, long position, byte[] buffer, int length)
    {
        var done = 0;
        while (done < length)
        {
            var read = await stream.ReadAtAsync(position + done, buffer, done, length - done).ConfigureAwait(false);
            if (read <= 0) throw new EndOfStreamException();
            done += read;
        }
    }

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() { }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _fallback?.Dispose();
        base.Dispose(disposing);
    }

    private readonly record struct MissingSegment(FChunkInfo Chunk, long FilePosition, int DestinationOffset, int Length);
}

/// <summary>
/// EpicManifestParser がディスクに保存したチャンク（非圧縮、"{Hash:X16}_{Guid}.chunk"）を開いたまま使い回すキャッシュ。
/// 開いているハンドル数は上限付きで、古いものから閉じる
/// </summary>
public sealed class ManifestChunkCache : IDisposable
{
    private const int DefaultCapacity = 512;

    private readonly string _directory;
    private readonly int _capacity;
    private readonly object _lock = new();
    private readonly Dictionary<FChunkInfo, Entry> _entries = new(ReferenceEqualityComparer.Instance);
    private readonly LinkedList<Entry> _lru = [];
    private bool _disposed;

    private long _hits;
    private long _misses;
    private int _namingMismatch;

    public ManifestChunkCache(string directory, int capacity = DefaultCapacity)
    {
        _directory = directory;
        _capacity = capacity;
    }

    /// <summary>ディスクキャッシュから読めた回数</summary>
    public long Hits => Interlocked.Read(ref _hits);
    /// <summary>キャッシュに無くダウンロードに回した回数</summary>
    public long Misses => Interlocked.Read(ref _misses);
    /// <summary>
    /// ライブラリが保存したチャンクをこのクラスの命名で見つけられた（＝命名規則が一致している）か。
    /// 一致を確認できないうちはキャッシュ整理を行わない
    /// </summary>
    public bool NamingVerified => Hits > 0 && Volatile.Read(ref _namingMismatch) == 0;

    public static string GetFileName(FChunkInfo chunk) => $"{chunk.Hash:X16}_{chunk.Guid}.chunk";

    public bool TryRead(FChunkInfo chunk, long offsetInChunk, Span<byte> destination)
    {
        var entry = Rent(chunk);
        if (entry is null)
        {
            Interlocked.Increment(ref _misses);
            return false;
        }

        try
        {
            // 別スレッドがまだ書き込み中のファイルを開いた場合は長さが足りない。ダウンロード側（ライブラリのロック）に任せる
            if (offsetInChunk + destination.Length > entry.Length)
            {
                Invalidate(entry);
                Interlocked.Increment(ref _misses);
                return false;
            }

            var done = 0;
            while (done < destination.Length)
            {
                var read = RandomAccess.Read(entry.Handle, destination[done..], offsetInChunk + done);
                if (read <= 0)
                {
                    Invalidate(entry);
                    Interlocked.Increment(ref _misses);
                    return false;
                }
                done += read;
            }

            Interlocked.Increment(ref _hits);
            return true;
        }
        finally
        {
            Return(entry);
        }
    }

    /// <summary>ダウンロード後に、ライブラリが想定どおりの名前で保存したかを確かめる（命名が変わったら整理を止める）</summary>
    internal void OnDownloaded(List<FChunkInfo> chunks)
    {
        if (chunks.Count == 0 || Volatile.Read(ref _namingMismatch) != 0) return;

        foreach (var chunk in chunks)
        {
            if (File.Exists(Path.Combine(_directory, GetFileName(chunk)))) return;
        }

        if (Interlocked.Exchange(ref _namingMismatch, 1) == 0)
            Log.Warning("Downloaded BuildPatch chunks were not found under the expected cache file names in {Directory}; chunk cache pruning is disabled", _directory);
    }

    private Entry Rent(FChunkInfo chunk)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.TryGetValue(chunk, out var cached))
            {
                cached.References++;
                _lru.Remove(cached.Node);
                _lru.AddFirst(cached.Node);
                return cached;
            }
        }

        var path = Path.Combine(_directory, GetFileName(chunk));
        if (!File.Exists(path)) return null;

        SafeFileHandle handle;
        long length;
        try
        {
            handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            length = RandomAccess.GetLength(handle);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        lock (_lock)
        {
            if (_disposed)
            {
                handle.Dispose();
                throw new ObjectDisposedException(nameof(ManifestChunkCache));
            }

            if (_entries.TryGetValue(chunk, out var raced))
            {
                handle.Dispose();
                raced.References++;
                return raced;
            }

            var entry = new Entry(chunk, handle, length) { References = 1 };
            entry.Node = _lru.AddFirst(entry);
            _entries[chunk] = entry;
            TrimLocked();
            return entry;
        }
    }

    private void Return(Entry entry)
    {
        lock (_lock)
        {
            entry.References--;
            if (entry.Removed && entry.References == 0)
                entry.Handle.Dispose();
        }
    }

    private void Invalidate(Entry entry)
    {
        lock (_lock)
        {
            if (entry.Removed) return;
            RemoveLocked(entry);
        }
    }

    private void TrimLocked()
    {
        var node = _lru.Last;
        while (_entries.Count > _capacity && node is not null)
        {
            var previous = node.Previous;
            if (node.Value.References == 0)
                RemoveLocked(node.Value);
            node = previous;
        }
    }

    private void RemoveLocked(Entry entry)
    {
        entry.Removed = true;
        _entries.Remove(entry.Chunk);
        _lru.Remove(entry.Node);
        if (entry.References == 0)
            entry.Handle.Dispose();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var entry in _entries.Values)
            {
                entry.Removed = true;
                if (entry.References == 0)
                    entry.Handle.Dispose();
            }
            _entries.Clear();
            _lru.Clear();
        }
    }

    private sealed class Entry(FChunkInfo chunk, SafeFileHandle handle, long length)
    {
        public readonly FChunkInfo Chunk = chunk;
        public readonly SafeFileHandle Handle = handle;
        public readonly long Length = length;
        public LinkedListNode<Entry> Node;
        public int References;
        public bool Removed;
    }
}
