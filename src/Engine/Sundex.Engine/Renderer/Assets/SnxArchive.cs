using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;

namespace Sundex.Engine.Renderer.Assets;

/// <summary>Kind of content packed in a <see cref="SnxArchive" />.</summary>
public enum SnxArchiveKind : uint
{
    Library = 1,
    Level = 2
}

/// <summary>Directory entry inside a <see cref="SnxArchive" />.</summary>
public readonly record struct SnxArchiveEntry(
    string Path,
    ulong Offset,
    uint CompressedLength,
    uint UncompressedLength,
    bool Compressed);

/// <summary>
///     Single-file indexed archive (<c>.snx.lib</c> shared asset libraries and <c>.snx.lvl</c> shipping level bundles)
///     with an uncompressed directory table and per-entry Brotli-compressed blobs for zero-extraction random access.
/// </summary>
public sealed class SnxArchive : IDisposable
{
    public const uint Magic = 0x41584E53u; // "SNXA" little-endian
    public const uint FormatVersion = 1u;
    public const string LibraryExtension = ".snx.lib";
    public const string LevelExtension = ".snx.lvl";

    // Archives inside larger files, see Mount.
    private static readonly ConcurrentDictionary<string, long> Mounts = new();

    private readonly FileStream _stream;
    private readonly long _start;
    private readonly Lock _readLock = new();
    private readonly Dictionary<string, SnxArchiveEntry> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SnxArchiveEntry> _entries = [];

    private SnxArchive(string filePath, FileStream stream, SnxArchiveKind kind, long start)
    {
        _start = start;
        FilePath = Path.GetFullPath(filePath);
        _stream = stream;
        Kind = kind;
    }

    public string FilePath { get; }
    public SnxArchiveKind Kind { get; }
    public IReadOnlyList<SnxArchiveEntry> Entries => _entries;

    /// <summary>
    ///     Makes <paramref name="linkPath" /> a link to the archive that lies uncompressed at <paramref name="start" /> in
    ///     <paramref name="filePath" />, such as an asset in an APK. It opens like any other archive from then on.
    /// </summary>
    public static void Mount(string linkPath, string filePath, long start)
    {
        linkPath = Path.GetFullPath(linkPath);
        Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
        File.Delete(linkPath);
        File.CreateSymbolicLink(linkPath, filePath);
        Mounts[linkPath] = start;
    }

    public static SnxArchive Open(string filePath)
    {
        var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var start = Mounts.GetValueOrDefault(Path.GetFullPath(filePath));
            fs.Position = start;
            Span<byte> header = stackalloc byte[24];
            fs.ReadExactly(header);
            var magic = BinaryPrimitives.ReadUInt32LittleEndian(header[0..4]);
            if (magic != Magic)
                throw new InvalidDataException($"Invalid SNXA archive magic 0x{magic:X8} in '{filePath}'.");
            var version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
            if (version != FormatVersion)
                throw new InvalidDataException($"Unsupported SNXA archive version {version} in '{filePath}'.");
            var kind = (SnxArchiveKind)BinaryPrimitives.ReadUInt32LittleEndian(header[8..12]);
            var entryCount = BinaryPrimitives.ReadInt32LittleEndian(header[12..16]);
            var dirOffset = BinaryPrimitives.ReadUInt64LittleEndian(header[16..24]);
            if (entryCount < 0 || (long)dirOffset > fs.Length - start)
                throw new InvalidDataException($"Corrupt SNXA archive directory in '{filePath}'.");

            var archive = new SnxArchive(filePath, fs, kind, start);
            fs.Position = start + (long)dirOffset;
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);
            for (var i = 0; i < entryCount; i++)
            {
                var path = NormalizePath(br.ReadString());
                var offset = br.ReadUInt64();
                var compLen = br.ReadUInt32();
                var uncompLen = br.ReadUInt32();
                var flags = br.ReadByte();
                if ((long)(offset + compLen) > (long)dirOffset)
                    throw new InvalidDataException($"Archive entry '{path}' extends past directory table.");
                var entry = new SnxArchiveEntry(path, offset, compLen, uncompLen, (flags & 1) != 0);
                archive._entries.Add(entry);
                archive._byPath[path] = entry;
            }
            return archive;
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    public bool Contains(string entryPath) => _byPath.ContainsKey(NormalizePath(entryPath));

    public bool TryGetEntry(string entryPath, out SnxArchiveEntry entry) =>
        _byPath.TryGetValue(NormalizePath(entryPath), out entry);

    /// <summary>Reads and decompresses the full entry payload in memory.</summary>
    public byte[] ReadBytes(string entryPath)
    {
        var normalized = NormalizePath(entryPath);
        if (!_byPath.TryGetValue(normalized, out var entry))
            throw new FileNotFoundException($"Entry '{normalized}' not found in archive '{FilePath}'.", normalized);

        var raw = new byte[entry.CompressedLength];
        lock (_readLock)
        {
            _stream.Position = _start + (long)entry.Offset;
            _stream.ReadExactly(raw);
        }

        if (!entry.Compressed) return raw;
        var dst = new byte[entry.UncompressedLength];
        using var ms = new MemoryStream(raw);
        using var brotli = new BrotliStream(ms, CompressionMode.Decompress, leaveOpen: false);
        brotli.ReadExactly(dst);
        return dst;
    }

    /// <summary>Returns a seekable stream over the uncompressed entry contents.</summary>
    public MemoryStream OpenRead(string entryPath) => new(ReadBytes(entryPath), writable: false);

    /// <summary>
    ///     Returns a seekable read-only stream over <paramref name="entryPath" />. Uncompressed entries stream
    ///     directly from the backing <see cref="FileStream" /> without allocating the whole entry in RAM; compressed
    ///     entries decompress into memory. Pass <paramref name="ownsArchive" /> to dispose this archive when the
    ///     returned stream is disposed.
    /// </summary>
    public Stream OpenEntryStream(string entryPath, bool ownsArchive = false)
    {
        var normalized = NormalizePath(entryPath);
        if (!_byPath.TryGetValue(normalized, out var entry))
            throw new FileNotFoundException($"Entry '{normalized}' not found in archive '{FilePath}'.", normalized);

        if (!entry.Compressed)
            return new ArchiveSliceStream(this, (long)entry.Offset, entry.UncompressedLength, ownsArchive);

        var bytes = ReadBytes(normalized);
        if (ownsArchive) Dispose();
        return new MemoryStream(bytes, writable: false);
    }

    internal int ReadSlice(long absoluteOffset, byte[] buffer, int offset, int count)
    {
        lock (_readLock)
        {
            _stream.Position = _start + absoluteOffset;
            return _stream.Read(buffer, offset, count);
        }
    }

    public void Dispose() => _stream.Dispose();

    private sealed class ArchiveSliceStream(SnxArchive archive, long baseOffset, long length, bool ownsArchive) : Stream
    {
        private long _position;
        private bool _disposed;

        public override bool CanRead => !_disposed;
        public override bool CanSeek => !_disposed;
        public override bool CanWrite => false;
        public override long Length => length;

        public override long Position
        {
            get => _position;
            set
            {
                if (value < 0 || value > length) throw new ArgumentOutOfRangeException(nameof(value));
                _position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var remaining = length - _position;
            if (remaining <= 0 || count <= 0) return 0;
            var toRead = (int)Math.Min(count, remaining);
            var read = archive.ReadSlice(baseOffset + _position, buffer, offset, toRead);
            _position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var next = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (next < 0 || next > length) throw new IOException("Attempted to seek outside archive entry bounds.");
            _position = next;
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (disposing && ownsArchive) archive.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    public static string NormalizePath(string path)
    {
        var normalized = path.Replace('\\', '/').TrimStart('/');
        if (normalized.Contains('\0') || normalized.Split('/').Any(s => s is ".."))
            throw new InvalidDataException($"Invalid archive entry path '{path}'.");
        return normalized;
    }

    /// <summary>Atomically writes a <see cref="SnxArchive" /> from a set of named entries.</summary>
    public static void Create(string outputPath, SnxArchiveKind kind, IEnumerable<(string Path, byte[] Data, bool Compress)> entries)
    {
        var fullPath = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var tmpPath = fullPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            var directory = new List<SnxArchiveEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                // Reserve 24-byte header.
                fs.Position = 24;

                foreach (var (rawPath, data, compress) in entries)
                {
                    var path = NormalizePath(rawPath);
                    if (!seen.Add(path)) continue;

                    byte[] payload = data;
                    var isCompressed = false;
                    if (compress && data.Length > 64)
                    {
                        using var ms = new MemoryStream();
                        using (var brotli = new BrotliStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                            brotli.Write(data);
                        if (ms.Length < data.Length)
                        {
                            payload = ms.ToArray();
                            isCompressed = true;
                        }
                    }

                    var offset = (ulong)fs.Position;
                    fs.Write(payload);
                    directory.Add(new SnxArchiveEntry(path, offset, (uint)payload.Length, (uint)data.Length, isCompressed));
                }

                var dirOffset = (ulong)fs.Position;
                using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: true))
                {
                    foreach (var e in directory)
                    {
                        bw.Write(e.Path);
                        bw.Write(e.Offset);
                        bw.Write(e.CompressedLength);
                        bw.Write(e.UncompressedLength);
                        bw.Write((byte)(e.Compressed ? 1 : 0));
                    }
                }

                fs.Position = 0;
                Span<byte> header = stackalloc byte[24];
                BinaryPrimitives.WriteUInt32LittleEndian(header[0..4], Magic);
                BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], FormatVersion);
                BinaryPrimitives.WriteUInt32LittleEndian(header[8..12], (uint)kind);
                BinaryPrimitives.WriteInt32LittleEndian(header[12..16], directory.Count);
                BinaryPrimitives.WriteUInt64LittleEndian(header[16..24], dirOffset);
                fs.Write(header);
            }

            File.Move(tmpPath, fullPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }
}
