using System.Net;

namespace OpenParrot.Egress.Services;

/// <summary>Keep SDK requests on the configured endpoint and bound streaming data before parsing it.</summary>
internal sealed class McpBoundedHttpHandler(HttpClient upstream, Uri endpoint) : HttpMessageHandler
{
    private const int MaximumBodyBytes = 1024 * 1024;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri != endpoint) throw new McpPolicyException("The MCP request attempted to leave its configured endpoint.");
        using var forwarded = new HttpRequestMessage(request.Method, endpoint) { Content = request.Content };
        foreach (var header in request.Headers) forwarded.Headers.TryAddWithoutValidation(header.Key, header.Value);
        var response = await upstream.SendAsync(forwarded, HttpCompletionOption.ResponseHeadersRead, ct);
        if ((int)response.StatusCode is >= 300 and < 400 || response.Content.Headers.ContentLength > MaximumBodyBytes)
        {
            response.Dispose();
            throw new McpPolicyException("The MCP response redirects or exceeds its size limit.");
        }
        response.Content = new LimitedContent(response.Content);
        return response;
    }

    protected override void Dispose(bool disposing) { if (disposing) upstream.Dispose(); base.Dispose(disposing); }

    private sealed class LimitedContent : HttpContent
    {
        private readonly HttpContent original;
        public LimitedContent(HttpContent content)
        {
            original = content;
            foreach (var header in content.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override async Task<Stream> CreateContentReadStreamAsync() => new LimitedStream(await original.ReadAsStreamAsync());
        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken ct) => new LimitedStream(await original.ReadAsStreamAsync(ct));
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        { using var source = await CreateContentReadStreamAsync(); await source.CopyToAsync(stream); }
        protected override void Dispose(bool disposing) { if (disposing) original.Dispose(); base.Dispose(disposing); }
    }

    private sealed class LimitedStream(Stream inner) : Stream
    {
        private long count;
        private int Track(int read)
        { count += read; if (count > MaximumBodyBytes) throw new IOException("MCP response size limit exceeded."); return read; }
        public override int Read(byte[] buffer, int offset, int count) => Track(inner.Read(buffer, offset, Math.Min(count, 8192)));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            Track(await inner.ReadAsync(buffer[..Math.Min(buffer.Length, 8192)], ct));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }
}
