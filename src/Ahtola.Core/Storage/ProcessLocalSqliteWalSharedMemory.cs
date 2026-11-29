namespace Ahtola.Core.Storage;

/// <summary>
/// SQLite <c>-shm</c> WAL-index memory shared by every connection in the current process, used on
/// WASI where there is no <c>mmap</c> or file mapping to make the index visible across processes.
/// </summary>
/// <remarks>
/// The companion <c>-shm</c> file is still created and kept on disk because the SQLite role locks
/// use it as their carrier, but the index bytes live in one process-wide heap region per canonical
/// path. That matches what <see cref="ProcessLocalByteRangeLocks"/> already promises: coordination
/// among this process's own connections, nothing across processes. When the last mapping of a path
/// closes, the region is dropped; the next open starts from an empty index and rebuilds it from the
/// WAL, as SQLite does with a stale or missing <c>-shm</c>.
/// </remarks>
internal static class ProcessLocalSqliteWalSharedMemory
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, Region> Regions = new(StringComparer.Ordinal);

    internal static ISqliteWalSharedMemoryMapping Open(string path, FileOpenMode mode, bool readOnly)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (readOnly && mode == FileOpenMode.CreateNew)
            throw new ArgumentException("A newly created shared-memory file cannot be opened read-only.", nameof(readOnly));

        var canonicalPath = Path.GetFullPath(path);
        var fileMode = mode switch
        {
            FileOpenMode.OpenExisting => FileMode.Open,
            FileOpenMode.OpenOrCreate when readOnly => FileMode.Open,
            FileOpenMode.OpenOrCreate => FileMode.OpenOrCreate,
            FileOpenMode.CreateNew => FileMode.CreateNew,
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported file open mode."),
        };

        lock (Sync)
        {
            // Create (or require) the carrier file exactly as the mapped implementation would, so
            // lock acquisition on it and the open-mode errors behave the same.
            using (File.OpenHandle(
                       canonicalPath,
                       fileMode,
                       readOnly ? FileAccess.Read : FileAccess.ReadWrite,
                       FileShare.ReadWrite | FileShare.Delete,
                       FileOptions.None))
            {
            }

            if (!Regions.TryGetValue(canonicalPath, out var region))
            {
                region = new Region(canonicalPath);
                Regions.Add(canonicalPath, region);
            }

            region.References++;
            return new Mapping(region, readOnly, ProcessLocalByteRangeLocks.GetFileIdentity(canonicalPath));
        }
    }

    private static void Release(Region region)
    {
        lock (Sync)
        {
            if (--region.References == 0)
                Regions.Remove(region.Path);
        }
    }

    private sealed class Region(string path)
    {
        internal string Path { get; } = path;

        internal int References { get; set; }

        internal byte[] Bytes { get; set; } = [];
    }

    private sealed class Mapping(
        Region region,
        bool readOnly,
        SqliteWalSharedMemoryCarrierIdentity carrierIdentity)
        : ISqliteWalSharedMemoryMapping, ISqliteWalSharedMemoryCarrierIdentity
    {
        private Region? _region = region;

        public long Length
        {
            get
            {
                lock (Sync)
                    return GetRegion().Bytes.LongLength;
            }
        }

        public bool IsReadOnly { get; } = readOnly;

        public SqliteWalSharedMemoryCarrierIdentity CarrierIdentity { get; } = carrierIdentity;

        public void Read(long position, Span<byte> destination)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(position);
            lock (Sync)
            {
                var bytes = GetRegion().Bytes;
                if (position > bytes.LongLength || destination.Length > bytes.LongLength - position)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(position),
                        "The shared-memory access exceeds the current mapping length.");
                }

                bytes.AsSpan(checked((int)position), destination.Length).CopyTo(destination);
            }
        }

        public void Write(long position, ReadOnlySpan<byte> source)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(position);
            lock (Sync)
            {
                var region = GetRegion();
                if (IsReadOnly)
                    throw new InvalidOperationException("Cannot write to a shared-memory mapping opened read-only.");
                if (source.Length > int.MaxValue - position)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(position),
                        "The shared-memory write exceeds the maximum managed array length.");
                }

                var requiredLength = checked((int)position + source.Length);
                if (requiredLength > region.Bytes.Length)
                {
                    var bytes = region.Bytes;
                    Array.Resize(ref bytes, requiredLength);
                    region.Bytes = bytes;
                }

                source.CopyTo(region.Bytes.AsSpan(checked((int)position), source.Length));
            }
        }

        public void MemoryBarrier()
        {
            lock (Sync)
            {
                _ = GetRegion();
                Thread.MemoryBarrier();
            }
        }

        public void Dispose()
        {
            Region? region;
            lock (Sync)
            {
                region = _region;
                _region = null;
            }

            if (region is not null)
                Release(region);
        }

        private Region GetRegion()
            => _region ?? throw new ObjectDisposedException(nameof(ProcessLocalSqliteWalSharedMemory));
    }
}
