using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace CS2Clipper.Core.Recording;

public sealed class VConsoleClient : IDisposable
{
    private readonly string _host;
    private readonly int _port;
    private TcpClient? _client;
    private NetworkStream? _stream;
    private CancellationTokenSource? _cts;
    private Task? _recvTask;
    private ushort _version = 0x00D4;
    private readonly object _lock = new();
    private readonly List<(DateTime Time, string Line)> _lines = [];
    public bool IsClosed { get; private set; }

    public VConsoleClient(string host = "127.0.0.1", int port = 29000)
    {
        _host = host;
        _port = port;
    }

    public async Task<bool> ConnectAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = new TcpClient();
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(1000);
                await client.ConnectAsync(_host, _port, attemptCts.Token);
                var stream = client.GetStream();
                _client = client;
                _stream = stream;
                _cts = new CancellationTokenSource();
                _recvTask = Task.Run(() => RecvLoopAsync(_cts.Token));
                client = null; // Ownership moved to this instance.
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                client?.Dispose();
                throw;
            }
            catch
            {
                client?.Dispose();
                await Task.Delay(200, ct);
            }
        }
        return false;
    }

    private async Task RecvLoopAsync(CancellationToken ct)
    {
        try
        {
            var hdr = new byte[12];
            while (!ct.IsCancellationRequested && _stream != null)
            {
                if (!await ReadExactAsync(_stream, hdr, ct))
                    break;

                var ptype = Encoding.ASCII.GetString(hdr, 0, 4);
                var ver = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(4, 2));
                var plen = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(8, 2));
                if (ver != 0) _version = ver;

                int bodyLen = Math.Max(0, plen - 12);
                var body = bodyLen > 0 ? new byte[bodyLen] : [];
                if (bodyLen > 0 && !await ReadExactAsync(_stream, body, ct))
                    break;

                if (ptype == "PRNT" && body.Length > 28)
                {
                    int end = body.Length;
                    while (end > 0 && body[end - 1] == 0) end--;
                    int start = Array.LastIndexOf(body, (byte)0, Math.Max(0, end - 1));
                    int offset = start >= 0 ? start + 1 : 0;
                    var msg = Encoding.UTF8.GetString(body, offset, Math.Max(0, end - offset)).Trim();
                    if (!string.IsNullOrEmpty(msg))
                    {
                        lock (_lock)
                            _lines.Add((DateTime.UtcNow, msg));
                    }
                }
            }
        }
        finally
        {
            IsClosed = true;
        }
    }

    private static async Task<bool> ReadExactAsync(NetworkStream s, byte[] buf, CancellationToken ct)
    {
        int read = 0;
        while (read < buf.Length)
        {
            try
            {
                int n = await s.ReadAsync(buf.AsMemory(read), ct);
                if (n <= 0) return false;
                read += n;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (IOException)
            {
                return false;
            }
        }
        return true;
    }

    public void SendCommand(string cmd)
    {
        var s = _stream;
        if (s == null) return;
        var payload = Encoding.UTF8.GetBytes(cmd + "\0");
        var pkt = new byte[12 + payload.Length];
        Encoding.ASCII.GetBytes("CMND", pkt.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(4, 2), _version);
        BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(6, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(8, 2), (ushort)pkt.Length);
        BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(10, 2), 0);
        Buffer.BlockCopy(payload, 0, pkt, 12, payload.Length);
        lock (_lock)
        {
            try
            {
                s.Write(pkt, 0, pkt.Length);
                s.Flush();
            }
            catch (IOException) { IsClosed = true; }
            catch (ObjectDisposedException) { IsClosed = true; }
        }
    }

    public (List<(DateTime Time, string Line)> Lines, int NewCursor) GetNewLines(int cursor)
    {
        lock (_lock)
        {
            if (cursor >= _lines.Count) return ([], _lines.Count);
            return (_lines.Skip(cursor).ToList(), _lines.Count);
        }
    }

    /// <summary>
    /// Current number of buffered lines. A re-take inside a persistent session must start
    /// its monitor cursor here — starting at 0 would re-process the previous take's entire
    /// history (e.g. its 'Demo playback finished' line) and fire stale handlers.
    /// </summary>
    public int LineCount
    {
        get { lock (_lock) return _lines.Count; }
    }

    public List<(DateTime Time, string Line)> GetTail(int count = 25)
    {
        lock (_lock)
            return _lines.TakeLast(count).ToList();
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _client?.Close(); } catch { }
        try { _cts?.Dispose(); } catch { }
    }
}
