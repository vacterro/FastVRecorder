namespace FastVRecorder.Core.Files;

public enum PortableInstanceLeaseState
{
    Acquired,
    AlreadyRunning,
    Unavailable,
}

/// <summary>
/// Cross-session single-instance lease for one portable root. Windows file sharing enforces the
/// exclusion even when two processes run in different Windows sessions (a Local\ mutex does not).
/// The lease file is stable and reusable: a stale file from a crash is reused, and a pre-existing
/// file the application did not create is never deleted, truncated or re-attributed.
/// </summary>
public sealed class PortableInstanceLease : IDisposable
{
    public const string FileName = ".fastvrecorder-instance.lock";

    private readonly LockFileLease _lease;

    private PortableInstanceLease(LockFileLease lease) => _lease = lease;

    public static PortableInstanceLease? TryAcquire(
        string configDirectory,
        out PortableInstanceLeaseState state,
        out string? error)
    {
        var path = Path.Combine(configDirectory, FileName);
        var lease = LockFileLease.TryAcquire(path, out var lockState, out error);
        state = lockState switch
        {
            LockFileLeaseState.Acquired => PortableInstanceLeaseState.Acquired,
            LockFileLeaseState.Held => PortableInstanceLeaseState.AlreadyRunning,
            _ => PortableInstanceLeaseState.Unavailable,
        };
        return lease is null ? null : new PortableInstanceLease(lease);
    }

    public void Dispose() => _lease.Dispose();
}
