namespace RingView.Ring.Live;

/// <summary>What one live session's video RTP stream looked like on arrival.</summary>
/// <param name="Packets">Video RTP packets received (duplicates excluded).</param>
/// <param name="Lost">Sequence numbers never received (late arrivals are not counted).</param>
/// <param name="Late">Packets that arrived after a later sequence number (reordered).</param>
/// <param name="Duplicates">Packets received twice.</param>
/// <param name="LargestPayload">The largest RTP payload received, in bytes.</param>
/// <param name="LargePackets">Packets with a payload of at least <see cref="RtpVideoStats.LargePayload"/> bytes.</param>
/// <param name="FramesWithheld">Frames not decoded because they, or a frame they built on, were incomplete.</param>
public readonly record struct RtpVideoStatsSnapshot(long Packets, long Lost, long Late, long Duplicates, int LargestPayload, long LargePackets,
    long FramesWithheld = 0)
{
    /// <summary>Lost as a share of the packets that should have arrived, 0-100.</summary>
    public double LossPercent => Packets + Lost == 0 ? 0 : 100.0 * Lost / (Packets + Lost);
}

/// <summary>
/// Counts a video RTP stream's packets, sequence gaps, reordering and sizes: the evidence for
/// telling packet loss (a lossy or too-small-MTU path, such as some VPNs) from a decoder problem.
/// Called from the network thread; <see cref="Snapshot"/> may be called from any thread.
/// </summary>
/// <remarks>
/// Ring sends full-size video packets with ~1388-byte payloads (about 1440 bytes on the wire), so
/// a path whose MTU is smaller drops exactly those: <see cref="LargePackets"/> stays near zero and
/// <see cref="RtpVideoStatsSnapshot.Lost"/> climbs.
/// </remarks>
public sealed class RtpVideoStats
{
    /// <summary>The payload size counted as "large" (a full-size Ring video packet is ~1388).</summary>
    public const int LargePayload = 1300;

    private const int Window = 1024;

    private readonly Lock _gate = new();
    private readonly bool[] _seen = new bool[Window];
    private long _highest = -1; // extended sequence number of the newest packet
    private long _packets, _lost, _late, _duplicates, _large;
    private int _largest;

    public void Record(ushort sequence, int payloadLength)
    {
        lock (_gate)
        {
            if (payloadLength > _largest)
                _largest = payloadLength;
            if (_highest < 0)
            {
                _highest = sequence;
                Mark(_highest, payloadLength);
                return;
            }

            // Distance from the newest packet, allowing for the 16-bit wrap.
            int delta = (short)(sequence - (ushort)_highest);
            long extended = _highest + delta;
            if (delta > 0)
            {
                for (long skipped = _highest + 1; skipped < extended; skipped++)
                    _seen[skipped % Window] = false;
                _lost += delta - 1;
                _highest = extended;
                Mark(extended, payloadLength);
            }
            else if (-delta >= Window || extended < 0)
            {
                // Too old to tell apart; ignore.
            }
            else if (_seen[extended % Window])
            {
                _duplicates++;
            }
            else
            {
                _late++;
                _lost--; // it was counted lost when the gap opened
                Mark(extended, payloadLength);
            }
        }
    }

    public RtpVideoStatsSnapshot Snapshot()
    {
        lock (_gate)
            return new RtpVideoStatsSnapshot(_packets, _lost, _late, _duplicates, _largest, _large);
    }

    private void Mark(long extended, int payloadLength)
    {
        _seen[extended % Window] = true;
        _packets++;
        if (payloadLength >= LargePayload)
            _large++;
    }
}
