using AwesomeAssertions;
using Ahtola.Core.Storage;
using Microsoft.Win32.SafeHandles;

namespace Ahtola.Tests;

/// <summary>
/// The WASI (NetWasm) lock and shared-memory stand-ins. They only switch on under
/// <see cref="OperatingSystem.IsWasi"/>, but their semantics are plain managed code, so they are
/// exercised directly here; <c>samples/NetWasmConsumer</c> runs them inside a real NetWasm component.
/// </summary>
public sealed class ProcessLocalByteRangeLocksTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ahtola-process-local-locks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Test]
    public void IsActiveOnlyOnWasi()
        => ProcessLocalByteRangeLocks.IsActive.Should().Be(OperatingSystem.IsWasi());

    [Test]
    public void SharedLocksCoexistAndExcludeExclusive()
    {
        var path = CreateCarrier();
        using var first = OpenRegistered(path);
        using var second = OpenRegistered(path);

        TryLock(first, 10, 5, SqliteWalByteRangeLockMode.Shared).Should().BeTrue();
        TryLock(second, 12, 1, SqliteWalByteRangeLockMode.Shared).Should().BeTrue();
        TryLock(second, 14, 4, SqliteWalByteRangeLockMode.Exclusive).Should().BeFalse();
        ProcessLocalByteRangeLocks.HasConflictingExclusiveLock(second, 10, 1).Should().BeTrue();
        ProcessLocalByteRangeLocks.HasConflictingExclusiveLock(second, 15, 10).Should().BeFalse();
    }

    [Test]
    public void ExclusiveLockExcludesEveryOtherHandleButNotItsOwner()
    {
        var path = CreateCarrier();
        using var owner = OpenRegistered(path);
        using var other = OpenRegistered(path);

        TryLock(owner, 0, 100, SqliteWalByteRangeLockMode.Exclusive).Should().BeTrue();
        TryLock(other, 99, 1, SqliteWalByteRangeLockMode.Shared).Should().BeFalse();
        TryLock(other, 100, 1, SqliteWalByteRangeLockMode.Exclusive).Should().BeTrue();

        // Re-locking a range the handle already holds converts it, as F_OFD_SETLK does.
        TryLock(owner, 0, 100, SqliteWalByteRangeLockMode.Shared).Should().BeTrue();
        TryLock(other, 50, 1, SqliteWalByteRangeLockMode.Shared).Should().BeTrue();
        TryLock(other, 50, 1, SqliteWalByteRangeLockMode.Exclusive).Should().BeFalse();
    }

    [Test]
    public void UnlockSplitsRangesAndOnlyReleasesTheRequestedBytes()
    {
        var path = CreateCarrier();
        using var owner = OpenRegistered(path);
        using var other = OpenRegistered(path);

        TryLock(owner, 0, 30, SqliteWalByteRangeLockMode.Exclusive).Should().BeTrue();
        ProcessLocalByteRangeLocks.Unlock(owner, 10, 10);

        TryLock(other, 10, 10, SqliteWalByteRangeLockMode.Exclusive).Should().BeTrue();
        TryLock(other, 9, 1, SqliteWalByteRangeLockMode.Shared).Should().BeFalse();
        TryLock(other, 20, 1, SqliteWalByteRangeLockMode.Shared).Should().BeFalse();
    }

    [Test]
    public void ClosingOrReleasingAHandleDropsItsLocks()
    {
        var path = CreateCarrier();
        var closed = OpenRegistered(path);
        var released = OpenRegistered(path);
        using var other = OpenRegistered(path);

        TryLock(closed, 0, 1, SqliteWalByteRangeLockMode.Exclusive).Should().BeTrue();
        TryLock(released, 1, 1, SqliteWalByteRangeLockMode.Exclusive).Should().BeTrue();

        closed.Dispose();
        ProcessLocalByteRangeLocks.Release(released);
        released.Dispose();

        TryLock(other, 0, 2, SqliteWalByteRangeLockMode.Exclusive).Should().BeTrue();
    }

    [Test]
    public void DifferentFilesDoNotConflict()
    {
        using var first = OpenRegistered(CreateCarrier());
        using var second = OpenRegistered(CreateCarrier());

        TryLock(first, 0, 10, SqliteWalByteRangeLockMode.Exclusive).Should().BeTrue();
        TryLock(second, 0, 10, SqliteWalByteRangeLockMode.Exclusive).Should().BeTrue();
    }

    [Test]
    public void UnregisteredHandlesFailClosed()
    {
        using var handle = File.OpenHandle(CreateCarrier(), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

        var act = () => TryLock(handle, 0, 1, SqliteWalByteRangeLockMode.Shared);

        act.Should().Throw<PlatformNotSupportedException>();
    }

    [Test]
    public void FileIdentityIsStablePerCanonicalPathAndAgreesWithRegisteredHandles()
    {
        var path = CreateCarrier();
        var otherPath = CreateCarrier();
        using var handle = OpenRegistered(path);

        var identity = ProcessLocalByteRangeLocks.GetFileIdentity(path);

        ProcessLocalByteRangeLocks.GetFileIdentity(Path.Combine(_directory, ".", Path.GetFileName(path)))
            .Should().Be(identity);
        ProcessLocalByteRangeLocks.GetFileIdentity(handle).Should().Be(identity);
        ProcessLocalByteRangeLocks.GetFileIdentity(otherPath).Should().NotBe(identity);
    }

    [Test]
    public void SharedMemoryRegionIsSharedBetweenMappingsAndDroppedAfterTheLast()
    {
        var path = Path.Combine(_directory, "probe.db-shm");

        using (var writer = ProcessLocalSqliteWalSharedMemory.Open(path, FileOpenMode.OpenOrCreate, readOnly: false))
        using (var reader = ProcessLocalSqliteWalSharedMemory.Open(path, FileOpenMode.OpenExisting, readOnly: true))
        {
            File.Exists(path).Should().BeTrue("the -shm file stays the lock carrier");
            writer.Write(8, [1, 2, 3]);
            reader.Length.Should().Be(11);
            var buffer = new byte[3];
            reader.Read(8, buffer);
            buffer.Should().Equal(1, 2, 3);

            var write = () => reader.Write(0, [9]);
            write.Should().Throw<InvalidOperationException>();
            ((ISqliteWalSharedMemoryCarrierIdentity)writer).CarrierIdentity
                .Should().Be(ProcessLocalByteRangeLocks.GetFileIdentity(path));
        }

        using var reopened = ProcessLocalSqliteWalSharedMemory.Open(path, FileOpenMode.OpenExisting, readOnly: false);
        reopened.Length.Should().Be(0, "an index whose last mapping closed is rebuilt from the WAL");
    }

    [Test]
    public void SharedMemoryHonoursOpenModes()
    {
        var missing = Path.Combine(_directory, "missing.db-shm");

        var openExisting = () => ProcessLocalSqliteWalSharedMemory.Open(missing, FileOpenMode.OpenExisting, readOnly: false);
        var readOnlyCreate = () => ProcessLocalSqliteWalSharedMemory.Open(missing, FileOpenMode.CreateNew, readOnly: true);

        openExisting.Should().Throw<FileNotFoundException>();
        readOnlyCreate.Should().Throw<ArgumentException>();
        File.Exists(missing).Should().BeFalse();
    }

    private static bool TryLock(SafeFileHandle handle, long offset, long length, SqliteWalByteRangeLockMode mode)
        => ProcessLocalByteRangeLocks.TryLock(handle, offset, length, mode, out _);

    private string CreateCarrier()
    {
        var path = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".lock");
        File.WriteAllBytes(path, []);
        return path;
    }

    private static SafeFileHandle OpenRegistered(string path)
    {
        var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        ProcessLocalByteRangeLocks.Register(handle, path);
        return handle;
    }
}
