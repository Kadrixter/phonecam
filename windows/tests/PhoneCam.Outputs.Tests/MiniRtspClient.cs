using System.Net.Sockets;
using System.Text;

namespace PhoneCam.Outputs.Tests;

/// <summary>Minimalny klient RTSP do testów (żądania tekstowe + odbiór ramek interleaved).</summary>
internal sealed class MiniRtspClient : IDisposable
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly List<byte> _buf = new();
    private int _cseq;

    public MiniRtspClient(int port)
    {
        _tcp = new TcpClient();
        _tcp.Connect("127.0.0.1", port);
        _stream = _tcp.GetStream();
        _stream.ReadTimeout = 10_000;
    }

    public (string Head, string Body) Request(string requestWithoutCSeq)
    {
        var lines = requestWithoutCSeq.Split("\r\n").ToList();
        lines.Insert(1, $"CSeq: {++_cseq}");
        var text = string.Join("\r\n", lines) + "\r\n\r\n";
        var bytes = Encoding.ASCII.GetBytes(text);
        _stream.Write(bytes);
        // Pomijamy ewentualne ramki interleaved, które przyszły przed odpowiedzią.
        while (true)
        {
            Fill(1);
            if (_buf[0] == (byte)'$')
            {
                ReadInterleaved();
                continue;
            }
            int end;
            while ((end = IndexOf("\r\n\r\n")) < 0) Fill(_buf.Count + 1);
            string head = Encoding.UTF8.GetString(_buf.GetRange(0, end).ToArray());
            int len = int.TryParse(Header(head, "Content-Length"), out var l) ? l : 0;
            Fill(end + 4 + len);
            string body = Encoding.UTF8.GetString(_buf.GetRange(end + 4, len).ToArray());
            _buf.RemoveRange(0, end + 4 + len);
            if (!head.Contains($"CSeq: {_cseq}")) throw new InvalidOperationException("Niezgodny CSeq: " + head);
            return (head, body);
        }
    }

    public (int Channel, byte[] Data) ReadInterleaved()
    {
        while (true)
        {
            Fill(4);
            if (_buf[0] != (byte)'$') throw new InvalidOperationException("Oczekiwano ramki '$'");
            int len = (_buf[2] << 8) | _buf[3];
            Fill(4 + len);
            int ch = _buf[1];
            var data = _buf.GetRange(4, len).ToArray();
            _buf.RemoveRange(0, 4 + len);
            return (ch, data);
        }
    }

    public string? Header(string head, string name)
    {
        foreach (var line in head.Split("\r\n"))
        {
            int c = line.IndexOf(':');
            if (c > 0 && line[..c].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) return line[(c + 1)..].Trim();
        }
        return null;
    }

    /// <summary>Czeka, aż serwer zamknie połączenie.</summary>
    public bool WaitForClose(int timeoutMs)
    {
        _stream.ReadTimeout = timeoutMs;
        var tmp = new byte[4096];
        try
        {
            while (true)
            {
                int n = _stream.Read(tmp, 0, tmp.Length);
                if (n <= 0) return true;
            }
        }
        catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut })
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private void Fill(int count)
    {
        var tmp = new byte[65536];
        while (_buf.Count < count)
        {
            int n = _stream.Read(tmp, 0, tmp.Length);
            if (n <= 0) throw new IOException("Serwer zamknął połączenie");
            _buf.AddRange(tmp.AsSpan(0, n).ToArray());
        }
    }

    private int IndexOf(string s)
    {
        var pat = Encoding.ASCII.GetBytes(s);
        for (int i = 0; i + pat.Length <= _buf.Count; i++)
        {
            bool ok = true;
            for (int j = 0; j < pat.Length && ok; j++) ok = _buf[i + j] == pat[j];
            if (ok) return i;
        }
        return -1;
    }

    public void Dispose() => _tcp.Dispose();
}
