using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using FastVRecorder.Core.Files;
using FastVRecorder.Core.Recovery;
using Xunit;

namespace FastVRecorder.Integration.Tests;

/// <summary>
/// Receipt ownership: a beside-the-audio receipt name is reserved with the recording name, and an
/// existing pathname is only ever updated when it provably describes the same transaction. Foreign
/// documents, other transactions' receipts, damaged bytes and links keep every byte they hold.
/// </summary>
public sealed class ReceiptOwnershipTests : TempDirectoryTest
{
    private string SidecarPath(string name = "rec") => Path.Combine(Root, name + ".wav" + FileNamer.MetaSuffix);

    private string PartPath(string name = "rec") => Path.Combine(Root, name + ".wav.part");

    private RecoveryMetadata Owned(string partPath, string recordingId = "session-a") => new()
    {
        RecordingId = recordingId,
        BaseName = Path.GetFileNameWithoutExtension(partPath),
        PartPath = partPath,
        IntendedOutputPath = partPath.Replace(".part", string.Empty, StringComparison.OrdinalIgnoreCase),
        State = JournalStates.Committing,
        FinalPath = partPath.Replace(".part", ".wav", StringComparison.OrdinalIgnoreCase),
        Revision = 2,
    };

    private static string Json(object value) => JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true });

    [Fact]
    public void UnrelatedCanonicalDocument_IsNeverReplaced()
    {
        var path = SidecarPath();
        var userBytes = Encoding.UTF8.GetBytes("quarterly numbers, do not touch\n");
        File.WriteAllBytes(path, userBytes);

        var probe = RecoverySidecar.Probe(path, expected: null);
        Assert.Equal(ReceiptOwnership.Malformed, probe.Ownership);

        Assert.False(RecoverySidecar.TryWrite(path, Owned(PartPath()), out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Equal(userBytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void UnrelatedBackupDocument_IsPreservedByAnUpdate()
    {
        var path = SidecarPath();
        var backup = path + ".bak";
        var userBytes = Encoding.UTF8.GetBytes("family photos index\n");
        File.WriteAllBytes(backup, userBytes);

        var metadata = Owned(PartPath());
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out var error), error);

        metadata.Revision = 3;
        metadata.State = JournalStates.Published;
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out error), error);

        // The owned primary moved forward, and the unrelated backup was left byte-for-byte intact.
        Assert.Equal(userBytes, File.ReadAllBytes(backup));
        var reread = RecoverySidecar.TryRead(path, out _);
        Assert.Equal(JournalStates.Published, reread!.State);
    }

    [Fact]
    public void ForeignValidReceipt_IsRefusedAndPreserved()
    {
        var path = SidecarPath();
        var foreign = Owned(PartPath("someone-elses"), "another-session");
        File.WriteAllText(path, Json(foreign));
        var original = File.ReadAllBytes(path);

        var probe = RecoverySidecar.Probe(path, Owned(PartPath()));
        Assert.Equal(ReceiptOwnership.Conflicting, probe.Ownership);

        Assert.False(RecoverySidecar.TryWrite(path, Owned(PartPath()), out var error));
        Assert.Contains("different recording transaction", error);
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void MalformedReceiptWithValuableBytes_IsPreserved()
    {
        var path = SidecarPath();
        var bytes = Encoding.UTF8.GetBytes("{ \"note\": \"not a receipt, but mine\" ");
        File.WriteAllBytes(path, bytes);

        Assert.False(RecoverySidecar.TryWrite(path, Owned(PartPath()), out _));
        Assert.Equal(bytes, File.ReadAllBytes(path));

        // Retirement is equally strict: a document that cannot prove ownership is never deleted.
        Assert.False(RecoverySidecar.TryDeleteByTransaction(path, "session-a", PartPath(), out _));
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void OwnedReceiptUpdate_KeepsThePreviousGenerationInTheBackup()
    {
        var path = SidecarPath();
        var metadata = Owned(PartPath());
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out var error), error);

        metadata.Revision = 7;
        metadata.State = JournalStates.Published;
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out error), error);

        var backup = RecoverySidecar.TryRead(path + ".bak", out var backupError);
        Assert.Null(backupError);
        Assert.NotNull(backup);
        Assert.Equal(JournalStates.Committing, backup!.State);
        Assert.Equal(2, backup.Revision);
        Assert.Equal(JournalStates.Published, RecoverySidecar.TryRead(path, out _)!.State);
    }

    [Fact]
    public void ReplacementBetweenClassificationAndMutation_IsPreserved()
    {
        var path = SidecarPath();
        var metadata = Owned(PartPath());
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out var error), error);

        var replacementBytes = Encoding.UTF8.GetBytes("replaced while the sidecar was being updated\n");
        RecoverySidecar.BeforeMutationHook = replacedPath =>
        {
            Assert.Equal(path, replacedPath);
            File.Delete(path);
            File.WriteAllBytes(path, replacementBytes);
        };

        try
        {
            metadata.Revision = 5;
            var written = RecoverySidecar.TryWrite(path, metadata, out error);
            Assert.False(written);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }
        finally
        {
            RecoverySidecar.BeforeMutationHook = null;
        }

        Assert.Equal(replacementBytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void CompetingReceipt_DoesNotInheritOwnershipFromThePathname()
    {
        var path = SidecarPath();
        var first = Owned(PartPath(), "session-a");
        var second = Owned(PartPath(), "session-b");

        Assert.True(RecoverySidecar.TryWrite(path, first, out var error), error);

        // Another coordinator working on the same name must not adopt the receipt.
        Assert.False(RecoverySidecar.TryWrite(path, second, out error));
        Assert.Contains("different recording transaction", error);

        var still = RecoverySidecar.Probe(path, first);
        Assert.Equal(ReceiptOwnership.Owned, still.Ownership);
        Assert.Equal("session-a", still.Metadata!.RecordingId);
    }

    [Fact]
    public void DamagedPrimary_FallsBackToThePreviousGeneration()
    {
        var path = SidecarPath();
        var metadata = Owned(PartPath());
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out var error), error);
        metadata.Revision = 4;
        metadata.State = JournalStates.Published;
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out error), error);

        File.WriteAllText(path, "torn generation {");

        var latest = RecoverySidecar.TryReadLatest(path, out var readError, out var fromBackup);
        Assert.NotNull(latest);
        Assert.True(fromBackup);
        Assert.Equal(JournalStates.Committing, latest!.State);
        Assert.False(string.IsNullOrWhiteSpace(readError));
        // The torn primary is evidence, not garbage: it is still on disk.
        Assert.Equal("torn generation {", File.ReadAllText(path));
    }

    [Fact]
    public void RecreatedCanonicalSidecar_KeepsTheReservedNameFree()
    {
        // The reservation contract: the app never picks a name whose canonical receipt (or its
        // backup) already exists, so a foreign document can never be replaced at creation time.
        var namer = new FileNamer(new InMemoryCounterStore(), () => new DateTime(2026, 1, 2, 3, 4, 5));
        var stem = "2026-01-02_03-04-05";
        File.WriteAllText(Path.Combine(Root, stem + ".wav" + FileNamer.MetaSuffix), "occupied");

        var target = namer.Reserve(Root, NamingOptions.Default);
        using (target)
        {
            Assert.NotEqual(stem, target.BaseName);
            // The reserved receipt is this transaction's empty claim, not the occupied document.
            Assert.Equal(0, target.ReceiptStream!.Length);
            Assert.Equal(stem + "_001", target.BaseName);
        }

        Assert.Equal("occupied", File.ReadAllText(Path.Combine(Root, stem + ".wav" + FileNamer.MetaSuffix)));
    }

    [Fact]
    public void ReservedName_AlsoAvoidsAnExistingReceiptBackup()
    {
        var namer = new FileNamer(new InMemoryCounterStore(), () => new DateTime(2026, 1, 2, 3, 4, 5));
        var stem = "2026-01-02_03-04-05";
        File.WriteAllText(Path.Combine(Root, stem + ".wav" + FileNamer.MetaSuffix + ".bak"), "occupied backup");

        using var target = namer.Reserve(Root, NamingOptions.Default);
        Assert.Equal(stem + "_001", target.BaseName);
        Assert.Equal("occupied backup", File.ReadAllText(Path.Combine(Root, stem + ".wav" + FileNamer.MetaSuffix + ".bak")));
    }

    [Fact]
    public void Reserve_CreatesBothThePartAndTheReceipt()
    {
        var namer = new FileNamer(new InMemoryCounterStore(), () => new DateTime(2026, 1, 2, 3, 4, 5));
        using var target = namer.Reserve(Root, NamingOptions.Default);

        Assert.True(File.Exists(target.PartPath));
        Assert.True(File.Exists(target.MetaPath));
        Assert.NotNull(target.PartIdentity);
        Assert.NotNull(target.ReceiptIdentity);

        // Both names belong to the caller now, so an unrelated document can never appear there.
        Assert.ThrowsAny<IOException>(() => new FileStream(target.MetaPath, FileMode.CreateNew, FileAccess.Write, FileShare.None));
    }

    [Fact]
    public void RetirementRemovesOnlyTheOwnedGeneration()
    {
        var path = SidecarPath();
        var metadata = Owned(PartPath());
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out _));
        metadata.Revision = 3;
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out _));

        Assert.True(RecoverySidecar.TryDelete(path, metadata, out var error), error);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".bak"));
    }

    [Fact]
    public void RetirementRefusesAReceiptForAnotherTransaction()
    {
        var path = SidecarPath();
        var foreign = Owned(PartPath("other"), "other-session");
        File.WriteAllText(path, Json(foreign));
        var bytes = File.ReadAllBytes(path);

        Assert.False(RecoverySidecar.TryDeleteByTransaction(path, "session-a", PartPath(), out _));
        Assert.Equal(bytes, File.ReadAllBytes(path));

        Assert.True(RecoverySidecar.TryDeleteByTransaction(path, "other-session", PartPath("other"), out _));
        Assert.False(File.Exists(path));
    }

    // ---------------------------------------------------------- backup ownership

    private static RecoveryMetadata Receipt(string partPath, string recordingId, long revision) => new()
    {
        RecordingId = recordingId,
        BaseName = Path.GetFileNameWithoutExtension(partPath),
        PartPath = partPath,
        IntendedOutputPath = partPath.Replace(".part", string.Empty, StringComparison.OrdinalIgnoreCase),
        State = JournalStates.Committing,
        FinalPath = partPath.Replace(".part", ".wav", StringComparison.OrdinalIgnoreCase),
        Revision = revision,
    };

    private void WriteOwnedPrimary(string path, RecoveryMetadata metadata)
    {
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out var error), error);
    }

    [Fact]
    public void ForeignValidBackup_IsPreservedWhenThePrimaryAdvances()
    {
        var path = SidecarPath();
        var backup = path + ".bak";
        WriteOwnedPrimary(path, Owned(PartPath()));

        var foreign = Receipt(PartPath("other"), "other-session", revision: 9);
        var foreignBytes = Encoding.UTF8.GetBytes(Json(foreign));
        File.WriteAllBytes(backup, foreignBytes);

        var metadata = Owned(PartPath());
        metadata.Revision = 3;
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out var error, out var warning), error);

        // The foreign backup is another transaction's durable receipt: byte-for-byte untouched.
        Assert.Equal(foreignBytes, File.ReadAllBytes(backup));
        Assert.False(string.IsNullOrWhiteSpace(warning));
        Assert.Contains("preserved", warning);
    }

    [Fact]
    public void BackupWithMatchingIdButDifferentPartPath_IsPreserved()
    {
        var path = SidecarPath();
        var backup = path + ".bak";
        WriteOwnedPrimary(path, Owned(PartPath()));

        var sameIdDifferentPart = Owned(PartPath("different-part"));
        var bytes = Encoding.UTF8.GetBytes(Json(sameIdDifferentPart));
        File.WriteAllBytes(backup, bytes);

        var metadata = Owned(PartPath());
        metadata.Revision = 4;
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out var error, out var warning), error);

        Assert.Equal(bytes, File.ReadAllBytes(backup));
        Assert.False(string.IsNullOrWhiteSpace(warning));
    }

    [Fact]
    public void BackupReplacedBetweenClassificationAndMutation_IsPreserved()
    {
        var path = SidecarPath();
        var backup = path + ".bak";
        var metadata = Owned(PartPath());
        WriteOwnedPrimary(path, metadata);
        metadata.Revision = 3;
        WriteOwnedPrimary(path, metadata); // creates an owned backup generation

        var replacementBytes = Encoding.UTF8.GetBytes("replacement that appeared in the mutation window\n");
        RecoverySidecar.BeforeMutationHook = mutated =>
        {
            if (!string.Equals(mutated, backup, StringComparison.OrdinalIgnoreCase)) return;
            File.Delete(backup);
            File.WriteAllBytes(backup, replacementBytes);
        };

        try
        {
            metadata.Revision = 4;
            Assert.True(RecoverySidecar.TryWrite(path, metadata, out var error, out var warning), error);
            Assert.False(string.IsNullOrWhiteSpace(warning));
        }
        finally
        {
            RecoverySidecar.BeforeMutationHook = null;
        }

        Assert.Equal(replacementBytes, File.ReadAllBytes(backup));
        // The primary still advanced: the replacement only occupies the backup slot.
        Assert.Equal(4, RecoverySidecar.TryRead(path, out _)!.Revision);
    }

    [Fact]
    public void MultiplyLinkedBackup_IsPreserved()
    {
        var path = SidecarPath();
        var backup = path + ".bak";
        var metadata = Owned(PartPath());
        WriteOwnedPrimary(path, metadata);
        metadata.Revision = 3;
        WriteOwnedPrimary(path, metadata);

        var before = File.ReadAllBytes(backup);
        var link = Path.Combine(Root, "backup-hard-link");
        Assert.True(CreateHardLink(link, backup, IntPtr.Zero));

        metadata.Revision = 4;
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out var error, out var warning), error);

        Assert.False(string.IsNullOrWhiteSpace(warning));
        Assert.Equal(before, File.ReadAllBytes(backup));
        Assert.Equal(before, File.ReadAllBytes(link));
    }

    [Fact]
    public void ReparsePointBackup_IsPreserved()
    {
        var path = SidecarPath();
        var backup = path + ".bak";
        WriteOwnedPrimary(path, Owned(PartPath()));

        var target = Path.Combine(Root, "unrelated-target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "keep");
        Directory.CreateSymbolicLink(backup, target);

        var metadata = Owned(PartPath());
        metadata.Revision = 5;
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out var error, out var warning), error);

        Assert.False(string.IsNullOrWhiteSpace(warning));
        Assert.True(Directory.Exists(backup));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "keep.txt")));
    }

    [Fact]
    public void LockedBackup_PrimaryStillAdvancesAndReportsTheLostGeneration()
    {
        var path = SidecarPath();
        var backup = path + ".bak";
        var metadata = Owned(PartPath());
        WriteOwnedPrimary(path, metadata);
        metadata.Revision = 3;
        WriteOwnedPrimary(path, metadata);
        var before = File.ReadAllBytes(backup);

        using (new FileStream(backup, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            metadata.Revision = 4;
            Assert.True(RecoverySidecar.TryWrite(path, metadata, out var error, out var warning), error);
            Assert.False(string.IsNullOrWhiteSpace(warning));
        }

        Assert.Equal(before, File.ReadAllBytes(backup));
        Assert.Equal(4, RecoverySidecar.TryRead(path, out _)!.Revision);
    }

    [Fact]
    public void NewerBackupGeneration_IsNotDowngradedByAnOlderPrimary()
    {
        var path = SidecarPath();
        var backup = path + ".bak";
        var metadata = Owned(PartPath());
        WriteOwnedPrimary(path, metadata);
        metadata.Revision = 3;
        WriteOwnedPrimary(path, metadata); // backup now holds revision 2

        // A peer advanced the backup (or the primary was rolled back): the backup is the last
        // durable generation and must keep its newer revision.
        var newer = Owned(PartPath());
        newer.Revision = 10;
        File.WriteAllText(backup, Json(newer));

        metadata.Revision = 4;
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out var error, out var warning), error);

        Assert.False(string.IsNullOrWhiteSpace(warning));
        Assert.Equal(10, RecoverySidecar.TryRead(backup, out _)!.Revision);
    }

    [Fact]
    public void BackupAdvancedInsideTheMutationWindow_IsNotDowngraded()
    {
        var path = SidecarPath();
        var backup = path + ".bak";
        var metadata = Owned(PartPath());
        WriteOwnedPrimary(path, metadata); // primary revision 2
        metadata.Revision = 3;
        WriteOwnedPrimary(path, metadata); // backup now holds revision 2

        // A same-transaction writer advances the backup inside the window after the initial
        // probe classified it as older than the primary that is about to be replaced.
        var newer = Owned(PartPath());
        newer.Revision = 9;
        newer.State = JournalStates.Published;
        var newerBytes = Encoding.UTF8.GetBytes(Json(newer));
        RecoverySidecar.BeforeMutationHook = mutated =>
        {
            if (!string.Equals(mutated, backup, StringComparison.OrdinalIgnoreCase)) return;
            File.WriteAllBytes(backup, newerBytes);
        };

        try
        {
            metadata.Revision = 4;
            Assert.True(RecoverySidecar.TryWrite(path, metadata, out var error, out var warning), error);
            Assert.False(string.IsNullOrWhiteSpace(warning));
            Assert.Contains("newer", warning);
        }
        finally
        {
            RecoverySidecar.BeforeMutationHook = null;
        }

        // The newer durable generation keeps every byte; the primary still advances.
        Assert.Equal(newerBytes, File.ReadAllBytes(backup));
        Assert.Equal(9, RecoverySidecar.TryRead(backup, out _)!.Revision);
        Assert.Equal(4, RecoverySidecar.TryRead(path, out _)!.Revision);
    }

    [Fact]
    public void DivergentBackupAtTheSameRevision_IsPreserved()
    {
        var path = SidecarPath();
        var backup = path + ".bak";
        var metadata = Owned(PartPath());
        WriteOwnedPrimary(path, metadata);
        metadata.Revision = 3;
        WriteOwnedPrimary(path, metadata);

        // The backup already holds the same revision with different bytes: neither generation can
        // be ordered, so the ambiguous bytes are kept and the primary still advances.
        var divergent = Owned(PartPath());
        divergent.Revision = 3;
        divergent.State = JournalStates.Published;
        var divergentBytes = Encoding.UTF8.GetBytes(Json(divergent));
        File.WriteAllBytes(backup, divergentBytes);

        metadata.Revision = 4;
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out var error, out var warning), error);

        Assert.False(string.IsNullOrWhiteSpace(warning));
        Assert.Contains("same revision", warning);
        Assert.Equal(divergentBytes, File.ReadAllBytes(backup));
        Assert.Equal(4, RecoverySidecar.TryRead(path, out _)!.Revision);
    }

    [Fact]
    public void StalePrimaryRevision_IsRefusedAndTheNewerGenerationIsPreserved()
    {
        var path = SidecarPath();
        var metadata = Owned(PartPath());
        WriteOwnedPrimary(path, metadata); // revision 2
        metadata.Revision = 5;
        metadata.State = JournalStates.Published;
        WriteOwnedPrimary(path, metadata); // revision 5 is durable

        // A caller that read the receipt before the newer write submits its stale object.
        var stale = Owned(PartPath());
        stale.State = JournalStates.Published;
        Assert.False(RecoverySidecar.TryWrite(path, stale, out var error));
        Assert.Contains("newer generation", error);

        var kept = RecoverySidecar.TryRead(path, out _)!;
        Assert.Equal(5, kept.Revision);
        Assert.Equal(JournalStates.Published, kept.State);
    }

    [Fact]
    public void FullySafeBackupUpdate_ReportsNoWarning()
    {
        var path = SidecarPath();
        var metadata = Owned(PartPath());
        WriteOwnedPrimary(path, metadata);

        metadata.Revision = 3;
        Assert.True(RecoverySidecar.TryWrite(path, metadata, out var error, out var warning), error);

        Assert.Null(warning);
        Assert.Equal(2, RecoverySidecar.TryRead(path + ".bak", out _)!.Revision);
    }

    [Fact]
    public void ForeignBackup_IsNotRetiredDuringCleanup()
    {
        var path = SidecarPath();
        var backup = path + ".bak";
        var metadata = Owned(PartPath());
        WriteOwnedPrimary(path, metadata);

        var foreign = Receipt(PartPath("other"), "other-session", revision: 2);
        var foreignBytes = Encoding.UTF8.GetBytes(Json(foreign));
        File.WriteAllBytes(backup, foreignBytes);

        Assert.False(RecoverySidecar.TryDelete(path, metadata, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.False(File.Exists(path));
        Assert.Equal(foreignBytes, File.ReadAllBytes(backup));
    }

    [Fact]
    public void InterruptedPrimaryUpdate_DoesNotTouchAnUnavailableBackup()
    {
        var path = SidecarPath();
        var backup = path + ".bak";
        var metadata = Owned(PartPath());
        WriteOwnedPrimary(path, metadata);
        metadata.Revision = 3;
        WriteOwnedPrimary(path, metadata);
        var backupBefore = File.ReadAllBytes(backup);
        var primaryBefore = File.ReadAllBytes(path);

        // Make the primary refuse the mutation after it was classified as owned: the update stops
        // before any backup or primary byte is written.
        RecoverySidecar.BeforeMutationHook = mutated =>
        {
            if (string.Equals(mutated, path, StringComparison.OrdinalIgnoreCase))
            {
                File.SetAttributes(path, FileAttributes.ReadOnly);
            }
        };

        try
        {
            metadata.Revision = 4;
            Assert.False(RecoverySidecar.TryWrite(path, metadata, out var error));
            Assert.False(string.IsNullOrWhiteSpace(error));
        }
        finally
        {
            RecoverySidecar.BeforeMutationHook = null;
            File.SetAttributes(path, FileAttributes.Normal);
        }

        Assert.Equal(backupBefore, File.ReadAllBytes(backup));
        Assert.Equal(primaryBefore, File.ReadAllBytes(path));
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string linkPath, string sourcePath, IntPtr securityAttributes);
}
