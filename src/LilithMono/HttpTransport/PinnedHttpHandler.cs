using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LilithMono.Http;

internal sealed class StatusException : HttpRequestException
{
    internal HttpStatusCode StatusCode { get; }
    internal StatusException(string message, Exception? inner, HttpStatusCode statusCode)
        : base(message, inner) => StatusCode = statusCode;
}

internal sealed class PinnedConnectionContext
{
    internal HttpRequestMessage InitialRequestMessage { get; }
    internal DnsEndPoint DnsEndPoint { get; }

    internal PinnedConnectionContext(HttpRequestMessage request, Uri uri)
    {
        InitialRequestMessage = request;
        DnsEndPoint = new DnsEndPoint(uri.IdnHost, uri.Port);
    }
}

internal static class PinnedSocket
{
    internal static async Task ConnectAsync(Socket socket, IPEndPoint endpoint, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var cancel = token.Register(socket.Dispose);
        try
        {
            await Task.Factory.FromAsync(socket.BeginConnect, socket.EndConnect, (EndPoint)endpoint, null)
                .ConfigureAwait(false);
            if (!endpoint.Equals(socket.RemoteEndPoint))
                throw new HttpRequestException("The connected endpoint did not match admission.");
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }
}

// Unity's SocketsHttpHandler has no ConnectCallback. This narrow HTTP/1.1
// handler uses only the stream opened by the original admission callback.
// There is no hostname reconnect, automatic redirect, retry or pooled stream.
internal sealed class PinnedHttpHandler : HttpMessageHandler
{
    internal bool AllowAutoRedirect { get; init; }
    internal bool UseCookies { get; init; }
    internal bool UseProxy { get; init; }
    internal DecompressionMethods AutomaticDecompression { get; init; }
    internal TimeSpan ConnectTimeout { get; init; } = Timeout.InfiniteTimeSpan;
    internal TimeSpan PooledConnectionLifetime { get; init; }
    internal TimeSpan PooledConnectionIdleTimeout { get; init; }
    internal int MaxConnectionsPerServer { get; init; } = 1;
    internal int MaxResponseHeadersLength { get; init; } = 16;
    internal SslClientAuthenticationOptions SslOptions { get; } = new()
    {
        CertificateRevocationCheckMode = X509RevocationMode.Online
    };
    internal Func<PinnedConnectionContext, CancellationToken, ValueTask<Stream>> ConnectCallback { get; init; } = null!;
    private readonly CancellationToken _bodyDeadline;
    private readonly Uri? _publicTarget;
    private readonly long _maximumUploadBytes;
    private readonly Lazy<SemaphoreSlim> _slots;

    internal PinnedHttpHandler(CancellationToken bodyDeadline = default, Uri? publicTarget = null, long maximumUploadBytes = 0)
    {
        _bodyDeadline = bodyDeadline;
        _publicTarget = publicTarget;
        _maximumUploadBytes = maximumUploadBytes;
        _slots = new Lazy<SemaphoreSlim>(() => new SemaphoreSlim(MaxConnectionsPerServer, MaxConnectionsPerServer));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var uri = request.RequestUri;
        if (uri == null || !uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https")
            || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0
            || (_publicTarget != null && (uri.Scheme != Uri.UriSchemeHttps
                || !string.Equals(_publicTarget.AbsoluteUri, uri.AbsoluteUri, StringComparison.Ordinal)))
            || (request.Method != HttpMethod.Get && request.Method != HttpMethod.Post)
            || (request.Method == HttpMethod.Post) != (request.Content != null)
            || AllowAutoRedirect || UseProxy || UseCookies || ConnectCallback == null
            || PooledConnectionLifetime != TimeSpan.Zero || PooledConnectionIdleTimeout != TimeSpan.Zero
            || MaxResponseHeadersLength is < 1 or > 16 || MaxConnectionsPerServer is < 1 or > 4
            || AutomaticDecompression is not (DecompressionMethods.None or DecompressionMethods.GZip)
            || SslOptions.CertificateRevocationCheckMode != X509RevocationMode.Online
            || SslOptions.EnabledSslProtocols != SslProtocols.None)
            throw new HttpRequestException("Unsupported pinned transport configuration.");

        token.ThrowIfCancellationRequested();
        _bodyDeadline.ThrowIfCancellationRequested();
        var length = request.Content?.Headers.ContentLength ?? 0;
        Stream? payload = null;
        if (request.Content != null)
        {
            if (_publicTarget != null && (length < 1 || length > _maximumUploadBytes)) throw InvalidHeaders();
            if (request.Content is not (StringContent or StreamContent)) throw InvalidHeaders();
            payload = await request.Content.ReadAsStreamAsync().ConfigureAwait(false);
            if (!payload.CanSeek || length < 0 || payload.Length - payload.Position != length) throw InvalidHeaders();
        }
        var slots = _slots.Value;
        await slots.WaitAsync(token).ConfigureAwait(false);
        byte[]? headers = null;
        Stream? stream = null;
        bool transferred = false;
        try
        {
            headers = RequestHeaders(request, uri, length);
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(token, _bodyDeadline))
            {
                connect.CancelAfter(ConnectTimeout);
                stream = await ConnectCallback(new PinnedConnectionContext(request, uri), connect.Token).ConfigureAwait(false);
                connect.Token.ThrowIfCancellationRequested();
                if (uri.Scheme == Uri.UriSchemeHttps)
                {
                    // TLS SNI and server authentication use the configured host.
                    // The socket beneath SslStream is already pinned and verified.
                    using var cancel = connect.Token.Register(stream.Dispose);
                    var tls = new SslStream(stream, leaveInnerStreamOpen: false);
                    stream = tls;
                    await tls.AuthenticateAsClientAsync(uri.IdnHost, null, SslProtocols.None, true)
                        .ConfigureAwait(false);
                    if (!tls.IsAuthenticated || !tls.IsEncrypted || !tls.IsSigned)
                        throw new AuthenticationException("Failed TLS authentication.");
                }
                connect.Token.ThrowIfCancellationRequested();
            }
            using var abort = token.Register(stream.Dispose);
            if (!ReferenceEquals(request.RequestUri, uri)) throw InvalidHeaders();
            await stream.WriteAsync(headers, 0, headers.Length, token).ConfigureAwait(false);
            Array.Clear(headers, 0, headers.Length);
            headers = null;
            if (payload != null)
            {
                var buffer = new byte[8192];
                try
                {
                    while (length > 0)
                    {
                        int n = await payload.ReadAsync(buffer, 0, (int)Math.Min(buffer.Length, length), token).ConfigureAwait(false);
                        if (n <= 0 || n > length) throw new IOException("Invalid HTTP payload length.");
                        await stream.WriteAsync(buffer, 0, n, token).ConfigureAwait(false);
                        length -= n;
                    }
                }
                finally { Array.Clear(buffer, 0, buffer.Length); }
            }
            await stream.FlushAsync(token).ConfigureAwait(false);
            var response = await PinnedResponse.ReadAsync(stream, request, MaxResponseHeadersLength * 1024,
                AutomaticDecompression, slots, _bodyDeadline, token).ConfigureAwait(false);
            transferred = true;
            return response;
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (Exception error) when (error is IOException or SocketException or AuthenticationException or NotSupportedException)
        {
            throw new HttpRequestException("Pinned transport failed.", error);
        }
        finally
        {
            if (headers != null) Array.Clear(headers, 0, headers.Length);
            if (!transferred)
            {
                try { stream?.Dispose(); }
                finally { slots.Release(); }
            }
        }
    }

    private byte[] RequestHeaders(HttpRequestMessage request, Uri uri, long length)
    {
        var host = uri.HostNameType == UriHostNameType.IPv6 ? "[" + uri.IdnHost + "]" : uri.IdnHost;
        if (!uri.IsDefaultPort) host += ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
        if (!SafeText(uri.PathAndQuery) || !SafeText(host) || uri.PathAndQuery.Length > 16384
            || uri.PathAndQuery.Contains(" ") || host.Contains(" ")) throw InvalidHeaders();
        var output = new StringBuilder().Append(request.Method.Method).Append(' ')
            .Append(uri.PathAndQuery).Append(" HTTP/1.1\r\nHost: ").Append(host).Append("\r\nConnection: close\r\n");
        if (AutomaticDecompression == DecompressionMethods.GZip) output.Append("Accept-Encoding: gzip\r\n");
        AppendHeaders(request.Headers, false);
        if (request.Content != null)
        {
            output.Append("Content-Length: ").Append(length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            AppendHeaders(request.Content.Headers, true);
        }
        if (output.Length + 2 > 16384) throw InvalidHeaders();
        return Encoding.ASCII.GetBytes(output.Append("\r\n").ToString());

        void AppendHeaders(IEnumerable<KeyValuePair<string, IEnumerable<string>>> entries, bool content)
        {
            foreach (var pair in entries)
            {
                var name = pair.Key.ToLowerInvariant();
                if (content && name == "content-length") continue;
                // The public HTTPS harness never receives model credentials.
                bool allowed = content ? name == "content-type" : _publicTarget != null
                    ? name == "user-agent"
                    : name is "accept" or "authorization" or "x-api-key" or "x-goog-api-key"
                        or "anthropic-version" or "http-referer" or "x-title";
                if (!allowed || !HeaderName(pair.Key)) throw InvalidHeaders();
                foreach (var value in pair.Value)
                {
                    if (value.Length > 16384 - output.Length || !SafeText(value)) throw InvalidHeaders();
                    output.Append(pair.Key).Append(": ").Append(value).Append("\r\n");
                }
            }
        }
    }

    internal static bool HeaderName(string name)
    {
        if (name.Length == 0) return false;
        foreach (var c in name)
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9')
                && c != (char)96 && "!#$%&'*+-.^_|~".IndexOf(c) == -1) return false;
        return true;
    }

    private static bool SafeText(string text)
    {
        foreach (var c in text) if (c < ' ' || c > '~') return false;
        return true;
    }

    private static HttpRequestException InvalidHeaders() => new("Invalid HTTP request headers.");
}
