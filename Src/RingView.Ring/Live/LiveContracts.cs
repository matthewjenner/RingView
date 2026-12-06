using RingView.Core.Streaming;

namespace RingView.Ring.Live;

/// <summary>Ring's signaling WebSocket, as a message pipe.</summary>
public interface ISignalingChannel : IAsyncDisposable
{
    /// <summary>A text message from Ring.</summary>
    event Action<string>? MessageReceived;

    /// <summary>The socket closed (by either side) or failed.</summary>
    event Action? Closed;

    Task ConnectAsync(Uri uri, CancellationToken cancellationToken);

    Task SendAsync(string message, CancellationToken cancellationToken);
}

public enum PeerState
{
    Connecting,
    Connected,
    Failed,
    Closed,
}

/// <summary>The WebRTC side of a live call: one offer, Ring's answer, trickled ICE, media out.</summary>
public interface IRingPeer : IDisposable
{
    /// <summary>A local ICE candidate to send to Ring (<c>candidate:...</c>, m-line index).</summary>
    event Action<string, int>? LocalCandidate;

    event Action<PeerState>? StateChanged;

    /// <summary>A depacketized H.264 access unit (Annex-B) and its RTP timestamp.</summary>
    event Action<byte[], uint>? VideoFrame;

    /// <summary>
    /// True when frames went missing and the picture can no longer be trusted (nothing is decoded
    /// until a complete keyframe); false once one arrives.
    /// </summary>
    event Action<bool>? VideoDamaged;

    /// <summary>An audio RTP payload, its RTP timestamp, and the codec its payload type names.</summary>
    event Action<byte[], uint, AudioCodec>? AudioPayload;

    /// <summary>What the video RTP stream looked like on arrival (loss, reordering, sizes).</summary>
    RtpVideoStatsSnapshot VideoStats { get; }

    Task<string> CreateOfferAsync();

    /// <summary>Applies Ring's answer; false if the peer rejected it.</summary>
    bool AcceptAnswer(string sdp);

    void AddRemoteCandidate(string candidate, int mlineIndex);
}
