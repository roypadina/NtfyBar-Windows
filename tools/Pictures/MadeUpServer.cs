using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Pictures;

/// <summary>A copy of what the app sent, kept after the request is disposed.</summary>
internal sealed record SentRequest(HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers, byte[]? Body);

/// <summary>Answers by request path. A null status means the server could not be reached.</summary>
internal sealed class MadeUpServer(Func<string, HttpStatusCode?> answer) : HttpMessageHandler
{
    private readonly ConcurrentQueue<SentRequest> _requests = new();

    public MadeUpServer(HttpStatusCode status = HttpStatusCode.OK) : this(_ => status) { }

    /// <summary>The requests in the order they reached the handler.</summary>
    public IReadOnlyList<SentRequest> Requests => _requests.ToArray();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        var body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(ct);
        var headers = request.Headers.Concat(request.Content?.Headers.AsEnumerable() ?? [])
            .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        _requests.Enqueue(new SentRequest(request.Method, uri, headers, body));
        var status = answer(uri.AbsolutePath) ?? throw new HttpRequestException("The made-up server did not answer.");
        var stream = request.Method == HttpMethod.Get && uri.AbsolutePath.EndsWith("/json", StringComparison.Ordinal)
            && !uri.Query.Contains("poll=1", StringComparison.Ordinal);
        var response = new HttpResponseMessage(status)
        {
            RequestMessage = request,
            Content = status == HttpStatusCode.OK
                ? stream ? new StreamContent(new Open()) : new StringContent("""{"id":"published"}""", Encoding.UTF8, "application/json")
                : new StringContent(""),
        };
        if (status == HttpStatusCode.Found) response.Headers.Location = new Uri("https://redirect.example");
        return response;
    }

    private sealed class Open : Stream
    {
        private readonly MemoryStream _first = new(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { id = "o", time = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), @event = "open", topic = "x" }) + "\n"));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = _first.Read(buffer.Span);
            if (n == 0) await Task.Delay(Timeout.Infinite, ct);
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => _first.Read(buffer, offset, count);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _first.Dispose();
            base.Dispose(disposing);
        }
    }
}
