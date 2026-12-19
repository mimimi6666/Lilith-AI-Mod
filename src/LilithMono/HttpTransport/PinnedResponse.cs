using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LilithMono.Http;

// The caller retains its existing decoded-byte limit and receives a stream
// after the headers. Never buffer an untrusted response to discover its size.
internal sealed class PinnedResponse : Stream
{
    private readonly Stream _wire;
    private readonly byte[] _buffer = new byte[8192];
    private int _offset, _end;
    private bool _chunked, _needChunkEnd, _complete;
    private long _remaining = -1;
    private SemaphoreSlim? _slots;
    private CancellationTokenRegistration _deadline;

    private PinnedResponse(Stream wire) => _wire = wire;

    internal static async Task<HttpResponseMessage> ReadAsync(Stream wire, HttpRequestMessage request,
        int headerLimit, DecompressionMethods decode, SemaphoreSlim slots, CancellationToken deadline,
        CancellationToken token)
    {
        var body = new PinnedResponse(wire);
        var headers = new List<KeyValuePair<string, string>>();
        int status;
        string line;
        do
        {
            line = await body.LineAsync(headerLimit, token).ConfigureAwait(false);
            headerLimit -= line.Length + 2;
            if (!(line.StartsWith("HTTP/1.1 ", StringComparison.Ordinal)
                    || line.StartsWith("HTTP/1.0 ", StringComparison.Ordinal))
                || line.Length < 12 || (line.Length > 12 && line[12] != ' ')
                || !int.TryParse(line.Substring(9, 3), NumberStyles.None, CultureInfo.InvariantCulture, out status)
                || status < 100 || status == 101 || status > 599) throw Invalid();
            while (true)
            {
                var header = await body.LineAsync(headerLimit, token).ConfigureAwait(false);
                headerLimit -= header.Length + 2;
                if (header.Length == 0) break;
                int split = header.IndexOf(':');
                if (split < 1 || !PinnedHttpHandler.HeaderName(header.Substring(0, split))) throw Invalid();
                if (status >= 200)
                    headers.Add(new KeyValuePair<string, string>(header.Substring(0, split), header.Substring(split + 1).Trim(' ', '\t')));
            }
        } while (status < 200);

        bool gzip = false;
        foreach (var pair in headers)
        {
            switch (pair.Key.ToLowerInvariant())
            {
                case "content-length":
                    if (body._chunked || body._remaining != -1
                        || !long.TryParse(pair.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var length))
                        throw Invalid();
                    body._remaining = length;
                    break;
                case "transfer-encoding":
                    if (body._chunked || body._remaining != -1 || !pair.Value.Equals("chunked", StringComparison.OrdinalIgnoreCase))
                        throw Invalid();
                    body._chunked = true;
                    break;
                case "content-encoding" when decode == DecompressionMethods.GZip:
                    if (gzip || !pair.Value.Equals("gzip", StringComparison.OrdinalIgnoreCase)) throw Invalid();
                    gzip = true;
                    break;
            }
        }
        body._complete = status is 204 or 304 || body._remaining == 0;
        if (body._chunked) body._remaining = 0;
        var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            RequestMessage = request,
            Version = line[7] == '0' ? HttpVersion.Version10 : HttpVersion.Version11,
            Content = new StreamContent(gzip && !body._complete ? new GZipStream(body, CompressionMode.Decompress) : body)
        };
        foreach (var pair in headers)
        {
            if (gzip && (pair.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                || pair.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase))) continue;
            if (!response.Headers.TryAddWithoutValidation(pair.Key, pair.Value))
                response.Content.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
        }
        body._deadline = deadline.Register(wire.Dispose);
        body._slots = slots;
        return response;
    }

    private async Task<string> LineAsync(int budget, CancellationToken token)
    {
        var text = new StringBuilder();
        bool cr = false;
        while (budget-- > 0)
        {
            if (_offset == _end)
            {
                _end = await _wire.ReadAsync(_buffer, 0, _buffer.Length, token).ConfigureAwait(false);
                _offset = 0;
                if (_end == 0) throw Invalid();
            }
            byte c = _buffer[_offset++];
            if (cr) return c == '\n' ? text.ToString() : throw Invalid();
            if (c == '\r') cr = true;
            else if ((c < 32 && c != '\t') || c == 127) throw Invalid();
            else text.Append((char)c);
        }
        throw Invalid();
    }

    private async Task NextChunkAsync(CancellationToken token)
    {
        if (_needChunkEnd && (await LineAsync(2, token).ConfigureAwait(false)).Length != 0) throw Invalid();
        var line = await LineAsync(1024, token).ConfigureAwait(false);
        int extension = line.IndexOf(';');
        var size = extension < 0 ? line : line.Substring(0, extension);
        if (size.Length > 16 || !long.TryParse(size, NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture, out _remaining) || _remaining < 0) throw Invalid();
        _needChunkEnd = true;
        if (_remaining != 0) return;
        int budget = 16 * 1024;
        while (true)
        {
            var trailer = await LineAsync(budget, token).ConfigureAwait(false);
            budget -= trailer.Length + 2;
            if (trailer.Length == 0) break;
            var colon = trailer.IndexOf(':');
            if (colon < 1 || !PinnedHttpHandler.HeaderName(trailer.Substring(0, colon))) throw Invalid();
        }
        _complete = true;
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
    {
        if (buffer == null) throw new ArgumentNullException(nameof(buffer));
        if (count < 0 || offset < 0 || offset > buffer.Length - count) throw new ArgumentOutOfRangeException();
        token.ThrowIfCancellationRequested();
        if (_complete || count == 0) return 0;
        using var cancel = token.Register(_wire.Dispose);
        try
        {
            if (_chunked && _remaining == 0) await NextChunkAsync(token).ConfigureAwait(false);
            if (_complete) return 0;
            if (_remaining >= 0) count = (int)Math.Min(count, _remaining);
            int read;
            if (_offset != _end)
            {
                read = Math.Min(count, _end - _offset);
                Buffer.BlockCopy(_buffer, _offset, buffer, offset, read);
                _offset += read;
            }
            else read = await _wire.ReadAsync(buffer, offset, count, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (read == 0 && _remaining > 0) throw Invalid();
            if (_remaining >= 0) _remaining -= read;
            _complete = read == 0 || (!_chunked && _remaining == 0);
            return read;
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }

    private static IOException Invalid() => new("Incomplete or malformed pinned HTTP response.");
    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    protected override void Dispose(bool disposing)
    {
        var slots = disposing ? Interlocked.Exchange(ref _slots, null) : null;
        if (slots != null)
        {
            _deadline.Dispose();
            try { _wire.Dispose(); }
            finally { slots.Release(); }
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => _wire.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long length) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
