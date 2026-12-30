using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Net.Http;

/// <summary>Sends one HTTPS HTTP/2 request over a pooled managed HTTP/2 connection.</summary>
internal static class Http2Client
{
    private const string ProxyRefusal =
        "An HTTP/2 request through a proxy is unable to establish HTTP/2 connection. RequestVersionExact is required for a direct HTTP/2 connection.";

    internal static async Task<HttpResponseMessage> SendAsync(
        TitaniumHttpHandler handler,
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Uri uri = request.RequestUri ?? throw new InvalidOperationException("The request URI is required.");
        if (handler.ProxyApplies(uri))
        {
            throw new HttpRequestException(ProxyRefusal);
        }

        int port = uri.IsDefaultPort ? 443 : uri.Port;
        for (int attempt = 0; ; attempt++)
        {
            (Http2Connection connection, int streamId) = await handler.Http2Pool
                .RentAsync(handler, uri, port, cancellationToken)
                .ConfigureAwait(false);
            Http2Stream stream;
            try
            {
                stream = connection.CreateStream(streamId, request, handler.AutomaticDecompression);
            }
            catch
            {
                connection.ReleaseReservation(streamId);
                throw;
            }

            try
            {
                List<(string Name, string Value)> fields = BuildFields(handler, request, uri);
                await connection.SendRequestAsync(stream, fields, cancellationToken).ConfigureAwait(false);
                HttpResponseMessage response = await stream.ResponseTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                response.RequestMessage = request;
                if (handler.UseCookies && handler.CookieContainer is CookieContainer cookies)
                {
                    ApplyCookies(response, uri, cookies);
                }

                return response;
            }
            catch (Http2GoAwayException) when (attempt == 0 && (request.Content is null || IsReplaySafe(request.Method)))
            {
                connection.ReleaseStream(stream);
                handler.RetireHttp2(uri);
            }
            catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
            {
                connection.AbortStream(stream);
                connection.ReleaseStream(stream);
                throw new TaskCanceledException("The HTTP/2 request was cancelled.", ex, cancellationToken);
            }
            catch
            {
                connection.AbortStream(stream);
                connection.ReleaseStream(stream);
                throw;
            }
        }
    }

    private static bool IsReplaySafe(HttpMethod method) =>
        method == HttpMethod.Get
        || method == HttpMethod.Head
        || method == HttpMethod.Options
        || method == HttpMethod.Trace;

    private static void ApplyCookies(HttpResponseMessage response, Uri uri, CookieContainer cookies)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? values))
        {
            return;
        }

        foreach (string value in values)
        {
            cookies.SetCookies(uri, value);
        }
    }

    private static List<(string Name, string Value)> BuildFields(
        TitaniumHttpHandler handler,
        HttpRequestMessage request,
        Uri uri)
    {
        List<(string Name, string Value)> fields = new()
        {
            (":method", request.Method.Method),
            (":scheme", "https"),
            (":authority", string.IsNullOrEmpty(request.Headers.Host) ? Http3Client.Authority(uri) : request.Headers.Host),
            (":path", uri.PathAndQuery.Length == 0 ? "/" : uri.PathAndQuery),
        };

        AddHeaders(fields, request.Headers, handler.UseCookies);
        if (request.Content is not null)
        {
            AddHeaders(fields, request.Content.Headers, skipCookie: false);
        }

        if (handler.AutomaticDecompression != DecompressionMethods.None
            && !request.Headers.TryGetValues("Accept-Encoding", out _))
        {
            string accept = AcceptEncoding(handler.AutomaticDecompression);
            if (accept.Length > 0)
            {
                fields.Add(("accept-encoding", accept));
            }
        }

        if (handler.UseCookies && handler.CookieContainer is CookieContainer cookies)
        {
            string cookie = cookies.GetCookieHeader(uri);
            if (cookie.Length > 0)
            {
                fields.Add(("cookie", cookie));
            }
        }

        return fields;
    }

    private static void AddHeaders(List<(string Name, string Value)> fields, HttpHeaders headers, bool skipCookie)
    {
        foreach (KeyValuePair<string, IEnumerable<string>> header in headers)
        {
            if (IsSkippedHeader(header.Key, skipCookie))
            {
                continue;
            }

            string name = Http2Hpack.AsciiLower(header.Key);
            string value = Join(header.Value);
            fields.Add((name, value));
        }
    }

    private static string Join(IEnumerable<string> values)
    {
        StringBuilder builder = new();
        bool first = true;
        foreach (string value in values)
        {
            if (!first)
            {
                builder.Append(", ");
            }

            builder.Append(value);
            first = false;
        }

        return builder.ToString();
    }

    private static bool IsSkippedHeader(string name, bool skipCookie) =>
        name.Equals("Host", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Connection", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
        || (skipCookie && name.Equals("Cookie", StringComparison.OrdinalIgnoreCase));

    private static string AcceptEncoding(DecompressionMethods methods)
    {
        string value = string.Empty;
        if ((methods & DecompressionMethods.GZip) != 0)
        {
            value = "gzip";
        }

        if ((methods & DecompressionMethods.Deflate) != 0)
        {
            value = value.Length == 0 ? "deflate" : value + ", deflate";
        }

        if ((methods & DecompressionMethods.Brotli) != 0)
        {
            value = value.Length == 0 ? "br" : value + ", br";
        }

        return value;
    }
}
