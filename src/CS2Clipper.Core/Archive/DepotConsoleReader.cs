using System.Text;

namespace CS2Clipper.Core.Archive;

/// <summary>
/// Reads DepotDownloader console lines without assuming one code page. The official Windows
/// build emits QR blocks as CP437 0xDB on some machines and UTF-8 on others. Strict UTF-8 is
/// attempted first; invalid sequences fall back to CP437, while ASCII is identical in both.
/// </summary>
public sealed class DepotConsoleReader : IDisposable
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding Cp437 = CreateCp437();

    private readonly Stream _stream;
    private readonly byte[] _buffer = new byte[16 * 1024];
    private readonly MemoryStream _line = new();
    private int _position;
    private int _count;
    private bool _disposed;

    public DepotConsoleReader(Stream stream)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
    }

    public async Task<string?> ReadLineAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        while (true)
        {
            if (_position >= _count)
            {
                _count = await _stream.ReadAsync(_buffer, ct).ConfigureAwait(false);
                _position = 0;
                if (_count == 0)
                {
                    if (_line.Length == 0) return null;
                    var remaining = _line.ToArray();
                    _line.SetLength(0);
                    return DecodeLine(remaining);
                }
            }

            var value = _buffer[_position++];
            if (value == (byte)'\n')
            {
                var bytes = _line.ToArray();
                _line.SetLength(0);
                if (bytes.Length > 0 && bytes[^1] == (byte)'\r')
                    Array.Resize(ref bytes, bytes.Length - 1);
                return DecodeLine(bytes);
            }
            _line.WriteByte(value);
        }
    }

    public static string DecodeLine(byte[] bytes)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Cp437.GetString(bytes);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _line.Dispose();
        _stream.Dispose();
    }

    private static Encoding CreateCp437()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(437);
    }
}
