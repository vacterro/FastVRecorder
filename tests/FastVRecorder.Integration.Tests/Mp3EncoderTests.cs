using FastVRecorder.Core.Audio;
using FastVRecorder.Core.Diagnostics;
using FastVRecorder.Core.Files;
using FastVRecorder.Infrastructure.Audio;
using FastVRecorder.Infrastructure.Recording;
using NAudio.Wave;
using Xunit;
using Xunit.Abstractions;

namespace FastVRecorder.Integration.Tests;

public sealed class Mp3EncoderTests : TempDirectoryTest
{
    private readonly ITestOutputHelper _output;

    public Mp3EncoderTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void EncodesDecodableMp3AndKeepsTheSourceWav()
    {
        if (!Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var wav = Path.Combine(Root, "source.wav");
        using (var writer = WavStreamWriter.CreateNew(wav, TargetFormat.Standard))
        {
            writer.Write(new byte[TargetFormat.Standard.AverageBytesPerSecond]);
            writer.Complete();
        }

        var mp3 = Path.Combine(Root, "source.mp3");
        Assert.True(Mp3Encoder.TryEncode(wav, mp3, 96, NullLog.Instance, out var error), error);
        Assert.True(new FileInfo(mp3).Length > 512);
        Assert.True(File.Exists(wav));
        using var reader = new MediaFoundationReader(mp3);
        Assert.InRange(reader.TotalTime.TotalSeconds, 0.8, 1.4);
        Assert.Empty(Directory.GetFiles(Root, "*.tmp-*"));
    }

    [Fact]
    public void ExistingDestinationIsNeverOverwritten()
    {
        if (!Mp3Encoder.IsAvailable)
        {
            _output.WriteLine("Mp3Encoder.IsAvailable=false; codec-dependent assertions in this test were not executed.");
            return;
        }

        var wav = Path.Combine(Root, "source.wav");
        using (var writer = WavStreamWriter.CreateNew(wav, TargetFormat.Standard))
        {
            writer.Write(new byte[TargetFormat.Standard.AverageBytesPerSecond / 10]);
            writer.Complete();
        }

        var mp3 = Path.Combine(Root, "taken.mp3");
        File.WriteAllText(mp3, "keep-me");

        Assert.False(Mp3Encoder.TryEncode(wav, mp3, 96, NullLog.Instance, out _));
        Assert.Equal("keep-me", File.ReadAllText(mp3));
        Assert.True(File.Exists(wav));
        Assert.Empty(Directory.GetFiles(Root, "*.tmp-*"));
    }

    [Fact]
    public void InvalidSourceReturnsFalseWithoutLeavingOutput()
    {
        var wav = Path.Combine(Root, "not-a-wav.bin");
        File.WriteAllText(wav, "not audio");
        var mp3 = Path.Combine(Root, "broken.mp3");

        Assert.False(Mp3Encoder.TryEncode(wav, mp3, 96, NullLog.Instance, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.False(File.Exists(mp3));
    }

    // ------------------------------------------- WAVE E: encoder scratch identity

    private static FileIdentity CaptureIdentity(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return OwnedFile.TryGetIdentity(stream.SafeFileHandle)
               ?? throw new InvalidOperationException("The test file identity could not be read.");
    }

    [Fact]
    public void EncoderScratchWithoutAHash_IsDeletedByIdentity()
    {
        var scratch = Path.Combine(Root, "encoder.tmp-no-hash.mp3");
        File.WriteAllBytes(scratch, new byte[] { 1, 2, 3 });
        var identity = CaptureIdentity(scratch);

        Assert.True(RecordingEngine.TryDeleteEncoderTemporary(scratch, encodedSha256: null, identity));
        Assert.False(File.Exists(scratch));
    }

    [Fact]
    public void EncoderScratchWithoutAHash_KeepsAReplacement()
    {
        var scratch = Path.Combine(Root, "encoder.tmp-replaced.mp3");
        File.WriteAllBytes(scratch, new byte[] { 1, 2, 3 });
        var identity = CaptureIdentity(scratch);

        var replacement = new byte[] { 9, 9, 9 };
        File.Delete(scratch);
        File.WriteAllBytes(scratch, replacement);

        Assert.False(RecordingEngine.TryDeleteEncoderTemporary(scratch, encodedSha256: null, identity));
        Assert.Equal(replacement, File.ReadAllBytes(scratch));
    }

    [Fact]
    public void EncoderScratchWithoutAnyIdentity_IsPreserved()
    {
        var scratch = Path.Combine(Root, "encoder.tmp-unproven.mp3");
        File.WriteAllBytes(scratch, new byte[] { 4, 5, 6 });

        Assert.False(RecordingEngine.TryDeleteEncoderTemporary(scratch, encodedSha256: null, identity: null));
        Assert.Equal(new byte[] { 4, 5, 6 }, File.ReadAllBytes(scratch));
    }

    [Fact]
    public void EncoderScratchWithAMismatchedHash_IsPreserved()
    {
        var scratch = Path.Combine(Root, "encoder.tmp-hash.mp3");
        File.WriteAllBytes(scratch, new byte[] { 7, 8, 9 });

        Assert.False(RecordingEngine.TryDeleteEncoderTemporary(scratch, "not-the-identity", identity: null));
        Assert.Equal(new byte[] { 7, 8, 9 }, File.ReadAllBytes(scratch));
    }
}
