using System.Text;
using CS2Clipper.Core.Archive;
using Xunit;

namespace CS2Clipper.Core.Tests;

public sealed class DepotConsoleReaderTests
{
    [Fact]
    public async Task ConsoleReader_PreservesCp437AndUtf8QrBlocksAndQuietZones()
    {
        // DepotDownloader 3.4.0 was captured emitting 0xDB for each QR block on this machine.
        Assert.Equal("  ██ ", DepotConsoleReader.DecodeLine([0x20, 0x20, 0xdb, 0xdb, 0x20]));
        Assert.Equal("  ██ ", DepotConsoleReader.DecodeLine(Encoding.UTF8.GetBytes("  ██ ")));
        Assert.Equal("plain ASCII", DepotConsoleReader.DecodeLine(Encoding.ASCII.GetBytes("plain ASCII")));

        using var payload = new MemoryStream();
        void WriteAscii(string value)
        {
            var bytes = Encoding.ASCII.GetBytes(value);
            payload.Write(bytes, 0, bytes.Length);
        }

        WriteAscii(DepotDownloaderOutput.QrHeading + "\r\n");
        WriteAscii("    \r\n"); // Quiet-zone row.
        payload.Write(new byte[] { 0x20, 0x20, 0xdb, 0xdb, 0x20, 0x0d, 0x0a }, 0, 7);
        var utf8Line = Encoding.UTF8.GetBytes("  ██ \r\n");
        payload.Write(utf8Line, 0, utf8Line.Length);
        WriteAscii("Logging in...\r\n");
        payload.Position = 0;

        using var reader = new DepotConsoleReader(payload);
        var capture = new DepotDownloaderOutput.QrCapture();
        string? qrText = null;
        while (await reader.ReadLineAsync() is { } line)
        {
            var captured = capture.Capture(line);
            if (captured != null) qrText = captured;
        }

        Assert.NotNull(qrText);
        Assert.StartsWith("    ", qrText);
        Assert.Contains("██", qrText);
        Assert.DoesNotContain('\uFFFD', qrText);
        Assert.Null(await reader.ReadLineAsync()); // EOF remains EOF, not a repeated final line.
    }
}
