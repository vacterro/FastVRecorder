using System.Collections.Concurrent;
using FastVRecorder.Core.Files;
using Xunit;

namespace FastVRecorder.Core.Tests;

public sealed class PortableInstanceLeaseTests : TempDirectoryTest
{
    private string ConfigDir => Path.Combine(Root, "config");

    [Fact]
    public void SecondLeaseIsRefusedUntilTheFirstIsDisposed()
    {
        var first = PortableInstanceLease.TryAcquire(ConfigDir, out var firstState, out _);
        try
        {
            Assert.Equal(PortableInstanceLeaseState.Acquired, firstState);
            Assert.NotNull(first);

            var second = PortableInstanceLease.TryAcquire(ConfigDir, out var secondState, out _);
            Assert.Null(second);
            Assert.Equal(PortableInstanceLeaseState.AlreadyRunning, secondState);
        }
        finally
        {
            first?.Dispose();
        }

        var third = PortableInstanceLease.TryAcquire(ConfigDir, out var thirdState, out _);
        try
        {
            Assert.Equal(PortableInstanceLeaseState.Acquired, thirdState);
            Assert.NotNull(third);
        }
        finally
        {
            third?.Dispose();
        }
    }

    [Fact]
    public void PreExistingUnrelatedFileWithTheLeaseNameIsNotDeleted()
    {
        Directory.CreateDirectory(ConfigDir);
        var path = Path.Combine(ConfigDir, PortableInstanceLease.FileName);
        var userBytes = new byte[] { 1, 2, 3, 4, 5 };
        File.WriteAllBytes(path, userBytes);

        var lease = PortableInstanceLease.TryAcquire(ConfigDir, out var state, out _);
        Assert.Equal(PortableInstanceLeaseState.Acquired, state);
        lease!.Dispose();

        Assert.True(File.Exists(path));
        Assert.Equal(userBytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void PreExistingFileKeepsItsAttributesAndIsNeverHidden()
    {
        Directory.CreateDirectory(ConfigDir);
        var path = Path.Combine(ConfigDir, PortableInstanceLease.FileName);
        File.WriteAllBytes(path, new byte[] { 9, 8, 7 });
        File.SetAttributes(path, FileAttributes.ReadOnly | FileAttributes.Archive);
        try
        {
            var lease = PortableInstanceLease.TryAcquire(ConfigDir, out var state, out var error);
            Assert.Equal(PortableInstanceLeaseState.Acquired, state);
            Assert.Null(error);
            Assert.Equal(FileAttributes.ReadOnly | FileAttributes.Archive, File.GetAttributes(path));
            lease!.Dispose();
            Assert.Equal(FileAttributes.ReadOnly | FileAttributes.Archive, File.GetAttributes(path));
            Assert.True(File.Exists(path));
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [Fact]
    public void DirectoryAtTheLeasePathIsUnavailable()
    {
        Directory.CreateDirectory(ConfigDir);
        Directory.CreateDirectory(Path.Combine(ConfigDir, PortableInstanceLease.FileName));

        var lease = PortableInstanceLease.TryAcquire(ConfigDir, out var state, out var error);

        Assert.Null(lease);
        Assert.Equal(PortableInstanceLeaseState.Unavailable, state);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void ConcurrentAcquisitions_ProduceExactlyOneOwner()
    {
        Directory.CreateDirectory(ConfigDir);
        using var barrier = new Barrier(8);
        var leases = new ConcurrentBag<PortableInstanceLease>();
        var states = new ConcurrentBag<PortableInstanceLeaseState>();

        Parallel.For(0, 8, index =>
        {
            barrier.SignalAndWait();
            var lease = PortableInstanceLease.TryAcquire(ConfigDir, out var state, out _);
            states.Add(state);
            if (lease is not null) leases.Add(lease);
        });

        Assert.Single(leases);
        Assert.Equal(1, states.Count(s => s == PortableInstanceLeaseState.Acquired));
        Assert.Equal(8, states.Count);

        foreach (var lease in leases) lease.Dispose();
        var after = PortableInstanceLease.TryAcquire(ConfigDir, out var afterState, out _);
        Assert.Equal(PortableInstanceLeaseState.Acquired, afterState);
        after!.Dispose();
    }

    [Fact]
    public void RepeatedDisposeIsIdempotentAndLeavesTheStableFile()
    {
        var lease = PortableInstanceLease.TryAcquire(ConfigDir, out var state, out _);
        Assert.Equal(PortableInstanceLeaseState.Acquired, state);

        lease!.Dispose();
        lease.Dispose();
        Parallel.Invoke(lease.Dispose, lease.Dispose);

        var path = Path.Combine(ConfigDir, PortableInstanceLease.FileName);
        Assert.True(File.Exists(path));
        var second = PortableInstanceLease.TryAcquire(ConfigDir, out var secondState, out _);
        Assert.Equal(PortableInstanceLeaseState.Acquired, secondState);
        second!.Dispose();
    }
}
