using RingView.Ring.Live;

namespace RingView.Ring.Tests;

/// <summary>
/// The assembler passes on only pictures it can vouch for: a lost packet withholds everything until
/// the next complete keyframe, reports the damage, and asks for a keyframe.
/// </summary>
public sealed class H264FrameAssemblerTests
{
    private readonly H264FrameAssembler _assembler = new();
    private readonly List<byte[]> _frames = [];
    private readonly List<bool> _damage = [];
    private int _keyFrameRequests;
    private ushort _sequence = 100;
    private uint _timestamp = 9000;

    public H264FrameAssemblerTests()
    {
        _assembler.Frame += (unit, _) => _frames.Add(unit);
        _assembler.DamagedChanged += d => _damage.Add(d);
        _assembler.KeyFrameNeeded += () => _keyFrameRequests++;
    }

    // NAL headers: 0x67 SPS, 0x68 PPS, 0x65 IDR slice, 0x41 non-IDR slice.
    private static byte[] Nal(byte header, int size) => [header, .. Enumerable.Repeat((byte)0xAB, size - 1)];

    /// <summary>One frame's packets: small NALs whole, big ones as FU-A fragments of 1000 bytes.</summary>
    private List<(ushort Seq, uint Ts, bool Marker, byte[] Payload)> Frame(params byte[][] nals)
    {
        var packets = new List<(ushort, uint, bool, byte[])>();
        foreach (byte[] nal in nals)
        {
            if (nal.Length <= 1000)
            {
                packets.Add((_sequence++, _timestamp, false, nal));
                continue;
            }
            byte indicator = (byte)((nal[0] & 0xE0) | 28);
            for (int at = 1; at < nal.Length; at += 1000)
            {
                bool start = at == 1, end = at + 1000 >= nal.Length;
                byte header = (byte)((start ? 0x80 : 0) | (end ? 0x40 : 0) | (nal[0] & 0x1F));
                packets.Add((_sequence++, _timestamp, false, [indicator, header, .. nal[at..Math.Min(at + 1000, nal.Length)]]));
            }
        }
        var last = packets[^1];
        packets[^1] = (last.Item1, last.Item2, true, last.Item4);
        _timestamp += 3000;
        return packets;
    }

    private List<(ushort, uint, bool, byte[])> KeyFrame() => Frame(Nal(0x67, 20), Nal(0x68, 4), Nal(0x65, 2500));

    private List<(ushort, uint, bool, byte[])> PFrame() => Frame(Nal(0x41, 1800));

    private void Push(IEnumerable<(ushort Seq, uint Ts, bool Marker, byte[] Payload)> packets)
    {
        foreach (var p in packets)
            _assembler.Push(p.Seq, p.Ts, p.Marker, p.Payload);
    }

    [Fact]
    public void ACleanStreamPassesEveryFrameAsAnnexB()
    {
        Push(KeyFrame());
        Push(PFrame());

        _frames.Should().HaveCount(2);
        _frames[0].Take(5).Should().Equal(0, 0, 0, 1, 0x67);
        _frames[0].Length.Should().Be(4 + 20 + 4 + 4 + 4 + 2500, "three NALs, the IDR rejoined from its fragments");
        _frames[1].Length.Should().Be(4 + 1800);
        _damage.Should().BeEmpty();
        _assembler.FramesWithheld.Should().Be(0);
    }

    [Fact]
    public void FramesBeforeTheFirstKeyFrameAreHeldBackQuietly()
    {
        Push(PFrame());
        Push(KeyFrame());

        _frames.Should().HaveCount(1);
        _damage.Should().BeEmpty("the session simply has not started yet");
    }

    [Fact]
    public void ALostFragmentWithholdsEverythingUntilTheNextCompleteKeyFrame()
    {
        Push(KeyFrame());
        var broken = PFrame();
        broken.RemoveAt(0); // the fragment carrying the slice's start
        Push(broken);
        Push(PFrame()); // complete, but it builds on the broken picture
        _frames.Should().HaveCount(1);
        _damage.Should().Equal(true);
        _keyFrameRequests.Should().BeGreaterThan(0);

        Push(KeyFrame());
        _frames.Should().HaveCount(2, "a complete keyframe makes the picture trustworthy again");
        _damage.Should().Equal(true, false);
        _assembler.FramesWithheld.Should().Be(2);
    }

    [Fact]
    public void ALostMarkerPacketIsCaughtByTheNextFrame()
    {
        Push(KeyFrame());
        var broken = PFrame();
        broken.RemoveAt(broken.Count - 1);
        Push(broken);
        Push(PFrame());

        _damage.Should().Equal(true);
        _frames.Should().HaveCount(1);
    }

    [Fact]
    public void AWholeFrameLostIsCaughtByTheSequenceGap()
    {
        Push(KeyFrame());
        PFrame(); // never arrives
        Push(PFrame());
        _damage.Should().BeEmpty("its first packets might only be late: it waits for the next frame");

        Push(PFrame());
        _damage.Should().Equal(true);
        _frames.Should().HaveCount(1);
    }

    [Fact]
    public void ADamagedKeyFrameDoesNotEndTheDamage()
    {
        Push(KeyFrame());
        PFrame(); // lost
        Push(PFrame());
        var key = KeyFrame();
        key.RemoveAt(4); // a middle IDR fragment
        Push(key);

        _damage.Should().Equal(true);
        _frames.Should().HaveCount(1);
    }

    [Fact]
    public void ReorderedDuplicatedAndLatePacketsAreHandled()
    {
        Push(KeyFrame());
        var frame = PFrame();
        (frame[0], frame[1]) = (frame[1], frame[0]); // swapped within the frame
        frame.Insert(1, frame[0]); // and one arrives twice
        Push(frame);
        Push([frame[0]]); // a straggler after the frame finished
        Push(PFrame());

        _damage.Should().BeEmpty();
        _frames.Should().HaveCount(3);
    }

    [Fact]
    public void SequenceNumbersWrapAround()
    {
        _sequence = 65530;
        Push(KeyFrame());
        Push(PFrame());
        Push(PFrame());

        _damage.Should().BeEmpty();
        _frames.Should().HaveCount(3);
    }

    [Fact]
    public void StapAPacketsAreUnpacked()
    {
        byte[] sps = Nal(0x67, 6), pps = Nal(0x68, 4), idr = Nal(0x65, 50);
        byte[] stap = [0x18, 0, (byte)sps.Length, .. sps, 0, (byte)pps.Length, .. pps];
        _assembler.Push(1, 100, false, stap);
        _assembler.Push(2, 100, true, idr);

        _frames.Should().ContainSingle().Which.Length.Should().Be(4 + 6 + 4 + 4 + 4 + 50);
    }
}
