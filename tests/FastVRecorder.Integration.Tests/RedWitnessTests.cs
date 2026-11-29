using System.Text;
using System.Text.Json;
using FastVRecorder.Core.Files;
using FastVRecorder.Core.Recovery;
using Xunit;

namespace FastVRecorder.Integration.Tests;

/// <summary>
/// Minimal RED witnesses written against the pre-existing public API only. On the pre-fix tree
/// they must fail: the behaviours they demand did not exist.
/// </summary>
public sealed class RedWitnessTests : TempDirectoryTest
{
    [Fact]
    public void ReserveDoesNotPickANameWhoseCanonicalReceiptIsOccupied()
    {
        var namer = new FileNamer(new InMemoryCounterStore(), () => new DateTime(2026, 1, 2, 3, 4, 5));
        var stem = "2026-01-02_03-04-05";
        var occupied = Path.Combine(Root, stem + ".wav" + FileNamer.MetaSuffix);
        File.WriteAllText(occupied, "user bytes");

        using var target = namer.Reserve(Root, NamingOptions.Default);
        Assert.NotEqual(stem, target.BaseName);
        Assert.Equal("user bytes", File.ReadAllText(occupied));
    }

    [Fact]
    public void ReserveCreatesTheCanonicalReceiptSoItsNameIsOwned()
    {
        var namer = new FileNamer(new InMemoryCounterStore(), () => new DateTime(2026, 1, 2, 3, 4, 5));
        using var target = namer.Reserve(Root, NamingOptions.Default);
        Assert.True(File.Exists(target.MetaPath));
    }

    [Fact]
    public void SidecarWriteNeverReplacesAnUnrelatedDocument()
    {
        var path = Path.Combine(Root, "rec.wav" + FileNamer.MetaSuffix);
        var userBytes = Encoding.UTF8.GetBytes("quarterly numbers, do not touch\n");
        File.WriteAllBytes(path, userBytes);

        var metadata = new RecoveryMetadata
        {
            RecordingId = "session-a",
            BaseName = "rec",
            PartPath = Path.Combine(Root, "rec.wav.part"),
            State = JournalStates.Committing,
        };

        var written = RecoverySidecar.TryWrite(path, metadata, out _);
        Assert.False(written);
        Assert.Equal(userBytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void SidecarWriteRefusesAnotherTransactionsReceipt()
    {
        var path = Path.Combine(Root, "rec.wav" + FileNamer.MetaSuffix);
        var foreign = new RecoveryMetadata
        {
            RecordingId = "someone-else",
            BaseName = "rec",
            PartPath = Path.Combine(Root, "rec.wav.part"),
        };
        File.WriteAllText(path, JsonSerializer.Serialize(foreign));
        var original = File.ReadAllBytes(path);

        var mine = new RecoveryMetadata
        {
            RecordingId = "session-a",
            BaseName = "rec",
            PartPath = Path.Combine(Root, "rec.wav.part"),
        };

        Assert.False(RecoverySidecar.TryWrite(path, mine, out _));
        Assert.Equal(original, File.ReadAllBytes(path));
    }
}
