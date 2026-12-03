using System.Net.Sockets;
using System.Text;

namespace OpenParrot.Route.Services.Tools.Security.Clamd;

public enum ClamdResultKind { Clean, Infected, Error }

public readonly record struct ClamdScanOutcome(ClamdResultKind Kind, string? Signature);

/// <summary>
/// Raw clamd protocol client (zPING + zINSTREAM). Replaces the
/// <c>ClamdPingAsync / ClamdInstreamScanAsync</c> pair previously embedded in
/// <c>ToolExecutor</c>. Stateless and thread-safe.
/// </summary>
public interface IClamdClient
{
    Task<bool> PingAsync(string host, int port, TimeSpan timeout, CancellationToken cancellationToken);

    Task<ClamdScanOutcome> ScanStreamAsync(string host, int port, Stream file, TimeSpan timeout, CancellationToken cancellationToken);
}

public sealed class ClamdClient : IClamdClient
{
    private const int ChunkSize = 64 * 1024;

    public async Task<bool> PingAsync(string host, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            using var stream = tcp.GetStream();
            var cmd = Encoding.ASCII.GetBytes("zPING\0");
            await stream.WriteAsync(cmd, cts.Token).ConfigureAwait(false);
            await stream.FlushAsync(cts.Token).ConfigureAwait(false);
            var buffer = new byte[32];
            var read = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
            if (read <= 0) return false;
            var response = Encoding.ASCII.GetString(buffer, 0, read).TrimEnd('\0', '\n', '\r', ' ');
            return response.Equals("PONG", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public async Task<ClamdScanOutcome> ScanStreamAsync(string host, int port, Stream file, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
        using var stream = tcp.GetStream();

        var header = Encoding.ASCII.GetBytes("zINSTREAM\0");
        await stream.WriteAsync(header, cts.Token).ConfigureAwait(false);

        var lengthBuffer = new byte[4];
        var chunkBuffer = new byte[ChunkSize];

        {
            int read;
            while ((read = await file.ReadAsync(chunkBuffer.AsMemory(0, chunkBuffer.Length), cts.Token).ConfigureAwait(false)) > 0)
            {
                // Big-endian length prefix
                lengthBuffer[0] = (byte)((read >> 24) & 0xFF);
                lengthBuffer[1] = (byte)((read >> 16) & 0xFF);
                lengthBuffer[2] = (byte)((read >> 8) & 0xFF);
                lengthBuffer[3] = (byte)(read & 0xFF);
                await stream.WriteAsync(lengthBuffer, cts.Token).ConfigureAwait(false);
                await stream.WriteAsync(chunkBuffer.AsMemory(0, read), cts.Token).ConfigureAwait(false);
            }
        }

        // Terminator: zero-length chunk.
        lengthBuffer[0] = lengthBuffer[1] = lengthBuffer[2] = lengthBuffer[3] = 0;
        await stream.WriteAsync(lengthBuffer, cts.Token).ConfigureAwait(false);
        await stream.FlushAsync(cts.Token).ConfigureAwait(false);

        using var response = new MemoryStream();
        var readBuffer = new byte[512];
        while (true)
        {
            int n;
            try
            {
                n = await stream.ReadAsync(readBuffer, cts.Token).ConfigureAwait(false);
            }
            catch (IOException)
            {
                break;
            }
            if (n <= 0) break;
            response.Write(readBuffer, 0, n);
            // zINSTREAM terminates the reply with a trailing NUL byte.
            if (readBuffer[n - 1] == 0) break;
        }

        var responseBytes = response.ToArray();
        var text = Encoding.ASCII.GetString(responseBytes).TrimEnd('\0', '\n', '\r', ' ');
        if (string.IsNullOrEmpty(text))
        {
            return new ClamdScanOutcome(ClamdResultKind.Error, "empty response from clamd");
        }

        // Expected forms:
        //   "stream: OK"
        //   "stream: <Signature> FOUND"
        //   "stream: <msg> ERROR"
        if (text.EndsWith(" OK", StringComparison.Ordinal))
        {
            return new ClamdScanOutcome(ClamdResultKind.Clean, null);
        }
        if (text.EndsWith(" FOUND", StringComparison.Ordinal))
        {
            var prefixIdx = text.IndexOf(':');
            var body = prefixIdx >= 0 ? text[(prefixIdx + 1)..].Trim() : text;
            var sig = body.EndsWith(" FOUND", StringComparison.Ordinal)
                ? body[..^" FOUND".Length].Trim()
                : body;
            return new ClamdScanOutcome(ClamdResultKind.Infected, sig);
        }
        if (text.EndsWith(" ERROR", StringComparison.Ordinal))
        {
            return new ClamdScanOutcome(ClamdResultKind.Error, text);
        }

        return new ClamdScanOutcome(ClamdResultKind.Error, text);
    }
}
