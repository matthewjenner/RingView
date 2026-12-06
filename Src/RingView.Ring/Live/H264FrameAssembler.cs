namespace RingView.Ring.Live;

/// <summary>
/// Turns a camera's H.264 RTP packets (RFC 6184: single NAL units, STAP-A, FU-A) into Annex-B
/// access units, and refuses to pass on a picture it cannot vouch for.
/// </summary>
/// <remarks>
/// <para>
/// A frame is complete when every sequence number from the one after the previous frame's last
/// packet up to this frame's marker packet arrived, and its fragments join up. H.264 pictures
/// build on earlier ones, so once a frame is incomplete every following frame is damaged too:
/// decoding them is what smeared the picture over a lossy VPN. Instead, from the first incomplete
/// frame on, nothing is passed on until a complete keyframe (IDR) arrives; meanwhile
/// <see cref="DamagedChanged"/> reports the damage (the tile shows an error, never a stale or
/// broken picture) and <see cref="KeyFrameNeeded"/> asks the peer to request a fresh keyframe.
/// </para>
/// <para>
/// Frames before the session's first keyframe are held back silently (Ring opens with SPS, PPS
/// and an IDR). Packets of a frame that was already finished are ignored: none arrived late in any
/// measured session. Not thread-safe: one network thread pushes; counters may be read anywhere.
/// </para>
/// </remarks>
public sealed class H264FrameAssembler
{
    private const int NalIdr = 5;
    private const int NalStapA = 24;
    private const int NalFuA = 28;
    private static readonly byte[] StartCode = [0, 0, 0, 1];

    private readonly List<(ushort Sequence, byte[] Payload)> _packets = [];
    private uint _timestamp;
    private ushort? _expected; // first sequence number of the next frame
    private bool _markerSeen;
    private bool _awaitingFirstKeyFrame = true;
    private bool _damaged;
    private long _withheld;

    /// <summary>A complete access unit (Annex-B) and its RTP timestamp.</summary>
    public event Action<byte[], uint>? Frame;

    /// <summary>True when the picture can no longer be trusted, false once a clean keyframe arrives.</summary>
    public event Action<bool>? DamagedChanged;

    /// <summary>A frame was lost or withheld: ask the camera for a keyframe now.</summary>
    public event Action? KeyFrameNeeded;

    public bool IsDamaged => _damaged;

    /// <summary>Frames not passed on because they, or a frame they depend on, were incomplete.</summary>
    public long FramesWithheld => Interlocked.Read(ref _withheld);

    public void Push(ushort sequence, uint timestamp, bool marker, byte[] payload)
    {
        if (_expected is { } expected && (short)(sequence - expected) < 0)
            return; // belongs to a frame already finished
        if (_packets.Exists(p => p.Sequence == sequence))
            return; // duplicate
        if (_packets.Count > 0 && timestamp != _timestamp)
            Finish(); // the next frame began: whatever is still missing from this one is lost
        _timestamp = timestamp;
        _packets.Add((sequence, payload));
        _markerSeen |= marker;
        // A marker that overtook earlier packets waits for them (or for the next frame).
        if (_markerSeen && Contiguous())
            Finish();
    }

    /// <summary>Sorts the frame's packets; true when nothing is missing from first to last.</summary>
    private bool Contiguous()
    {
        ushort first = _packets[0].Sequence;
        _packets.Sort((a, b) => ((short)(a.Sequence - first)).CompareTo((short)(b.Sequence - first)));
        ushort start = _packets[0].Sequence, end = _packets[^1].Sequence;
        return (_expected is null || _expected == start) && _packets.Count == (ushort)(end - start) + 1;
    }

    private void Finish()
    {
        bool complete = _markerSeen && Contiguous();
        List<byte[]>? nals = complete ? Depacketize(_packets) : null;
        _expected = (ushort)(_packets[^1].Sequence + 1);
        _packets.Clear();
        _markerSeen = false;

        if (nals is null)
        {
            Withhold();
            if (!_damaged)
            {
                _damaged = true;
                DamagedChanged?.Invoke(true);
            }
            return;
        }

        bool keyFrame = nals.Any(n => (n[0] & 0x1F) == NalIdr);
        if (_damaged || _awaitingFirstKeyFrame)
        {
            if (!keyFrame)
            {
                Withhold();
                return;
            }
            _awaitingFirstKeyFrame = false;
            if (_damaged)
            {
                _damaged = false;
                DamagedChanged?.Invoke(false);
            }
        }

        var unit = new byte[nals.Sum(n => n.Length + StartCode.Length)];
        int at = 0;
        foreach (byte[] nal in nals)
        {
            StartCode.CopyTo(unit, at);
            nal.CopyTo(unit, at + StartCode.Length);
            at += nal.Length + StartCode.Length;
        }
        Frame?.Invoke(unit, _timestamp);
    }

    private void Withhold()
    {
        Interlocked.Increment(ref _withheld);
        KeyFrameNeeded?.Invoke();
    }

    /// <summary>The frame's NAL units, or null if a fragment run is broken or a packet type is unknown.</summary>
    private static List<byte[]>? Depacketize(List<(ushort Sequence, byte[] Payload)> packets)
    {
        var nals = new List<byte[]>();
        List<byte>? fragment = null;
        foreach ((_, byte[] payload) in packets)
        {
            if (payload.Length == 0)
                return null;
            int type = payload[0] & 0x1F;
            if (type is >= 1 and <= 23)
            {
                if (fragment is not null)
                    return null; // a fragment run never ended
                nals.Add(payload);
            }
            else if (type == NalStapA)
            {
                if (fragment is not null)
                    return null;
                for (int i = 1; i + 2 <= payload.Length;)
                {
                    int size = (payload[i] << 8) | payload[i + 1];
                    i += 2;
                    if (size == 0 || i + size > payload.Length)
                        return null;
                    nals.Add(payload[i..(i + size)]);
                    i += size;
                }
            }
            else if (type == NalFuA && payload.Length > 2)
            {
                bool startBit = (payload[1] & 0x80) != 0, endBit = (payload[1] & 0x40) != 0;
                if (startBit)
                {
                    if (fragment is not null)
                        return null;
                    fragment = [(byte)((payload[0] & 0xE0) | (payload[1] & 0x1F))];
                }
                else if (fragment is null)
                {
                    return null; // the fragment's start was lost
                }
                fragment.AddRange(payload.AsSpan(2));
                if (endBit)
                {
                    nals.Add([.. fragment]);
                    fragment = null;
                }
            }
            else
            {
                return null;
            }
        }
        return fragment is null && nals.Count > 0 ? nals : null;
    }
}
