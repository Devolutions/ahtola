using System.Runtime.CompilerServices;
using Microsoft.Win32.SafeHandles;

namespace Ahtola.Core.Storage;

/// <summary>
/// Byte-range locks emulated inside the current process, used on WASI where the host offers no
/// advisory file locking at all.
/// </summary>
/// <remarks>
/// <para>
/// WASI 0.2/0.3 filesystems have no <c>fcntl</c>/<c>LockFileEx</c> equivalent, so a WebAssembly
/// component (for example one compiled by NetWasm) cannot coordinate with another process through
/// the file system. What it still needs is coordination between the connections it opens itself,
/// which is exactly what the SQLite locking protocol layered on these ranges provides. This table
/// gives those connections the same contract the native back ends give: open-file-description
/// semantics like Linux <c>F_OFD_SETLK</c> (each handle owns its ranges, a handle re-locking a
/// range it holds converts the mode, other handles conflict on shared-versus-exclusive overlap),
/// and release when the handle closes.
/// </para>
/// <para>
/// It cannot exclude a second process. Two WASI instances, or a WASI instance and a native
/// process, must not open the same database file at the same time — the same restriction SQLite's
/// own WASI builds carry. It is enabled only when <see cref="OperatingSystem.IsWasi"/> is true; every
/// other platform without native locks keeps failing closed with
/// <see cref="PlatformNotSupportedException"/>.
/// </para>
/// </remarks>
internal static class ProcessLocalByteRangeLocks
{
    private static readonly object Sync = new();
    private static readonly ConditionalWeakTable<SafeFileHandle, string> HandlePaths = new();
    private static readonly Dictionary<string, List<LockedRange>> Files = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, ulong> FileIdentities = new(StringComparer.Ordinal);

    // Identities are numbered rather than hashed so two paths can never share one. The device half
    // is a fixed marker that no native back end produces for a real volume.
    private const ulong ProcessLocalDevice = ulong.MaxValue;

    /// <summary>Whether the current platform uses this emulation instead of OS locks.</summary>
    internal static bool IsActive => OperatingSystem.IsWasi();

    /// <summary>
    /// Associates a handle Ahtola opened with the file it locks, so ranges taken through different
    /// handles to the same file conflict with each other.
    /// </summary>
    internal static void Register(SafeFileHandle handle, string path)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentException.ThrowIfNullOrEmpty(path);
        var canonicalPath = Path.GetFullPath(path);
        lock (Sync)
            HandlePaths.AddOrUpdate(handle, canonicalPath);
    }

    /// <summary>
    /// The stand-in for a device/inode identity: a number assigned to each canonical path the first
    /// time it is seen, stable for the life of the process.
    /// </summary>
    internal static SqliteWalSharedMemoryCarrierIdentity GetFileIdentity(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var canonicalPath = Path.GetFullPath(path);
        lock (Sync)
            return GetFileIdentityCore(canonicalPath);
    }

    /// <summary>The identity of the file a registered handle was opened on.</summary>
    internal static SqliteWalSharedMemoryCarrierIdentity GetFileIdentity(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        lock (Sync)
        {
            if (!HandlePaths.TryGetValue(handle, out var path))
            {
                throw new PlatformNotSupportedException(
                    "On WASI, file identity is only known for handles Ahtola opened for locking.");
            }

            return GetFileIdentityCore(path);
        }
    }

    private static SqliteWalSharedMemoryCarrierIdentity GetFileIdentityCore(string canonicalPath)
    {
        if (!FileIdentities.TryGetValue(canonicalPath, out var file))
        {
            file = (ulong)FileIdentities.Count + 1;
            FileIdentities.Add(canonicalPath, file);
        }

        return new SqliteWalSharedMemoryCarrierIdentity(ProcessLocalDevice, file);
    }

    internal static bool TryLock(
        SafeFileHandle handle,
        long offset,
        long length,
        SqliteWalByteRangeLockMode mode,
        out IOException? contention)
    {
        var end = GetEnd(offset, length);
        lock (Sync)
        {
            var ranges = GetRanges(handle);
            foreach (var range in ranges)
            {
                if (ReferenceEquals(range.Owner, handle) || !range.Overlaps(offset, end))
                    continue;
                if (mode == SqliteWalByteRangeLockMode.Exclusive || range.Mode == SqliteWalByteRangeLockMode.Exclusive)
                {
                    contention = new IOException(
                        $"The byte range [{offset}, {end}) is locked by another connection in this process.");
                    return false;
                }
            }

            SetRange(ranges, handle, offset, end, mode);
            contention = null;
            return true;
        }
    }

    internal static void Unlock(SafeFileHandle handle, long offset, long length)
    {
        var end = GetEnd(offset, length);
        lock (Sync)
            SetRange(GetRanges(handle), handle, offset, end, mode: null);
    }

    /// <summary>
    /// Whether another handle holds any lock overlapping the range — the question
    /// <c>F_OFD_GETLK</c> with a write lock answers, and the one the native back ends answer.
    /// </summary>
    internal static bool HasConflictingExclusiveLock(SafeFileHandle handle, long offset, long length)
    {
        var end = GetEnd(offset, length);
        lock (Sync)
        {
            foreach (var range in GetRanges(handle))
            {
                if (!ReferenceEquals(range.Owner, handle) && range.Overlaps(offset, end))
                    return true;
            }

            return false;
        }
    }

    /// <summary>Drops every range a handle holds, as closing a native handle would.</summary>
    internal static void Release(SafeFileHandle handle)
    {
        lock (Sync)
        {
            if (!HandlePaths.TryGetValue(handle, out var path) || !Files.TryGetValue(path, out var ranges))
                return;

            ranges.RemoveAll(range => ReferenceEquals(range.Owner, handle));
            if (ranges.Count == 0)
                Files.Remove(path);
        }
    }

    private static List<LockedRange> GetRanges(SafeFileHandle handle)
    {
        if (!HandlePaths.TryGetValue(handle, out var path))
        {
            throw new PlatformNotSupportedException(
                "Process-local SQLite byte-range locks can only lock handles Ahtola opened for locking.");
        }

        if (!Files.TryGetValue(path, out var ranges))
        {
            ranges = [];
            Files.Add(path, ranges);
        }

        // A handle closed without unlocking releases its locks, as it would natively.
        ranges.RemoveAll(static range => range.Owner.IsClosed);
        return ranges;
    }

    private static void SetRange(
        List<LockedRange> ranges,
        SafeFileHandle owner,
        long start,
        long end,
        SqliteWalByteRangeLockMode? mode)
    {
        for (var index = ranges.Count - 1; index >= 0; index--)
        {
            var range = ranges[index];
            if (!ReferenceEquals(range.Owner, owner) || !range.Overlaps(start, end))
                continue;

            ranges.RemoveAt(index);
            if (range.Start < start)
                ranges.Add(range with { End = start });
            if (range.End > end)
                ranges.Add(range with { Start = end });
        }

        if (mode is { } newMode)
            ranges.Add(new LockedRange(owner, start, end, newMode));
    }

    private static long GetEnd(long offset, long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        return length > long.MaxValue - offset ? long.MaxValue : offset + length;
    }

    private readonly record struct LockedRange(
        SafeFileHandle Owner,
        long Start,
        long End,
        SqliteWalByteRangeLockMode Mode)
    {
        internal bool Overlaps(long start, long end) => Start < end && start < End;
    }
}
