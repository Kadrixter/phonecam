using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using PhoneCam.Core;

namespace PhoneCam.Outputs.Rtsp;

internal sealed partial class RtspConnection
{
    private static readonly TimeSpan SenderReportInterval = TimeSpan.FromSeconds(5);
    /// <summary>Po tylu ms bez żadnej aktywności klienta UDP (RTSP ani RTCP) sesja jest zamykana.</summary>
    private const long UdpInactivityTimeoutMs = 90_000;

    private byte[] _sendBuffer = new byte[64 * 1024];

    private void SendLoop()
    {
        string reason = "błąd wysyłania";
        try
        {
            while (Volatile.Read(ref _closed) == 0)
            {
                if (!_queue.TryDequeue(out var unit, 500) || unit == null)
                {
                    if (TimedOut()) { reason = "brak aktywności klienta"; break; }
                    continue;
                }
                if (!_playing) continue;
                var track = Volatile.Read(ref _tracks[unit.Track]);
                if (track == null) continue;
                long sent = track.Tcp ? SendTcp(track, unit) : SendUdp(track, unit);
                _server.CountBytes(sent);
                if (DateTime.UtcNow - track.LastSenderReport >= SenderReportInterval)
                    SendSenderReport(track, unit);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            reason = "połączenie zerwane podczas wysyłania";
        }
        catch (Exception ex)
        {
            Log.Error("RTSP", $"Błąd wysyłania do {Remote}", ex);
            reason = "błąd wewnętrzny wysyłania";
        }
        if (Volatile.Read(ref _closed) == 0) Close(reason);
    }

    private bool TimedOut()
    {
        bool anyUdp = _tracks.Any(t => t is { Tcp: false });
        return anyUdp && Environment.TickCount64 - Volatile.Read(ref _lastActivity) > UdpInactivityTimeoutMs;
    }

    private long SendTcp(TrackState track, RtpMediaUnit unit)
    {
        int total = 0;
        foreach (var c in unit.Chunks) total += 4 + 12 + c.Payload.Length;
        if (_sendBuffer.Length < total) _sendBuffer = new byte[Math.Max(total, _sendBuffer.Length * 2)];
        var buf = _sendBuffer;
        int pos = 0;
        foreach (var c in unit.Chunks)
        {
            int pktLen = 12 + c.Payload.Length;
            buf[pos] = (byte)'$';
            buf[pos + 1] = (byte)track.RtpChannel;
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(pos + 2), (ushort)pktLen);
            WriteRtp(track, unit, c, buf.AsSpan(pos + 4));
            pos += 4 + pktLen;
        }
        lock (_writeLock) _stream.Write(buf, 0, pos);
        return pos;
    }

    private long SendUdp(TrackState track, RtpMediaUnit unit)
    {
        long sent = 0;
        var buf = _sendBuffer;
        foreach (var c in unit.Chunks)
        {
            int pktLen = 12 + c.Payload.Length;
            if (buf.Length < pktLen) buf = _sendBuffer = new byte[pktLen];
            WriteRtp(track, unit, c, buf);
            try { track.RtpSocket!.SendTo(buf, 0, pktLen, SocketFlags.None, track.ClientRtp!); }
            catch (ObjectDisposedException) { return sent; } // ścieżka zamknięta przez TEARDOWN
            sent += pktLen;
        }
        return sent;
    }

    private static void WriteRtp(TrackState track, RtpMediaUnit unit, RtpChunk chunk, Span<byte> dst)
    {
        RtpPacketizer.WriteHeader(dst, track.PayloadType, chunk.Marker, track.NextSequence, unit.RtpTimestamp, track.Ssrc);
        chunk.Payload.CopyTo(dst[12..]);
        track.NextSequence++;
        track.PacketCount++;
        track.OctetCount += (uint)chunk.Payload.Length;
    }

    private void SendSenderReport(TrackState track, RtpMediaUnit unit)
    {
        track.LastSenderReport = DateTime.UtcNow;
        var sr = RtpPacketizer.BuildSenderReport(track.Ssrc, _server.WallClockFor(unit.MediaUs), unit.RtpTimestamp,
            track.PacketCount, track.OctetCount, "phonecam@" + Environment.MachineName);
        if (track.Tcp)
        {
            var frame = new byte[4 + sr.Length];
            frame[0] = (byte)'$';
            frame[1] = (byte)track.RtcpChannel;
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), (ushort)sr.Length);
            sr.CopyTo(frame, 4);
            lock (_writeLock) _stream.Write(frame, 0, frame.Length);
        }
        else
        {
            try { track.RtcpSocket!.SendTo(sr, track.ClientRtcp!); }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>Odbiór RTCP od klienta UDP – tylko jako sygnał, że klient żyje.</summary>
    private void StartRtcpReceive(TrackState track)
    {
        var sock = track.RtcpSocket!;
        _ = Task.Run(async () =>
        {
            var buf = new byte[2048];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (Volatile.Read(ref _closed) == 0)
            {
                try
                {
                    await sock.ReceiveFromAsync(buf, SocketFlags.None, any).ConfigureAwait(false);
                    Touch();
                }
                catch (ObjectDisposedException) { break; }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
                {
                    // ICMP "port unreachable" albo za duży pakiet – ignorujemy.
                }
                catch (SocketException) { break; }
            }
        });
    }

    /// <summary>Stan jednej ścieżki RTP klienta (transport, SSRC, numeracja, liczniki do SR).</summary>
    private sealed class TrackState : IDisposable
    {
        private const int SioUdpConnReset = -1744830452;

        private TrackState(int track)
        {
            Track = track;
            PayloadType = track == SdpBuilder.VideoTrack ? SdpBuilder.VideoPayloadType : SdpBuilder.AudioPayloadType;
            Ssrc = BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
            NextSequence = BinaryPrimitives.ReadUInt16BigEndian(RandomNumberGenerator.GetBytes(2));
        }

        public int Track { get; }
        public byte PayloadType { get; }
        public uint Ssrc { get; }
        public bool Tcp { get; private init; }
        public int RtpChannel { get; private init; }
        public int RtcpChannel { get; private init; }
        public Socket? RtpSocket { get; private init; }
        public Socket? RtcpSocket { get; private init; }
        public IPEndPoint? ClientRtp { get; private init; }
        public IPEndPoint? ClientRtcp { get; private init; }
        public int ServerRtpPort { get; private init; }
        public ushort NextSequence { get; set; }
        public uint PacketCount { get; set; }
        public uint OctetCount { get; set; }
        public DateTime LastSenderReport { get; set; } = DateTime.MinValue;

        public static TrackState CreateTcp(int track, int rtpChannel, int rtcpChannel) =>
            new(track) { Tcp = true, RtpChannel = rtpChannel & 0xFF, RtcpChannel = rtcpChannel & 0xFF };

        /// <summary>Przydziela parę portów UDP (parzysty RTP, nieparzysty RTCP).</summary>
        public static TrackState CreateUdp(int track, IPEndPoint clientRtp, IPEndPoint clientRtcp)
        {
            for (int attempt = 0; attempt < 100; attempt++)
            {
                int port = 20000 + 2 * RandomNumberGenerator.GetInt32(0, 20000);
                Socket? rtp = null, rtcp = null;
                try
                {
                    rtp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    rtp.Bind(new IPEndPoint(IPAddress.Any, port));
                    rtcp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    rtcp.Bind(new IPEndPoint(IPAddress.Any, port + 1));
                    foreach (var s in new[] { rtp, rtcp })
                    {
                        s.SendBufferSize = 1024 * 1024;
                        s.IOControl(SioUdpConnReset, new byte[4], null);
                    }
                    return new TrackState(track)
                    {
                        Tcp = false,
                        RtpSocket = rtp,
                        RtcpSocket = rtcp,
                        ClientRtp = clientRtp,
                        ClientRtcp = clientRtcp,
                        ServerRtpPort = port,
                    };
                }
                catch (SocketException)
                {
                    rtp?.Dispose();
                    rtcp?.Dispose();
                }
            }
            throw new IOException("Nie udało się przydzielić portów UDP dla RTP.");
        }

        public void Dispose()
        {
            RtpSocket?.Dispose();
            RtcpSocket?.Dispose();
        }
    }
}
