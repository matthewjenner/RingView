using RingView.Ring.Live;

namespace RingView.Ring.Tests;

/// <summary>The receive statistics that tell network loss apart from decoder trouble.</summary>
public sealed class RtpVideoStatsTests
{
    private static RtpVideoStatsSnapshot Feed(params (int Seq, int Size)[] packets)
    {
        var stats = new RtpVideoStats();
        foreach ((int seq, int size) in packets)
            stats.Record((ushort)seq, size);
        return stats.Snapshot();
    }

    [Fact]
    public void AnInOrderStreamHasNoLoss()
    {
        RtpVideoStatsSnapshot s = Feed((10, 1388), (11, 1388), (12, 400));
        s.Should().Be(new RtpVideoStatsSnapshot(3, 0, 0, 0, 1388, 2));
        s.LossPercent.Should().Be(0);
    }

    [Fact]
    public void GapsCountAsLost()
    {
        RtpVideoStatsSnapshot s = Feed((10, 100), (13, 100), (14, 100));
        s.Lost.Should().Be(2);
        s.LossPercent.Should().BeApproximately(40, 0.001);
    }

    [Fact]
    public void ALateArrivalIsReorderingNotLoss()
    {
        RtpVideoStatsSnapshot s = Feed((10, 100), (12, 100), (11, 100), (13, 100));
        s.Should().Be(new RtpVideoStatsSnapshot(4, 0, 1, 0, 100, 0));
    }

    [Fact]
    public void ARepeatIsADuplicate()
    {
        Feed((10, 100), (11, 100), (11, 100)).Should().Be(new RtpVideoStatsSnapshot(2, 0, 0, 1, 100, 0));
    }

    [Fact]
    public void TheSequenceWrapIsNotAGap()
    {
        RtpVideoStatsSnapshot s = Feed((65534, 100), (65535, 100), (0, 100), (2, 100));
        s.Packets.Should().Be(4);
        s.Lost.Should().Be(1);
    }

    [Fact]
    public void APathThatDropsFullSizePacketsShowsAsLossWithNoLargePackets()
    {
        // What a too-small MTU looks like: every full-size fragment of a frame vanishes.
        RtpVideoStatsSnapshot s = Feed((1, 30), (2, 4), (3, 687), (8, 852), (9, 66), (11, 300));
        s.LargePackets.Should().Be(0);
        s.Lost.Should().Be(5);
    }
}
