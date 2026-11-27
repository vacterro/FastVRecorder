using FastVRecorder.Core.Files;
using Xunit;

namespace FastVRecorder.Core.Tests;

/// <summary>
/// Successive collision resolution (WAV first, then MP3) composes numeric groups. Generation and
/// recovery validation must share exactly one grammar, otherwise a genuinely committed output
/// becomes unreachable after two collisions.
/// </summary>
public sealed class TransactionNamingContractTests : TempDirectoryTest
{
    [Theory]
    [InlineData("recording", "recording", true)]
    [InlineData("recording", "Recording_001", true)]
    [InlineData("recording", "recording_001_001", true)]
    [InlineData("recording", "recording_001_001_001", true)]
    [InlineData("recording_001", "recording_001_001", true)]
    [InlineData("recording_001_001", "recording_001_001_001", true)]
    [InlineData("recording", "recording2_001", false)]
    [InlineData("recording", "recording_01", false)]
    [InlineData("recording", "recording_001x001", false)]
    [InlineData("recording", "recording__001", false)]
    [InlineData("recording", "recording_001_", false)]
    [InlineData("recording", "other_001", false)]
    public void DerivedStemGrammarIsExactAndComposes(string baseStem, string outputStem, bool expected) =>
        Assert.Equal(expected, FileNamer.IsDerivedRecordingStem(baseStem, outputStem));

    [Fact]
    public void NextFreePathAppendsAGroupAndTheResultStaysDerived()
    {
        var stem = Path.Combine(Root, "recording");
        File.WriteAllText(stem + ".wav", "user file");

        var first = FileNamer.NextFreePath(stem + ".wav");
        Assert.Equal(stem + "_001.wav", first);
        Assert.True(FileNamer.IsDerivedRecordingStem("recording", Path.GetFileNameWithoutExtension(first)));

        File.WriteAllText(first, "user file");
        var second = FileNamer.NextFreePath(first);
        Assert.Equal(stem + "_001_001.wav", second);
        Assert.True(FileNamer.IsDerivedRecordingStem("recording", Path.GetFileNameWithoutExtension(second)));

        var mp3 = Path.ChangeExtension(second, ".mp3");
        File.WriteAllText(mp3, "user file");
        var composed = FileNamer.NextFreePath(mp3);
        Assert.Equal(stem + "_001_001_001.mp3", composed);
        Assert.True(FileNamer.IsDerivedRecordingStem("recording", Path.GetFileNameWithoutExtension(composed)));
    }
}
