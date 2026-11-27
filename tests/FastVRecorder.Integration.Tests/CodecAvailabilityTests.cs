using FastVRecorder.Infrastructure.Audio;
using Xunit;
using Xunit.Abstractions;

namespace FastVRecorder.Integration.Tests;

/// <summary>
/// Media Foundation is a host capability, not a product invariant. Codec-dependent tests return
/// early when it is absent, so the run must record the capability explicitly instead of counting
/// unexecuted assertions as verified behavior. Setting FVR_REQUIRE_MP3=1 turns the capability into
/// a hard requirement for a convergence run.
/// </summary>
public sealed class CodecAvailabilityTests
{
    private readonly ITestOutputHelper _output;

    public CodecAvailabilityTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void Mp3CodecAvailabilityIsRecordedForThisHost()
    {
        var available = Mp3Encoder.IsAvailable;
        _output.WriteLine("Mp3Encoder.IsAvailable=" + available);
        _output.WriteLine("Conditional codec sites: 31 tests return early when Media Foundation is absent.");
        if (string.Equals(Environment.GetEnvironmentVariable("FVR_REQUIRE_MP3"), "1", StringComparison.Ordinal))
        {
            Assert.True(available, "FVR_REQUIRE_MP3=1 requires the Windows Media Foundation MP3 encoder.");
        }
    }
}
