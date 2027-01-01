using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Http3;
using Titanium.Quic;
using Titanium.Tls;

namespace Titanium.Net.Http;

/// <summary>
/// HTTP client that always uses the managed TLS stack.
/// The handshake offers TLS 1.3 and modern AEAD TLS 1.2. <c>SslProtocols.None</c> offers both. TLS 1.0 and TLS 1.1 are rejected.
/// HTTP/1.1 goes through an inner handler whose connect callback owns the <see cref="TlsStream"/>. HTTPS HTTP/2 goes through a managed HTTP/2 client over that stream.
/// HTTP/3 uses a managed QUIC connection. One connection is reused per authority.
/// Disposing the handler again is safe. A later request is rejected, and the origin is not contacted again.
/// </summary>
/// <remarks>
/// The inner handler sees an <c>http</c> URI, so it does not open its own TLS stream. A caller <c>http</c> URI is sent as cleartext, including when it asks for version 3.
/// A redirect is followed here, including an HTTP/3 response. AllowAutoRedirect false returns that response. Each hop is rewritten the same way, so an https Location stays on the managed stream. Authorization is dropped when the host changes, including on HTTP/3. The same host keeps it. A 300 or 302 turns POST into GET, including on HTTP/3. An HTTP/3 redirect to an http URL is fetched as HTTP/1.1. A later https hop returns to HTTP/3. Cancelling the request stops an HTTP/3 redirect while the next hop is waiting. A 303 turns POST into GET and leaves HEAD as HEAD, including on HTTP/3. A 307 keeps the method and body, and an HTTP/3 hop sends that body again. A cleartext hop sends it again too. A 301 turns POST into GET, including on HTTP/3. A 308 keeps the method and body, and an HTTP/3 hop sends that body again.
/// A Cookie header is copied onto an HTTP/3 hop only when UseCookies is false. A Cookie header on a direct HTTP/3 request is sent. A direct HTTP/3 request sends Authorization. An HTTPS HTTP/1.1 request sends Authorization.
/// Cookies and decompression stay on the inner handler. A cleartext hop from HTTP/3 still decompresses gzip and sends a cookie stored for that http URI. A Set-Cookie on that hop is stored for the next request. A direct HTTP/3 request leaves <see cref="CookieContainer"/> unchanged. An HTTPS HTTP/1.1 request sends a stored cookie, and a <c>Set-Cookie</c> on that response is stored. An HTTPS HTTP/2 request sends a stored cookie, and a <c>Set-Cookie</c> on that response is stored. <see cref="UseCookies"/> false leaves that stored cookie off the request, and <c>Set-Cookie</c> stays out of the container.
/// Port 443 stays on that URI when the caller used the default HTTPS port.
/// <c>Host</c> stays the caller's host. An HTTPS HTTP/1.1 request sends that host. An HTTP/3 redirect does not send a caller Host, and the next hop's <c>:authority</c> is the URI authority. A direct HTTP/3 request uses the URI as <c>:authority</c> and leaves a caller Host off the request. A caller header is sent on HTTP/3. An HTTP/3 request sends every value of a repeated header. An HTTPS HTTP/1.1 request sends every value of a repeated header. Connection, Upgrade, Keep-Alive, Proxy-Connection, and Transfer-Encoding are left off. An HTTPS HTTP/1.1 request sends a caller header. An HTTP/3 POST sends Content-Type with the body. An HTTPS HTTP/1.1 POST sends Content-Type with the body. An empty HTTP/3 POST sends no DATA frame. An HTTP/3 request keeps the query on <c>:path</c>. An HTTPS HTTP/1.1 request keeps the query.
/// An HTTPS HTTP/2 request sends <c>:scheme https</c> over the managed stream.
/// A 400 or 421 on GET, HEAD, OPTIONS, or TRACE is retried once over HTTP/1.1 when the request allows a lower version.
/// An exact HTTP/2 request that the server resets does not fall back to HTTP/1.1.
/// A POST that allows a lower version is not retried after that reset.
/// A server that selects HTTP/1.1 during ALPN is retried over HTTP/1.1 before any request bytes, for any method, when a lower version is allowed.
/// A POST body is sent on that retry.
/// An exact HTTP/2 request is not retried when ALPN selects HTTP/1.1.
/// A request that starts at HTTP/1.1 and allows a higher version is retried, and the next request reuses that connection.
/// Another port is remembered on its own and still tries a higher version.
/// The negotiated protocol is remembered per authority for ten minutes, up to 256 authorities.
/// HTTP/3 sends <c>:scheme https</c>. <see cref="SendAsync"/> returns after the response headers. The body is read as the caller reads it.
/// A HEADERS frame after the body is applied to the response trailers while that read runs. A DATA frame before those headers fails the request. A truncated HTTP/3 frame fails the request. An unknown HTTP/3 frame before the response headers is skipped. An unknown HTTP/3 frame while the body is read is skipped. An empty DATA frame while the body is read is skipped. An HTTP/3 response with no headers fails the request. An HTTP/3 response Content-Type is available on the response content headers. An HTTP/3 response Content-Length is available on the response content headers. An HTTP/3 response keeps every value of a repeated header. An HTTP/3 404 is returned with its body. An HTTPS HTTP/1.1 404 is returned with its body. A direct HTTP/3 HEAD sends <c>:method</c> HEAD and returns an empty body. An HTTPS HTTP/1.1 HEAD sends the method and returns an empty body. An HTTP/3 204 is returned with an empty body. An HTTPS HTTP/1.1 204 is returned with an empty body. An HTTP/3 request to a host that does not resolve fails before a connection is opened. A completed HTTP/2 400 is retried once over HTTP/1.1 when the request allows a lower version. A completed HTTP/2 421 is retried once over HTTP/1.1 when the request allows a lower version. An exact HTTP/2 request returns a completed 400 and does not open another connection. An HTTP/2 POST returns a completed 400 and does not open another connection. An HTTP/2 HEAD that receives a completed 400 is retried once over HTTP/1.1, and the retry stays HEAD. An HTTP/2 OPTIONS that receives a completed 400 is retried once over HTTP/1.1, and the retry stays OPTIONS. An HTTP/2 TRACE that receives a completed 400 is retried once over HTTP/1.1, and the retry stays TRACE. After an HTTP/2 400 is retried, the next request to that authority uses HTTP/1.1. An exact HTTP/2 request still tries HTTP/2 after that and returns the 400. An HTTP/2 500 is returned and does not open another connection. An HTTP/2 200 returns its DATA frame as the response body. An HTTP/2 response header is available on the response. An HTTP/2 POST body is returned in the response. An HTTP/2 response Content-Type is available on the response content headers. An HTTP/2 response Content-Length is available on the response content headers. An HTTP/2 response keeps every value of a repeated header. An HTTP/2 trailer is available on the response trailing headers. An HTTP/2 302 is followed, and the next hop stays on HTTP/2. An HTTP/2 303 turns POST into GET. An HTTP/2 303 leaves HEAD as HEAD. An HTTP/2 307 keeps POST and sends the body again. An HTTP/2 redirect drops Authorization when the host changes, and the same host keeps it. An HTTP/2 redirect copies a Cookie header only when UseCookies is false. An HTTP/2 redirect leaves a caller Host off, and the next hop's :authority is the URI authority. AllowAutoRedirect false returns an HTTP/2 redirect. MaxAutomaticRedirections stops a longer HTTP/2 chain. An HTTP/2 request keeps the query on :path. An HTTP/2 request sends a caller header. Connection, Upgrade, and Proxy-Connection stay off, and Keep-Alive is sent. An HTTP/2 request joins every value of a repeated header into one comma-separated value. An HTTP/2 POST sends Content-Type with the body. An empty HTTP/2 POST sends an empty DATA frame. An HTTP/2 request leaves Transfer-Encoding off. An HTTP/2 request reuses the connection for the same authority. PooledConnectionLifetime opens another HTTP/2 connection after it expires. A short PooledConnectionIdleTimeout still reuses an HTTP/2 connection. MaxConnectionsPerServer of one carries two in-flight HTTP/2 requests on that connection. AutomaticDecompression gzip returns the decoded HTTP/2 body. A GOAWAY opens another HTTP/2 connection for the next request. An HTTP/2 request presents the client certificate. SslOptions.TargetHost is the server name on an HTTP/2 handshake. An empty SslOptions.TargetHost sends the URI host on an HTTP/2 handshake. A caller Host on a direct HTTP/2 request becomes <c>:authority</c> and the host field stays off. The certificate selection callback chooses the HTTP/2 client certificate. An HTTP/2 client certificate without a private key is skipped. An HTTPS HTTP/2 request sends a stored cookie, and a Set-Cookie on that response is stored. UseCookies false leaves that stored cookie off an HTTP/2 request, and Set-Cookie stays out of the container. Cancelling an HTTP/2 body read stops it while the rest of the body is still waiting. Cancelling an HTTP/2 request stops it while the response headers are still waiting. TLS 1.2 and TLS 1.3 complete an HTTP/2 request. TLS 1.0 and TLS 1.1 are rejected before that request is sent. ConnectTimeout stops an HTTP/2 request while the TCP peer stays silent. An exact HTTPS HTTP/2 request with a proxy set fails before a connection is opened. UseProxy false sends that HTTP/2 request to the origin. An HTTP/2 request that allows a lower version still fails before a connection when a proxy is set. An exact HTTPS HTTP/3 request with a proxy set fails before a connection is opened. An HTTP/3 request that allows another version uses the proxied TCP path. An HTTP/1.1 request that allows a higher version still fails before a connection when a proxy is set. A proxy that closes before the CONNECT response fails the request before the TLS handshake. A proxy whose CONNECT response fills the header buffer fails the request before the TLS handshake. Proxy authentication is left off the CONNECT request. Proxy authentication is left off a cleartext request. The request line stays the absolute URI. BypassProxyOnLocal sends an HTTPS request for a loopback origin to that origin. A bypass list entry that matches the origin sends that HTTPS request to the origin while local bypass is off. An entry that does not match still opens a CONNECT tunnel. A cleartext POST sends its body to the proxy. The origin is not contacted. An HTTPS POST sends its body through the CONNECT tunnel. The proxy sees only CONNECT and Host. An HTTPS request through the proxy delivers a caller header to the origin. The CONNECT request leaves that header off. A CONNECT response that includes extra headers still opens the tunnel. A second HTTPS request to the same origin reuses that tunnel. A short pooled connection lifetime opens another CONNECT tunnel for the next HTTPS request. A short idle timeout leaves that tunnel in place. One connection per server keeps a second in-flight HTTPS request on that tunnel. A second origin waits while that request is still outstanding. An HTTP/2 upload of one mebibyte and the download that follows match their hashes. An Alt-Svc entry ends when its ma elapses, and the next request stays on HTTP/1.1. A missing ma lasts 24 hours, and the next request uses HTTP/3. The cache holds 256 origins. A further origin drops expired entries, then replaces the cache when every entry is still live. A 302 with no Location is returned, and the origin is contacted once. In one Alt-Svc header, clear followed by h3 uses the advertised port, and h3 followed by clear drops the entry. An authority with a host and no port uses 443. An IPv6 authority in brackets matches the origin, and a different address leaves the entry in place. A Set-Cookie path limits where that cookie is sent later. A relative Location is resolved against the request path. Disposing the handler again is safe. A later request is rejected, and the origin is not contacted again. An expired Set-Cookie drops the stored cookie, and the next request leaves it off. An exact HTTP/1.0 request is sent as HTTP/1.1. The caller's request version stays 1.0. An HTTP/1.0 request that allows a higher version uses HTTP/2 when the server selects it, and the caller's request version stays 1.0. An HTTPS HTTP/1.1 request with Expect: 100-continue delivers that header and its body. An unseekable HTTPS HTTP/1.1 POST is sent with Content-Length. Transfer-Encoding is left off. With automatic redirects off, that POST uses Transfer-Encoding: chunked and leaves Content-Length off. Deflate decodes an HTTPS HTTP/1.1 response. An HTTPS request to an IPv6 loopback origin reaches that origin and sends Host with the bracketed address and port. A CONNECT tunnel to that origin uses the same bracketed authority. The request inside the tunnel is the absolute http URI. An HTTPS request to an IPv6 address on the default port sends Host in brackets. An international host on that port is sent as punycode. User information in an HTTPS URI stays off the request. Host is the address and port. A cleartext request through a proxy leaves that user info off the absolute URI. The origin is not contacted. An HTTP/3 request to an IPv6 origin sends :authority in brackets. User info stays off that field. An HTTP/3 GET sends :scheme https and the request path. An HTTP/2 GET sends :scheme http, the path, and the address and port as :authority. A fragment on an HTTP/2 request stays off :path. The query stays on that path. A percent-encoded HTTP/2 path and query stay encoded. An HTTPS HTTP/1.1 request keeps that encoding on the request line. A plus in an HTTPS HTTP/1.1 query stays a plus, and %2B stays encoded. A non-ASCII character in an HTTPS HTTP/1.1 path is sent as UTF-8 percent-encoding. An HTTPS HTTP/1.1 request sends a custom method as written. An HTTPS HTTP/1.1 GET sends its body with Content-Length. An HTTPS HTTP/1.1 caller header keeps the case of its name. An empty HTTPS HTTP/1.1 POST sends Content-Length 0 and no body. An HTTPS HTTP/1.1 request sends Connection: close, Upgrade: websocket, Keep-Alive: timeout=5, and Proxy-Connection: keep-alive. An HTTPS HTTP/1.1 request sends Connection: close, x-trace and still sends the named X-Trace header. An HTTPS HTTP/1.1 200 Fine response keeps the reason phrase Fine. An HTTPS HTTP/1.1 response keeps every value of a repeated header. An HTTPS HTTP/1.1 response Content-Type text/plain is available on the response content headers. An HTTPS HTTP/1.1 response header keeps the case of its name. An HTTPS HTTP/1.1 chunked response returns the decoded body and reports Content-Length 2. An HTTPS HTTP/1.1 response with no length returns the body after the TLS close and reports Content-Length 2. An HTTPS HTTP/1.1 response keeps an empty X-Trace value. An HTTPS HTTP/1.1 response trims spaces around a header value. X-Trace is one. An HTTPS HTTP/1.1 request leaves a fragment off the request line. The line is GET /hello?x=1 and the fragment stays #section. An HTTPS HTTP/1.1 response Content-Length is available on the response content headers. The length is 5 and the body is hello. An HTTPS HTTP/1.1 response Content-Type charset is utf-8. The media type stays text/plain. An HTTPS HTTP/1.1 request keeps spaces in a caller header. X-Trace is sent with three spaces before one and one space after it. An HTTPS HTTP/1.1 request sends an empty caller header. The line is X-Trace followed by a colon and a space. An HTTPS HTTP/1.1 request leaves User-Agent off. An HTTPS HTTP/1.1 request sends a caller User-Agent as User-Agent: Titanium. An HTTPS HTTP/1.1 request that receives HTTP/1.0 reports version 1.0. An HTTPS HTTP/1.1 chunked response joins its chunks. The body is abc and Content-Length is 3. An HTTPS HTTP/1.1 chunked response reads a hexadecimal chunk size. A size of a returns 0123456789 and Content-Length is 10. An HTTPS HTTP/1.1 chunked response ignores a chunk extension. A size of 2;ext=1 returns ok and Content-Length is 2. An HTTPS HTTP/1.1 response keeps a comma inside one header value. X-Trace is one, two. An HTTPS HTTP/1.1 request keeps a comma inside one caller header. The line is X-Trace: one, two. An HTTPS HTTP/1.1 response reorders Cache-Control. no-cache, no-store is exposed as no-store, no-cache. An HTTPS HTTP/1.1 response exposes an ETag. The tag is "abc". An HTTPS HTTP/1.1 response with Connection: close opens another connection for the next request. An HTTPS HTTP/1.1 304 returns an empty body. The server sent Content-Length 4. An HTTPS HTTP/1.1 201 returns its body and keeps Location. The request stays on /hello. An unsolicited HTTPS HTTP/1.1 100 Continue is not the response. The caller sees 200 and the body ok. An HTTPS HTTP/1.1 401 returns its body and WWW-Authenticate. The challenge is Basic realm="origin". The request does not send Authorization. An HTTPS HTTP/1.1 response Date is the parsed instant. Sun, 06 Nov 1994 08:49:37 GMT is 1994-11-06 08:49:37Z. An HTTPS HTTP/1.1 response with Content-Encoding identity leaves the body unchanged. The encoding stays identity. An HTTPS HTTP/1.1 206 returns the partial body. Content-Range is bytes 0-4/10. An HTTPS HTTP/1.1 response Retry-After of 120 is a two-minute delta. An HTTPS HTTP/1.1 request leaves Accept off. An HTTPS HTTP/1.1 405 returns its body and Allow. Allow is GET, HEAD. The request stays POST /hello. An HTTPS HTTP/1.1 response Content-Disposition attachment keeps the file name report.txt. An HTTPS HTTP/1.1 request sends If-None-Match: "abc". An HTTPS HTTP/1.1 request sends Range: bytes=0-4. An HTTPS HTTP/1.1 417 is returned. The request carries Expect: 100-continue and the body is not in that header block. An exact HTTPS HTTP/1.0 request is sent as HTTP/1.1. The caller's version stays 1.0. An HTTPS HTTP/1.1 500 returns its body. The body is down. The request stays GET /hello. An HTTPS HTTP/1.1 response Last-Modified is the parsed instant. Sun, 06 Nov 1994 08:49:37 GMT is 1994-11-06 08:49:37Z. Date stays unset. An HTTPS HTTP/1.1 response Age of 30 is a thirty-second delta. An HTTPS HTTP/1.1 response Server origin/1.0 stays origin/1.0. An HTTPS HTTP/1.1 request sends Referer: https://example.test/from. An HTTPS HTTP/1.1 response Content-Language en stays en. An HTTPS HTTP/1.1 request sends From: ada@example.test. An HTTPS HTTP/1.1 response Vary Accept stays Accept. An HTTPS HTTP/1.1 response Via 1.1 edge stays 1.1 edge. An HTTPS HTTP/1.1 response Content-Location /report stays relative. The caller scheme stays https. An HTTPS HTTP/1.1 response Warning stays 199 - "stale". An HTTPS HTTP/1.1 TRACE sends Max-Forwards: 4. An HTTPS HTTP/1.1 request sends a caller Proxy-Authorization: Basic dTpw. An HTTPS HTTP/1.1 response Pragma no-cache stays no-cache. Cache-Control stays unset. An HTTPS HTTP/1.1 request sends a caller Accept: text/plain. An HTTPS HTTP/1.1 request sends If-Match: "abc". An HTTPS HTTP/1.1 gzip body stays compressed when decompression is off. Content-Encoding stays gzip. Accept-Encoding stays off. An HTTPS HTTP/1.1 response Expires is the parsed instant. Sun, 06 Nov 1994 08:49:37 GMT is 1994-11-06 08:49:37Z. Date and Last-Modified stay unset. An HTTPS HTTP/1.1 response Content-Location https://example.test/report stays that absolute URI. The caller scheme stays https. An HTTPS HTTP/1.1 request sends Accept-Language: en. An HTTPS HTTP/1.1 request sends If-Modified-Since: Sun, 06 Nov 1994 08:49:37 GMT. An HTTPS HTTP/1.1 502 returns its body. The body is miss. The request stays GET /hello. An HTTPS HTTP/1.1 response keeps the Link target /style.css with rel stylesheet. An HTTPS HTTP/1.1 request sends TE: trailers. An HTTPS HTTP/1.1 response keeps Upgrade websocket when the caller left it off the request. An HTTPS HTTP/1.1 deflate body stays compressed when decompression is off. Content-Encoding stays deflate. Accept-Encoding stays off. An HTTPS HTTP/1.1 request sends Accept-Charset: utf-8. An HTTPS HTTP/1.1 407 returns the body no and Proxy-Authenticate Basic realm="proxy". The request leaves Proxy-Authorization off. An HTTPS HTTP/1.1 request sends If-Unmodified-Since: Sun, 06 Nov 1994 08:49:37 GMT and leaves If-Modified-Since off. An HTTPS HTTP/1.1 response keeps Accept-Ranges bytes. The request leaves Range off. An HTTPS HTTP/1.1 request sends Forwarded: for=192.0.2.43 and leaves Via off. An HTTPS HTTP/1.1 response keeps Access-Control-Allow-Origin https://example.test. The request leaves Origin off. An HTTPS HTTP/1.1 412 returns the body no. The request leaves If-Match and If-Unmodified-Since off. An HTTPS HTTP/1.1 request sends Prefer: return=minimal and leaves Preference-Applied off. An HTTPS HTTP/1.1 Retry-After HTTP-date is 1994-11-06 08:49:37Z. The delta stays unset. The Date header stays unset. An HTTPS HTTP/1.1 response keeps Content-Disposition filename* UTF-8''report%20name.txt as the decoded name report name.txt. The plain file name stays unset. The request leaves Content-Disposition off. An HTTPS HTTP/1.1 response keeps a weak ETag. The tag stays the quoted tag abc and the validator stays weak. The request leaves If-None-Match and If-Match off. An HTTPS HTTP/1.1 response keeps Preference-Applied return=minimal when the caller left Prefer off the request. An HTTPS HTTP/1.1 request sends If-Range with the quoted tag abc and leaves Range off. An HTTPS HTTP/1.1 503 returns the body busy. Retry-After stays unset. The request stays GET /hello. An HTTPS HTTP/1.1 response keeps Accept-Patch application/merge-patch+json. The request leaves Accept-Patch off. An HTTPS HTTP/1.1 request sends Origin https://example.test. The response leaves Access-Control-Allow-Origin off. An HTTPS HTTP/1.1 Cache-Control max-age=60 is a sixty-second max age. No-cache and no-store stay off. Pragma stays empty. The request leaves Cache-Control off. An HTTPS HTTP/1.1 response keeps Content-MD5 REvLOj/Pg4kpbElGfyfh1g==. The request leaves Content-MD5 off. An HTTPS HTTP/1.1 response keeps X-Content-Type-Options nosniff. Content-Type stays unset. The request leaves X-Content-Type-Options off. An HTTPS HTTP/1.1 504 returns the body late. Retry-After stays unset. The request stays GET /hello. An HTTPS HTTP/1.1 response keeps Server-Timing app;dur=12. The request leaves Server-Timing off. An HTTPS HTTP/1.1 request sends Priority u=1. The response leaves Priority off. An HTTPS HTTP/1.1 request sends Cache-Control no-cache and leaves no-store off. The response leaves Cache-Control off. Pragma stays empty. An HTTPS HTTP/1.1 response keeps Referrer-Policy no-referrer. The request leaves Referer and Referrer-Policy off. An HTTPS HTTP/1.1 409 returns the body clash. The request stays GET /hello. An HTTPS HTTP/1.1 response keeps X-Frame-Options DENY. The request leaves X-Frame-Options off. An HTTPS HTTP/1.1 response keeps Strict-Transport-Security max-age=31536000. Cache-Control stays unset. The request leaves Strict-Transport-Security off. An HTTPS HTTP/1.1 request sends Save-Data on. The response leaves Save-Data off. An HTTPS HTTP/1.1 response keeps Permissions-Policy camera=(). The request leaves Permissions-Policy off. An HTTPS HTTP/1.1 response keeps Accept-CH Sec-CH-UA. The request leaves Accept-CH and Sec-CH-UA off. An HTTPS HTTP/1.1 response keeps Cross-Origin-Embedder-Policy require-corp. The request leaves Cross-Origin-Embedder-Policy and Origin off. An HTTPS HTTP/1.1 410 returns the body gone. Location stays unset. The request stays GET /hello. An HTTPS HTTP/1.1 response keeps Content-Security-Policy default-src 'none'. The request leaves Content-Security-Policy off. An HTTPS HTTP/1.1 response keeps Clear-Site-Data "cache". The request leaves Clear-Site-Data off. An HTTPS HTTP/1.1 response keeps Timing-Allow-Origin *. Server-Timing stays off. The request leaves Timing-Allow-Origin off. An HTTPS HTTP/1.1 response keeps Origin-Agent-Cluster ?1. The request leaves Origin-Agent-Cluster and Origin off. An HTTPS HTTP/1.1 response keeps X-DNS-Prefetch-Control off. The request leaves X-DNS-Prefetch-Control off. An HTTPS HTTP/1.1 request sends DNT 1. The response leaves DNT and Tk off. An HTTPS HTTP/1.1 response keeps Accept-Post application/json. The request leaves Accept-Post off. An HTTPS HTTP/1.1 response keeps Service-Worker-Allowed /. The request leaves Service-Worker-Allowed off. An HTTPS HTTP/1.1 response keeps Supports-Loading-Mode credentialed-prerender. The request leaves Supports-Loading-Mode off. An HTTPS HTTP/1.1 response keeps X-Robots-Tag noindex. The request leaves X-Robots-Tag off. An HTTPS HTTP/1.1 request sends Sec-Fetch-Dest document. Sec-Fetch-Mode and Sec-Fetch-Site stay off. The response leaves Sec-Fetch-Dest off. An HTTPS HTTP/1.1 response keeps Reporting-Endpoints default="https://example.test/reports". Report-To stays off. The request leaves Reporting-Endpoints off. An HTTPS HTTP/1.1 response keeps Refresh 5. Location stays unset. The request leaves Refresh off. An HTTPS HTTP/1.1 response keeps Document-Policy force-load-at-top. The request leaves Document-Policy and Require-Document-Policy off. An HTTPS HTTP/1.1 request sends Sec-CH-Prefers-Color-Scheme dark. Sec-CH-Prefers-Reduced-Motion stays off. The response leaves Sec-CH-Prefers-Color-Scheme off. An HTTPS HTTP/1.1 response keeps X-XSS-Protection 0. The request leaves X-XSS-Protection off. An HTTPS HTTP/1.1 response keeps X-Permitted-Cross-Domain-Policies none. The request leaves X-Permitted-Cross-Domain-Policies off. An HTTPS HTTP/1.1 response keeps X-Download-Options noopen. The request leaves X-Download-Options off. An HTTPS HTTP/1.1 request sends Want-Digest sha-256. Content-Digest stays off the response. The request leaves Content-Digest off. An HTTPS HTTP/1.1 response keeps Sunset Sun, 06 Nov 1994 08:49:37 GMT. Date stays unset. The request leaves Sunset off. An HTTPS HTTP/1.1 request sends A-IM identity. IM stays off the response. The request leaves IM off. An HTTPS HTTP/1.1 request sends Upgrade-Insecure-Requests 1. Upgrade stays off the response. The request leaves Upgrade off. An HTTPS HTTP/1.1 response keeps Cross-Origin-Opener-Policy same-origin. Cross-Origin-Embedder-Policy stays off. The request leaves Cross-Origin-Opener-Policy and Origin off. An HTTPS HTTP/1.1 response keeps CDN-Cache-Control no-store. Cache-Control stays unset. The request leaves CDN-Cache-Control and Cache-Control off. An HTTPS HTTP/1.1 response keeps Access-Control-Allow-Methods GET. Access-Control-Allow-Origin stays off. The request leaves Access-Control-Allow-Methods and Origin off. An HTTPS HTTP/1.1 response keeps X-UA-Compatible IE=edge. The request leaves X-UA-Compatible off. An HTTPS HTTP/1.1 request sends ECT 4g. RTT and Downlink stay off. The response leaves ECT off. An HTTPS HTTP/1.1 request sends Service-Worker script. Service-Worker-Allowed stays off the response. The request leaves Service-Worker-Allowed off.
/// Cancelling that read stops it while it is waiting for the next frame.
/// Cancelling an HTTP/1.1 body read stops it while the rest of the body is still waiting. Cancelling an HTTP/2 body read stops it while the rest of the body is still waiting.
/// Cancelling an HTTP/1.1 request stops it while the status line is still waiting. Cancelling an HTTP/2 request stops it while the response headers are still waiting.
/// An HTTP/1.1 connection is reused until <see cref="PooledConnectionLifetime"/> elapses. The next request opens another connection.
/// While that connection is busy, <see cref="MaxConnectionsPerServer"/> of 1 keeps the next HTTP/1.1 request waiting.
/// An <c>http</c> request is sent to the configured proxy. The request line is the absolute URI.
/// <see cref="UseProxy"/> false sends an <c>http</c> request to the origin even when a proxy is set. The request line is the origin path. Changing MaxConnectionsPerServer after the first request throws.
/// An <c>https</c> request opens a CONNECT tunnel to that proxy, then the managed TLS handshake. An exact HTTPS HTTP/2 request with a proxy set fails before a connection is opened. <see cref="UseProxy"/> false sends that HTTP/2 request to the origin. An HTTP/2 request that allows a lower version still fails before a connection when a proxy is set. An exact HTTPS HTTP/3 request with a proxy set fails before a connection is opened. An HTTP/3 request that allows another version uses the proxied TCP path. An HTTP/1.1 request that allows a higher version still fails before a connection when a proxy is set.
/// A proxy that refuses the CONNECT tunnel fails the request before the TLS handshake. A proxy that closes before the CONNECT response fails the request before the TLS handshake. A proxy whose CONNECT response fills the header buffer fails the request before the TLS handshake. Proxy authentication is left off the CONNECT request. Proxy authentication is left off a cleartext request. The request line stays the absolute URI. BypassProxyOnLocal sends an HTTPS request for a loopback origin to that origin. A bypass list entry that matches the origin sends that HTTPS request to the origin while local bypass is off. An entry that does not match still opens a CONNECT tunnel. A cleartext POST sends its body to the proxy. The origin is not contacted. An HTTPS POST sends its body through the CONNECT tunnel. The proxy sees only CONNECT and Host. An HTTPS request through the proxy delivers a caller header to the origin. The CONNECT request leaves that header off. A CONNECT response that includes extra headers still opens the tunnel. A second HTTPS request to the same origin reuses that tunnel. A short pooled connection lifetime opens another CONNECT tunnel for the next HTTPS request. A short idle timeout leaves that tunnel in place. One connection per server keeps a second in-flight HTTPS request on that tunnel. A second origin waits while that request is still outstanding. An HTTP/2 upload of one mebibyte and the download that follows match their hashes. An Alt-Svc entry ends when its ma elapses, and the next request stays on HTTP/1.1. A missing ma lasts 24 hours, and the next request uses HTTP/3. The cache holds 256 origins. A further origin drops expired entries, then replaces the cache when every entry is still live. A 302 with no Location is returned, and the origin is contacted once. In one Alt-Svc header, clear followed by h3 uses the advertised port, and h3 followed by clear drops the entry. An authority with a host and no port uses 443. An IPv6 authority in brackets matches the origin, and a different address leaves the entry in place. A Set-Cookie path limits where that cookie is sent later. A relative Location is resolved against the request path. Disposing the handler again is safe. A later request is rejected, and the origin is not contacted again. An expired Set-Cookie drops the stored cookie, and the next request leaves it off. An exact HTTP/1.0 request is sent as HTTP/1.1. The caller's request version stays 1.0. An HTTP/1.0 request that allows a higher version uses HTTP/2 when the server selects it, and the caller's request version stays 1.0. An HTTPS HTTP/1.1 request with Expect: 100-continue delivers that header and its body. An unseekable HTTPS HTTP/1.1 POST is sent with Content-Length. Transfer-Encoding is left off. With automatic redirects off, that POST uses Transfer-Encoding: chunked and leaves Content-Length off. Deflate decodes an HTTPS HTTP/1.1 response. An HTTPS request to an IPv6 loopback origin reaches that origin and sends Host with the bracketed address and port. A CONNECT tunnel to that origin uses the same bracketed authority. The request inside the tunnel is the absolute http URI. An HTTPS request to an IPv6 address on the default port sends Host in brackets. An international host on that port is sent as punycode. User information in an HTTPS URI stays off the request. Host is the address and port. A cleartext request through a proxy leaves that user info off the absolute URI. The origin is not contacted. An HTTP/3 request to an IPv6 origin sends :authority in brackets. User info stays off that field. An HTTP/3 GET sends :scheme https and the request path. An HTTP/2 GET sends :scheme http, the path, and the address and port as :authority. A fragment on an HTTP/2 request stays off :path. The query stays on that path. A percent-encoded HTTP/2 path and query stay encoded. An HTTPS HTTP/1.1 request keeps that encoding on the request line. A plus in an HTTPS HTTP/1.1 query stays a plus, and %2B stays encoded. A non-ASCII character in an HTTPS HTTP/1.1 path is sent as UTF-8 percent-encoding. An HTTPS HTTP/1.1 request sends a custom method as written. An HTTPS HTTP/1.1 GET sends its body with Content-Length. An HTTPS HTTP/1.1 caller header keeps the case of its name. An empty HTTPS HTTP/1.1 POST sends Content-Length 0 and no body. An HTTPS HTTP/1.1 request sends Connection: close, Upgrade: websocket, Keep-Alive: timeout=5, and Proxy-Connection: keep-alive. An HTTPS HTTP/1.1 request sends Connection: close, x-trace and still sends the named X-Trace header. An HTTPS HTTP/1.1 200 Fine response keeps the reason phrase Fine. An HTTPS HTTP/1.1 response keeps every value of a repeated header. An HTTPS HTTP/1.1 response Content-Type text/plain is available on the response content headers. An HTTPS HTTP/1.1 response header keeps the case of its name. An HTTPS HTTP/1.1 chunked response returns the decoded body and reports Content-Length 2. An HTTPS HTTP/1.1 response with no length returns the body after the TLS close and reports Content-Length 2. An HTTPS HTTP/1.1 response keeps an empty X-Trace value. An HTTPS HTTP/1.1 response trims spaces around a header value. X-Trace is one. An HTTPS HTTP/1.1 request leaves a fragment off the request line. The line is GET /hello?x=1 and the fragment stays #section. An HTTPS HTTP/1.1 response Content-Length is available on the response content headers. The length is 5 and the body is hello. An HTTPS HTTP/1.1 response Content-Type charset is utf-8. The media type stays text/plain. An HTTPS HTTP/1.1 request keeps spaces in a caller header. X-Trace is sent with three spaces before one and one space after it. An HTTPS HTTP/1.1 request sends an empty caller header. The line is X-Trace followed by a colon and a space. An HTTPS HTTP/1.1 request leaves User-Agent off. An HTTPS HTTP/1.1 request sends a caller User-Agent as User-Agent: Titanium. An HTTPS HTTP/1.1 request that receives HTTP/1.0 reports version 1.0. An HTTPS HTTP/1.1 chunked response joins its chunks. The body is abc and Content-Length is 3. An HTTPS HTTP/1.1 chunked response reads a hexadecimal chunk size. A size of a returns 0123456789 and Content-Length is 10. An HTTPS HTTP/1.1 chunked response ignores a chunk extension. A size of 2;ext=1 returns ok and Content-Length is 2. An HTTPS HTTP/1.1 response keeps a comma inside one header value. X-Trace is one, two. An HTTPS HTTP/1.1 request keeps a comma inside one caller header. The line is X-Trace: one, two. An HTTPS HTTP/1.1 response reorders Cache-Control. no-cache, no-store is exposed as no-store, no-cache. An HTTPS HTTP/1.1 response exposes an ETag. The tag is "abc". An HTTPS HTTP/1.1 response with Connection: close opens another connection for the next request. An HTTPS HTTP/1.1 304 returns an empty body. The server sent Content-Length 4. An HTTPS HTTP/1.1 201 returns its body and keeps Location. The request stays on /hello. An unsolicited HTTPS HTTP/1.1 100 Continue is not the response. The caller sees 200 and the body ok. An HTTPS HTTP/1.1 401 returns its body and WWW-Authenticate. The challenge is Basic realm="origin". The request does not send Authorization. An HTTPS HTTP/1.1 response Date is the parsed instant. Sun, 06 Nov 1994 08:49:37 GMT is 1994-11-06 08:49:37Z. An HTTPS HTTP/1.1 response with Content-Encoding identity leaves the body unchanged. The encoding stays identity. An HTTPS HTTP/1.1 206 returns the partial body. Content-Range is bytes 0-4/10. An HTTPS HTTP/1.1 response Retry-After of 120 is a two-minute delta. An HTTPS HTTP/1.1 request leaves Accept off. An HTTPS HTTP/1.1 405 returns its body and Allow. Allow is GET, HEAD. The request stays POST /hello. An HTTPS HTTP/1.1 response Content-Disposition attachment keeps the file name report.txt. An HTTPS HTTP/1.1 request sends If-None-Match: "abc". An HTTPS HTTP/1.1 request sends Range: bytes=0-4. An HTTPS HTTP/1.1 417 is returned. The request carries Expect: 100-continue and the body is not in that header block. An exact HTTPS HTTP/1.0 request is sent as HTTP/1.1. The caller's version stays 1.0. An HTTPS HTTP/1.1 500 returns its body. The body is down. The request stays GET /hello. An HTTPS HTTP/1.1 response Last-Modified is the parsed instant. Sun, 06 Nov 1994 08:49:37 GMT is 1994-11-06 08:49:37Z. Date stays unset. An HTTPS HTTP/1.1 response Age of 30 is a thirty-second delta. An HTTPS HTTP/1.1 response Server origin/1.0 stays origin/1.0. An HTTPS HTTP/1.1 request sends Referer: https://example.test/from. An HTTPS HTTP/1.1 response Content-Language en stays en. An HTTPS HTTP/1.1 request sends From: ada@example.test. An HTTPS HTTP/1.1 response Vary Accept stays Accept. An HTTPS HTTP/1.1 response Via 1.1 edge stays 1.1 edge. An HTTPS HTTP/1.1 response Content-Location /report stays relative. The caller scheme stays https. An HTTPS HTTP/1.1 response Warning stays 199 - "stale". An HTTPS HTTP/1.1 TRACE sends Max-Forwards: 4. An HTTPS HTTP/1.1 request sends a caller Proxy-Authorization: Basic dTpw. An HTTPS HTTP/1.1 response Pragma no-cache stays no-cache. Cache-Control stays unset. An HTTPS HTTP/1.1 request sends a caller Accept: text/plain. An HTTPS HTTP/1.1 request sends If-Match: "abc". An HTTPS HTTP/1.1 gzip body stays compressed when decompression is off. Content-Encoding stays gzip. Accept-Encoding stays off. An HTTPS HTTP/1.1 response Expires is the parsed instant. Sun, 06 Nov 1994 08:49:37 GMT is 1994-11-06 08:49:37Z. Date and Last-Modified stay unset. An HTTPS HTTP/1.1 response Content-Location https://example.test/report stays that absolute URI. The caller scheme stays https. An HTTPS HTTP/1.1 request sends Accept-Language: en. An HTTPS HTTP/1.1 request sends If-Modified-Since: Sun, 06 Nov 1994 08:49:37 GMT. An HTTPS HTTP/1.1 502 returns its body. The body is miss. The request stays GET /hello. An HTTPS HTTP/1.1 response keeps the Link target /style.css with rel stylesheet. An HTTPS HTTP/1.1 request sends TE: trailers. An HTTPS HTTP/1.1 response keeps Upgrade websocket when the caller left it off the request. An HTTPS HTTP/1.1 deflate body stays compressed when decompression is off. Content-Encoding stays deflate. Accept-Encoding stays off. An HTTPS HTTP/1.1 request sends Accept-Charset: utf-8. An HTTPS HTTP/1.1 407 returns the body no and Proxy-Authenticate Basic realm="proxy". The request leaves Proxy-Authorization off. An HTTPS HTTP/1.1 request sends If-Unmodified-Since: Sun, 06 Nov 1994 08:49:37 GMT and leaves If-Modified-Since off. An HTTPS HTTP/1.1 response keeps Accept-Ranges bytes. The request leaves Range off. An HTTPS HTTP/1.1 request sends Forwarded: for=192.0.2.43 and leaves Via off. An HTTPS HTTP/1.1 response keeps Access-Control-Allow-Origin https://example.test. The request leaves Origin off. An HTTPS HTTP/1.1 412 returns the body no. The request leaves If-Match and If-Unmodified-Since off. An HTTPS HTTP/1.1 request sends Prefer: return=minimal and leaves Preference-Applied off. An HTTPS HTTP/1.1 Retry-After HTTP-date is 1994-11-06 08:49:37Z. The delta stays unset. The Date header stays unset. An HTTPS HTTP/1.1 response keeps Content-Disposition filename* UTF-8''report%20name.txt as the decoded name report name.txt. The plain file name stays unset. The request leaves Content-Disposition off. An HTTPS HTTP/1.1 response keeps a weak ETag. The tag stays the quoted tag abc and the validator stays weak. The request leaves If-None-Match and If-Match off. An HTTPS HTTP/1.1 response keeps Preference-Applied return=minimal when the caller left Prefer off the request. An HTTPS HTTP/1.1 request sends If-Range with the quoted tag abc and leaves Range off. An HTTPS HTTP/1.1 503 returns the body busy. Retry-After stays unset. The request stays GET /hello. An HTTPS HTTP/1.1 response keeps Accept-Patch application/merge-patch+json. The request leaves Accept-Patch off. An HTTPS HTTP/1.1 request sends Origin https://example.test. The response leaves Access-Control-Allow-Origin off. An HTTPS HTTP/1.1 Cache-Control max-age=60 is a sixty-second max age. No-cache and no-store stay off. Pragma stays empty. The request leaves Cache-Control off. An HTTPS HTTP/1.1 response keeps Content-MD5 REvLOj/Pg4kpbElGfyfh1g==. The request leaves Content-MD5 off. An HTTPS HTTP/1.1 response keeps X-Content-Type-Options nosniff. Content-Type stays unset. The request leaves X-Content-Type-Options off. An HTTPS HTTP/1.1 504 returns the body late. Retry-After stays unset. The request stays GET /hello. An HTTPS HTTP/1.1 response keeps Server-Timing app;dur=12. The request leaves Server-Timing off. An HTTPS HTTP/1.1 request sends Priority u=1. The response leaves Priority off. An HTTPS HTTP/1.1 request sends Cache-Control no-cache and leaves no-store off. The response leaves Cache-Control off. Pragma stays empty. An HTTPS HTTP/1.1 response keeps Referrer-Policy no-referrer. The request leaves Referer and Referrer-Policy off. An HTTPS HTTP/1.1 409 returns the body clash. The request stays GET /hello. An HTTPS HTTP/1.1 response keeps X-Frame-Options DENY. The request leaves X-Frame-Options off. An HTTPS HTTP/1.1 response keeps Strict-Transport-Security max-age=31536000. Cache-Control stays unset. The request leaves Strict-Transport-Security off. An HTTPS HTTP/1.1 request sends Save-Data on. The response leaves Save-Data off. An HTTPS HTTP/1.1 response keeps Permissions-Policy camera=(). The request leaves Permissions-Policy off. An HTTPS HTTP/1.1 response keeps Accept-CH Sec-CH-UA. The request leaves Accept-CH and Sec-CH-UA off. An HTTPS HTTP/1.1 response keeps Cross-Origin-Embedder-Policy require-corp. The request leaves Cross-Origin-Embedder-Policy and Origin off. An HTTPS HTTP/1.1 410 returns the body gone. Location stays unset. The request stays GET /hello. An HTTPS HTTP/1.1 response keeps Content-Security-Policy default-src 'none'. The request leaves Content-Security-Policy off. An HTTPS HTTP/1.1 response keeps Clear-Site-Data "cache". The request leaves Clear-Site-Data off. An HTTPS HTTP/1.1 response keeps Timing-Allow-Origin *. Server-Timing stays off. The request leaves Timing-Allow-Origin off. An HTTPS HTTP/1.1 response keeps Origin-Agent-Cluster ?1. The request leaves Origin-Agent-Cluster and Origin off. An HTTPS HTTP/1.1 response keeps X-DNS-Prefetch-Control off. The request leaves X-DNS-Prefetch-Control off. An HTTPS HTTP/1.1 request sends DNT 1. The response leaves DNT and Tk off. An HTTPS HTTP/1.1 response keeps Accept-Post application/json. The request leaves Accept-Post off. An HTTPS HTTP/1.1 response keeps Service-Worker-Allowed /. The request leaves Service-Worker-Allowed off. An HTTPS HTTP/1.1 response keeps Supports-Loading-Mode credentialed-prerender. The request leaves Supports-Loading-Mode off. An HTTPS HTTP/1.1 response keeps X-Robots-Tag noindex. The request leaves X-Robots-Tag off. An HTTPS HTTP/1.1 request sends Sec-Fetch-Dest document. Sec-Fetch-Mode and Sec-Fetch-Site stay off. The response leaves Sec-Fetch-Dest off. An HTTPS HTTP/1.1 response keeps Reporting-Endpoints default="https://example.test/reports". Report-To stays off. The request leaves Reporting-Endpoints off. An HTTPS HTTP/1.1 response keeps Refresh 5. Location stays unset. The request leaves Refresh off. An HTTPS HTTP/1.1 response keeps Document-Policy force-load-at-top. The request leaves Document-Policy and Require-Document-Policy off. An HTTPS HTTP/1.1 request sends Sec-CH-Prefers-Color-Scheme dark. Sec-CH-Prefers-Reduced-Motion stays off. The response leaves Sec-CH-Prefers-Color-Scheme off. An HTTPS HTTP/1.1 response keeps X-XSS-Protection 0. The request leaves X-XSS-Protection off. An HTTPS HTTP/1.1 response keeps X-Permitted-Cross-Domain-Policies none. The request leaves X-Permitted-Cross-Domain-Policies off. An HTTPS HTTP/1.1 response keeps X-Download-Options noopen. The request leaves X-Download-Options off. An HTTPS HTTP/1.1 request sends Want-Digest sha-256. Content-Digest stays off the response. The request leaves Content-Digest off. An HTTPS HTTP/1.1 response keeps Sunset Sun, 06 Nov 1994 08:49:37 GMT. Date stays unset. The request leaves Sunset off. An HTTPS HTTP/1.1 request sends A-IM identity. IM stays off the response. The request leaves IM off. An HTTPS HTTP/1.1 request sends Upgrade-Insecure-Requests 1. Upgrade stays off the response. The request leaves Upgrade off. An HTTPS HTTP/1.1 response keeps Cross-Origin-Opener-Policy same-origin. Cross-Origin-Embedder-Policy stays off. The request leaves Cross-Origin-Opener-Policy and Origin off. An HTTPS HTTP/1.1 response keeps CDN-Cache-Control no-store. Cache-Control stays unset. The request leaves CDN-Cache-Control and Cache-Control off. An HTTPS HTTP/1.1 response keeps Access-Control-Allow-Methods GET. Access-Control-Allow-Origin stays off. The request leaves Access-Control-Allow-Methods and Origin off. An HTTPS HTTP/1.1 response keeps X-UA-Compatible IE=edge. The request leaves X-UA-Compatible off. An HTTPS HTTP/1.1 request sends ECT 4g. RTT and Downlink stay off. The response leaves ECT off. An HTTPS HTTP/1.1 request sends Service-Worker script. Service-Worker-Allowed stays off the response. The request leaves Service-Worker-Allowed off.
/// One connection is reused for an authority up to the peer's initial bidirectional stream limit (capped at 100 concurrent request streams), the idle timeout, or the connection lifetime.
/// A further request opens another connection, up to <see cref="MaxConnectionsPerServer"/>.
/// A GOAWAY on the peer's control stream stops new requests on that connection and closes it once nothing is in flight.
/// The dynamic table is capped at 4096 bytes. A request inserts a field that is not in the static table when the peer allows a dynamic table and at least one blocked stream. A peer insert is decoded.
/// A failed HTTP/3 connect, before any request byte, falls back to the adapter when the request allows a lower version, and when an Alt-Svc upgrade fails.
/// When <see cref="EnableAltSvc"/> is set, a later request that allows a higher version uses HTTP/3 after <c>Alt-Svc: h3</c> from the same origin.
/// The cache holds 256 origins. A further origin drops expired entries, then replaces the cache when every entry is still live. An entry ends when its <c>ma</c> elapses. A missing <c>ma</c> lasts 24 hours. <c>ma=0</c> and <c>clear</c> drop the entry. In one header, clear followed by h3 keeps the advertised port, and h3 followed by clear drops the entry. An authority with a host and no port uses 443. An IPv6 authority in brackets matches the origin, and a different address leaves the entry in place. A different host is ignored.
/// <see cref="SslClientAuthenticationOptions.TargetHost"/> is the name sent on the handshake, including HTTP/3. The connection still goes to the URI host.
/// <see cref="SslClientAuthenticationOptions.EnabledSslProtocols"/> offers TLS 1.3 and modern AEAD TLS 1.2. <c>SslProtocols.None</c> offers both. TLS 1.0 and TLS 1.1 are rejected before the request is sent. A <see cref="SslClientAuthenticationOptions.TargetHost"/> that is empty sends the URI host on an HTTP/3 handshake, on an HTTP/1.1 handshake, and on an HTTP/2 handshake. Assigning null to <see cref="SslOptions"/> is rejected.
/// <see cref="AutomaticDecompression"/> gzip decodes an HTTPS HTTP/1.1 response. Deflate decodes an HTTPS HTTP/1.1 response. Gzip, deflate, and brotli decode an HTTP/3 response when <see cref="AutomaticDecompression"/> includes them. Content-Encoding and Content-Length are removed.
/// <see cref="QuicOptions"/>.<see cref="ManagedQuicClientConnectionOptions.LocalEndPoint"/> is the local UDP address of an HTTP/3 connection.
/// When <see cref="ConnectTimeout"/> is infinite, <see cref="ManagedQuicClientConnectionOptions.HandshakeTimeout"/> stops a silent HTTP/3 handshake.
/// </remarks>
public sealed class TitaniumHttpHandler : HttpMessageHandler
{
    private const int MaxAuthorities = 256;
    private const string FipsRefusal =
        "The managed TLS stack is disabled while FIPS mode is on. Set TlsStreamOptions.AllowManagedStackUnderFips or TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1.";

    /// <summary>Marks an inner request whose connect callback must authenticate a managed TLS stream.</summary>
    internal static readonly HttpRequestOptionsKey<bool> ManagedTlsOption = new("Titanium.Net.Http.ManagedTls");

    /// <summary>The caller URI a pooled inner request was last prepared for. A mismatch fills the message again.</summary>
    private static readonly HttpRequestOptionsKey<Uri> PreparedOriginOption = new("Titanium.Net.Http.PreparedOrigin");

    private static readonly Uri UnpreparedOrigin = new("http://127.0.0.1/");

    private readonly SocketsHttpHandler _sockets = new();
    private readonly HttpMessageInvoker _inner;
    private readonly Http3Pool _pool = new();
    private readonly Http2Pool _h2Pool = new();
    private readonly ConcurrentDictionary<string, AlpnEntry> _alpn = new();
    private readonly AltSvcCache _alt = new();
    private SslClientAuthenticationOptions _sslOptions = new();
    private int _disposeOnce;

    /// <summary>
    /// Tickets this handler's managed handshakes may resume, one per origin. Created on the first handshake
    /// rather than in the constructor so a handler that only ever speaks cleartext allocates nothing.
    /// </summary>
    private MemoryTlsSessionCache? _sessions;

    /// <summary>Creates a handler. The inner handler's connect callback owns the managed TLS stream.</summary>
    public TitaniumHttpHandler()
    {
        // The HTTP/3 codec stays referenced for the client that follows this adapter.
        _ = typeof(Http3FrameCodec).Assembly;
        _sockets.ConnectCallback = ConnectAsync;
        _sockets.AllowAutoRedirect = false;
        _inner = new HttpMessageInvoker(_sockets, disposeHandler: false);
    }

    /// <summary>HTTP/3 connections kept for reuse. Internal so the HTTP/3 client can rent one.</summary>
    internal Http3Pool Pool => _pool;

    /// <summary>HTTP/2 connections kept for reuse. Internal so the HTTP/2 client can rent one.</summary>
    internal Http2Pool Http2Pool => _h2Pool;

    /// <summary>The resumption cache the HTTP/2 client shares.</summary>
    internal MemoryTlsSessionCache? SessionsForClient => Sessions;

    /// <summary>Copies the handler's TLS options for an HTTP/2 handshake.</summary>
    internal SslClientAuthenticationOptions BuildClientSslOptions(string host, List<SslApplicationProtocol> protocols) =>
        CopySslOptions(_sslOptions, host, AllowTlsResume, protocols);

    /// <summary>Records the ALPN protocol selected for an authority.</summary>
    internal void RememberProtocol(Uri? uri, SslApplicationProtocol protocol) => Remember(AuthorityKey(uri), protocol);

    /// <summary>Retires pooled HTTP/2 connections for an authority before a downgrade retry.</summary>
    internal void RetireHttp2(Uri? uri) => _h2Pool.Retire(uri);

    /// <summary>Gets or sets the TLS options copied onto each managed handshake. The handler chooses ALPN. A certificate in <see cref="SslClientAuthenticationOptions.ClientCertificates"/> is presented when the server asks for one. <see cref="SslClientAuthenticationOptions.LocalCertificateSelectionCallback"/> chooses which certificate is presented. A certificate without a private key is skipped. <see cref="SslClientAuthenticationOptions.TargetHost"/> is the name sent on the handshake, including HTTP/3. The connection still goes to the URI host. <see cref="SslClientAuthenticationOptions.EnabledSslProtocols"/> offers TLS 1.3 and modern AEAD TLS 1.2. <c>SslProtocols.None</c> offers both. TLS 1.0 and TLS 1.1 are rejected before the request is sent. A <see cref="SslClientAuthenticationOptions.TargetHost"/> that is empty sends the URI host on an HTTP/3 handshake, on an HTTP/1.1 handshake, and on an HTTP/2 handshake. Assigning null to <see cref="SslOptions"/> is rejected.</summary>
    public SslClientAuthenticationOptions SslOptions
    {
        get => _sslOptions;
        set => _sslOptions = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>Gets or sets the fingerprint profile passed to <see cref="TlsStream"/> and to the managed QUIC handshake. Null uses the built-in hello. A profile replaces the TCP ClientHello, and that hello's JA4 matches the profile for the same server name and ALPN. Over QUIC the same profile is adapted to the datagram transport, so the HTTP/3 ClientHello keeps its shape.</summary>
    public TlsFingerprintProfile? FingerprintProfile { get; set; }

    /// <summary>Gets or sets the QUIC options used for an HTTP/3 connection. Null uses the defaults. <see cref="ManagedQuicClientConnectionOptions.LocalEndPoint"/> is the local UDP address. When <see cref="ConnectTimeout"/> is infinite, <see cref="ManagedQuicClientConnectionOptions.HandshakeTimeout"/> stops a silent handshake.</summary>
    public ManagedQuicClientConnectionOptions? QuicOptions { get; set; }

    /// <summary>
    /// Gets or sets whether a later request that allows a higher version uses HTTP/3 after <c>Alt-Svc: h3</c> from the same origin.
    /// The cache holds 256 origins. A further origin drops expired entries, then replaces the cache when every entry is still live. An entry is dropped when its <c>ma</c> elapses. The next request stays on HTTP/1.1. A missing <c>ma</c> lasts 24 hours, and the next request uses HTTP/3. In one header, clear followed by h3 uses the advertised port, and h3 followed by clear drops the entry. An authority with a host and no port uses 443. An IPv6 authority in brackets matches the origin, and a different address leaves the entry in place.
    /// </summary>
    public bool EnableAltSvc { get; set; }

    /// <summary>
    /// Gets or sets whether <see cref="SendAsync"/> may run while FIPS mode is on.
    /// The environment variable <c>TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1</c> allows it as well.
    /// </summary>
    public bool AllowManagedStackUnderFips { get; set; }

    /// <summary>
    /// Gets or sets which algorithms the managed TLS and QUIC handshakes may offer or select.
    /// <see cref="TlsAlgorithmPolicy.Default"/> keeps the ordinary set.
    /// <see cref="TlsAlgorithmPolicy.FipsApprovedOnly"/> offers AES-GCM, NIST P-256 and P-384, and the
    /// approved ECDSA and RSA-PSS schemes, and fails closed when the server offers only a non-FIPS cipher
    /// or group or a protocol older than TLS 1.2. When the operating system reports FIPS mode on, the
    /// handshake already uses the approved set.
    /// </summary>
    public TlsAlgorithmPolicy AlgorithmPolicy { get; set; }

    /// <summary>
    /// Gets or sets an explicit TLS cipher suite id list for the managed handshake. Null keeps the
    /// engine defaults. Used by the benchmark harness to offer only one TLS 1.2 cipher on platforms
    /// without a BCL cipher suite policy.
    /// </summary>
    internal ushort[]? TlsCipherSuites { get; set; }

    /// <summary>
    /// Gets or sets whether a managed handshake may resume a TLS 1.3 session ticket this handler stored for
    /// the same origin. True by default, which is what <see cref="SocketsHttpHandler"/> does and what makes a
    /// pooled client cheap: the second and later connections to an origin skip the certificate and the
    /// signature and pay one key exchange instead. <see cref="SslClientAuthenticationOptions.AllowTlsResume"/>
    /// must also be true. The cache holds 32 origins, keeps the newest ticket per
    /// origin, and is owned by this handler, so a ticket never outlives the handler that issued it.
    /// </summary>
    public bool AllowTlsResume { get; set; } = true;

    /// <summary>Gets or sets the proxy forwarded to the inner handler. An exact HTTPS HTTP/3 request with a proxy set fails before a connection is opened. Proxy authentication is left off the CONNECT request and off a cleartext request. <see cref="WebProxy.BypassProxyOnLocal"/> sends an HTTPS request for a loopback origin to that origin. A <see cref="WebProxy.BypassList"/> entry that matches the origin does the same while local bypass is off. An entry that does not match still opens a CONNECT tunnel. A cleartext POST sends its body to the proxy. The origin is not contacted. An HTTPS POST sends its body through the CONNECT tunnel. The proxy sees only CONNECT and Host. An HTTPS request through the proxy delivers a caller header to the origin. The CONNECT request leaves that header off. A CONNECT response that includes extra headers still opens the tunnel. A second HTTPS request to the same origin reuses that tunnel. A short pooled connection lifetime opens another CONNECT tunnel for the next HTTPS request. A short idle timeout leaves that tunnel in place. One connection per server keeps a second in-flight HTTPS request on that tunnel. A second origin waits while that request is still outstanding. An HTTP/2 upload of one mebibyte and the download that follows match their hashes. An Alt-Svc entry ends when its ma elapses, and the next request stays on HTTP/1.1. A missing ma lasts 24 hours, and the next request uses HTTP/3. The cache holds 256 origins. A further origin drops expired entries, then replaces the cache when every entry is still live. A 302 with no Location is returned, and the origin is contacted once. In one Alt-Svc header, clear followed by h3 uses the advertised port, and h3 followed by clear drops the entry. An authority with a host and no port uses 443. An IPv6 authority in brackets matches the origin, and a different address leaves the entry in place. A Set-Cookie path limits where that cookie is sent later. A relative Location is resolved against the request path. Disposing the handler again is safe. A later request is rejected, and the origin is not contacted again. An expired Set-Cookie drops the stored cookie, and the next request leaves it off. An exact HTTP/1.0 request is sent as HTTP/1.1. The caller's request version stays 1.0. An HTTP/1.0 request that allows a higher version uses HTTP/2 when the server selects it, and the caller's request version stays 1.0. An HTTPS HTTP/1.1 request with Expect: 100-continue delivers that header and its body. An unseekable HTTPS HTTP/1.1 POST is sent with Content-Length. Transfer-Encoding is left off. With automatic redirects off, that POST uses Transfer-Encoding: chunked and leaves Content-Length off. Deflate decodes an HTTPS HTTP/1.1 response. An HTTPS request to an IPv6 loopback origin reaches that origin and sends Host with the bracketed address and port. A CONNECT tunnel to that origin uses the same bracketed authority. The request inside the tunnel is the absolute http URI. An HTTPS request to an IPv6 address on the default port sends Host in brackets. An international host on that port is sent as punycode. User information in an HTTPS URI stays off the request. Host is the address and port. A cleartext request through a proxy leaves that user info off the absolute URI. The origin is not contacted. An HTTP/3 request to an IPv6 origin sends :authority in brackets. User info stays off that field. An HTTP/3 GET sends :scheme https and the request path. An HTTP/2 GET sends :scheme http, the path, and the address and port as :authority. A fragment on an HTTP/2 request stays off :path. The query stays on that path. A percent-encoded HTTP/2 path and query stay encoded. An HTTPS HTTP/1.1 request keeps that encoding on the request line. A plus in an HTTPS HTTP/1.1 query stays a plus, and %2B stays encoded. A non-ASCII character in an HTTPS HTTP/1.1 path is sent as UTF-8 percent-encoding. An HTTPS HTTP/1.1 request sends a custom method as written. An HTTPS HTTP/1.1 GET sends its body with Content-Length. An HTTPS HTTP/1.1 caller header keeps the case of its name. An empty HTTPS HTTP/1.1 POST sends Content-Length 0 and no body. An HTTPS HTTP/1.1 request sends Connection: close, Upgrade: websocket, Keep-Alive: timeout=5, and Proxy-Connection: keep-alive. An HTTPS HTTP/1.1 request sends Connection: close, x-trace and still sends the named X-Trace header. An HTTPS HTTP/1.1 200 Fine response keeps the reason phrase Fine. An HTTPS HTTP/1.1 response keeps every value of a repeated header. An HTTPS HTTP/1.1 response Content-Type text/plain is available on the response content headers. An HTTPS HTTP/1.1 response header keeps the case of its name. An HTTPS HTTP/1.1 chunked response returns the decoded body and reports Content-Length 2. An HTTPS HTTP/1.1 response with no length returns the body after the TLS close and reports Content-Length 2. An HTTPS HTTP/1.1 response keeps an empty X-Trace value. An HTTPS HTTP/1.1 response trims spaces around a header value. X-Trace is one. An HTTPS HTTP/1.1 request leaves a fragment off the request line. The line is GET /hello?x=1 and the fragment stays #section. An HTTPS HTTP/1.1 response Content-Length is available on the response content headers. The length is 5 and the body is hello. An HTTPS HTTP/1.1 response Content-Type charset is utf-8. The media type stays text/plain. An HTTPS HTTP/1.1 request keeps spaces in a caller header. X-Trace is sent with three spaces before one and one space after it. An HTTPS HTTP/1.1 request sends an empty caller header. The line is X-Trace followed by a colon and a space. An HTTPS HTTP/1.1 request leaves User-Agent off. An HTTPS HTTP/1.1 request sends a caller User-Agent as User-Agent: Titanium. An HTTPS HTTP/1.1 request that receives HTTP/1.0 reports version 1.0. An HTTPS HTTP/1.1 chunked response joins its chunks. The body is abc and Content-Length is 3. An HTTPS HTTP/1.1 chunked response reads a hexadecimal chunk size. A size of a returns 0123456789 and Content-Length is 10. An HTTPS HTTP/1.1 chunked response ignores a chunk extension. A size of 2;ext=1 returns ok and Content-Length is 2. An HTTPS HTTP/1.1 response keeps a comma inside one header value. X-Trace is one, two. An HTTPS HTTP/1.1 request keeps a comma inside one caller header. The line is X-Trace: one, two. An HTTPS HTTP/1.1 response reorders Cache-Control. no-cache, no-store is exposed as no-store, no-cache. An HTTPS HTTP/1.1 response exposes an ETag. The tag is "abc". An HTTPS HTTP/1.1 response with Connection: close opens another connection for the next request. An HTTPS HTTP/1.1 304 returns an empty body. The server sent Content-Length 4. An HTTPS HTTP/1.1 201 returns its body and keeps Location. The request stays on /hello. An unsolicited HTTPS HTTP/1.1 100 Continue is not the response. The caller sees 200 and the body ok. An HTTPS HTTP/1.1 401 returns its body and WWW-Authenticate. The challenge is Basic realm="origin". The request does not send Authorization. An HTTPS HTTP/1.1 response Date is the parsed instant. Sun, 06 Nov 1994 08:49:37 GMT is 1994-11-06 08:49:37Z. An HTTPS HTTP/1.1 response with Content-Encoding identity leaves the body unchanged. The encoding stays identity. An HTTPS HTTP/1.1 206 returns the partial body. Content-Range is bytes 0-4/10. An HTTPS HTTP/1.1 response Retry-After of 120 is a two-minute delta. An HTTPS HTTP/1.1 request leaves Accept off. An HTTPS HTTP/1.1 405 returns its body and Allow. Allow is GET, HEAD. The request stays POST /hello. An HTTPS HTTP/1.1 response Content-Disposition attachment keeps the file name report.txt. An HTTPS HTTP/1.1 request sends If-None-Match: "abc". An HTTPS HTTP/1.1 request sends Range: bytes=0-4. An HTTPS HTTP/1.1 417 is returned. The request carries Expect: 100-continue and the body is not in that header block. An exact HTTPS HTTP/1.0 request is sent as HTTP/1.1. The caller's version stays 1.0. An HTTPS HTTP/1.1 500 returns its body. The body is down. The request stays GET /hello. An HTTPS HTTP/1.1 response Last-Modified is the parsed instant. Sun, 06 Nov 1994 08:49:37 GMT is 1994-11-06 08:49:37Z. Date stays unset. An HTTPS HTTP/1.1 response Age of 30 is a thirty-second delta. An HTTPS HTTP/1.1 response Server origin/1.0 stays origin/1.0. An HTTPS HTTP/1.1 request sends Referer: https://example.test/from. An HTTPS HTTP/1.1 response Content-Language en stays en. An HTTPS HTTP/1.1 request sends From: ada@example.test. An HTTPS HTTP/1.1 response Vary Accept stays Accept. An HTTPS HTTP/1.1 response Via 1.1 edge stays 1.1 edge. An HTTPS HTTP/1.1 response Content-Location /report stays relative. The caller scheme stays https. An HTTPS HTTP/1.1 response Warning stays 199 - "stale". An HTTPS HTTP/1.1 TRACE sends Max-Forwards: 4. An HTTPS HTTP/1.1 request sends a caller Proxy-Authorization: Basic dTpw. An HTTPS HTTP/1.1 response Pragma no-cache stays no-cache. Cache-Control stays unset. An HTTPS HTTP/1.1 request sends a caller Accept: text/plain. An HTTPS HTTP/1.1 request sends If-Match: "abc". An HTTPS HTTP/1.1 gzip body stays compressed when decompression is off. Content-Encoding stays gzip. Accept-Encoding stays off. An HTTPS HTTP/1.1 response Expires is the parsed instant. Sun, 06 Nov 1994 08:49:37 GMT is 1994-11-06 08:49:37Z. Date and Last-Modified stay unset. An HTTPS HTTP/1.1 response Content-Location https://example.test/report stays that absolute URI. The caller scheme stays https. An HTTPS HTTP/1.1 request sends Accept-Language: en. An HTTPS HTTP/1.1 request sends If-Modified-Since: Sun, 06 Nov 1994 08:49:37 GMT. An HTTPS HTTP/1.1 502 returns its body. The body is miss. The request stays GET /hello. An HTTPS HTTP/1.1 response keeps the Link target /style.css with rel stylesheet. An HTTPS HTTP/1.1 request sends TE: trailers. An HTTPS HTTP/1.1 response keeps Upgrade websocket when the caller left it off the request. An HTTPS HTTP/1.1 deflate body stays compressed when decompression is off. Content-Encoding stays deflate. Accept-Encoding stays off. An HTTPS HTTP/1.1 request sends Accept-Charset: utf-8. An HTTPS HTTP/1.1 407 returns the body no and Proxy-Authenticate Basic realm="proxy". The request leaves Proxy-Authorization off. An HTTPS HTTP/1.1 request sends If-Unmodified-Since: Sun, 06 Nov 1994 08:49:37 GMT and leaves If-Modified-Since off. An HTTPS HTTP/1.1 response keeps Accept-Ranges bytes. The request leaves Range off. An HTTPS HTTP/1.1 request sends Forwarded: for=192.0.2.43 and leaves Via off. An HTTPS HTTP/1.1 response keeps Access-Control-Allow-Origin https://example.test. The request leaves Origin off. An HTTPS HTTP/1.1 412 returns the body no. The request leaves If-Match and If-Unmodified-Since off. An HTTPS HTTP/1.1 request sends Prefer: return=minimal and leaves Preference-Applied off. An HTTPS HTTP/1.1 Retry-After HTTP-date is 1994-11-06 08:49:37Z. The delta stays unset. The Date header stays unset. An HTTPS HTTP/1.1 response keeps Content-Disposition filename* UTF-8''report%20name.txt as the decoded name report name.txt. The plain file name stays unset. The request leaves Content-Disposition off. An HTTPS HTTP/1.1 response keeps a weak ETag. The tag stays the quoted tag abc and the validator stays weak. The request leaves If-None-Match and If-Match off. An HTTPS HTTP/1.1 response keeps Preference-Applied return=minimal when the caller left Prefer off the request. An HTTPS HTTP/1.1 request sends If-Range with the quoted tag abc and leaves Range off. An HTTPS HTTP/1.1 503 returns the body busy. Retry-After stays unset. The request stays GET /hello. An HTTPS HTTP/1.1 response keeps Accept-Patch application/merge-patch+json. The request leaves Accept-Patch off. An HTTPS HTTP/1.1 request sends Origin https://example.test. The response leaves Access-Control-Allow-Origin off. An HTTPS HTTP/1.1 Cache-Control max-age=60 is a sixty-second max age. No-cache and no-store stay off. Pragma stays empty. The request leaves Cache-Control off. An HTTPS HTTP/1.1 response keeps Content-MD5 REvLOj/Pg4kpbElGfyfh1g==. The request leaves Content-MD5 off. An HTTPS HTTP/1.1 response keeps X-Content-Type-Options nosniff. Content-Type stays unset. The request leaves X-Content-Type-Options off. An HTTPS HTTP/1.1 504 returns the body late. Retry-After stays unset. The request stays GET /hello. An HTTPS HTTP/1.1 response keeps Server-Timing app;dur=12. The request leaves Server-Timing off. An HTTPS HTTP/1.1 request sends Priority u=1. The response leaves Priority off. An HTTPS HTTP/1.1 request sends Cache-Control no-cache and leaves no-store off. The response leaves Cache-Control off. Pragma stays empty. An HTTPS HTTP/1.1 response keeps Referrer-Policy no-referrer. The request leaves Referer and Referrer-Policy off. An HTTPS HTTP/1.1 409 returns the body clash. The request stays GET /hello. An HTTPS HTTP/1.1 response keeps X-Frame-Options DENY. The request leaves X-Frame-Options off. An HTTPS HTTP/1.1 response keeps Strict-Transport-Security max-age=31536000. Cache-Control stays unset. The request leaves Strict-Transport-Security off. An HTTPS HTTP/1.1 request sends Save-Data on. The response leaves Save-Data off. An HTTPS HTTP/1.1 response keeps Permissions-Policy camera=(). The request leaves Permissions-Policy off. An HTTPS HTTP/1.1 response keeps Accept-CH Sec-CH-UA. The request leaves Accept-CH and Sec-CH-UA off. An HTTPS HTTP/1.1 response keeps Cross-Origin-Embedder-Policy require-corp. The request leaves Cross-Origin-Embedder-Policy and Origin off. An HTTPS HTTP/1.1 410 returns the body gone. Location stays unset. The request stays GET /hello. An HTTPS HTTP/1.1 response keeps Content-Security-Policy default-src 'none'. The request leaves Content-Security-Policy off. An HTTPS HTTP/1.1 response keeps Clear-Site-Data "cache". The request leaves Clear-Site-Data off. An HTTPS HTTP/1.1 response keeps Timing-Allow-Origin *. Server-Timing stays off. The request leaves Timing-Allow-Origin off. An HTTPS HTTP/1.1 response keeps Origin-Agent-Cluster ?1. The request leaves Origin-Agent-Cluster and Origin off. An HTTPS HTTP/1.1 response keeps X-DNS-Prefetch-Control off. The request leaves X-DNS-Prefetch-Control off. An HTTPS HTTP/1.1 request sends DNT 1. The response leaves DNT and Tk off. An HTTPS HTTP/1.1 response keeps Accept-Post application/json. The request leaves Accept-Post off. An HTTPS HTTP/1.1 response keeps Service-Worker-Allowed /. The request leaves Service-Worker-Allowed off. An HTTPS HTTP/1.1 response keeps Supports-Loading-Mode credentialed-prerender. The request leaves Supports-Loading-Mode off. An HTTPS HTTP/1.1 response keeps X-Robots-Tag noindex. The request leaves X-Robots-Tag off. An HTTPS HTTP/1.1 request sends Sec-Fetch-Dest document. Sec-Fetch-Mode and Sec-Fetch-Site stay off. The response leaves Sec-Fetch-Dest off. An HTTPS HTTP/1.1 response keeps Reporting-Endpoints default="https://example.test/reports". Report-To stays off. The request leaves Reporting-Endpoints off. An HTTPS HTTP/1.1 response keeps Refresh 5. Location stays unset. The request leaves Refresh off. An HTTPS HTTP/1.1 response keeps Document-Policy force-load-at-top. The request leaves Document-Policy and Require-Document-Policy off. An HTTPS HTTP/1.1 request sends Sec-CH-Prefers-Color-Scheme dark. Sec-CH-Prefers-Reduced-Motion stays off. The response leaves Sec-CH-Prefers-Color-Scheme off. An HTTPS HTTP/1.1 response keeps X-XSS-Protection 0. The request leaves X-XSS-Protection off. An HTTPS HTTP/1.1 response keeps X-Permitted-Cross-Domain-Policies none. The request leaves X-Permitted-Cross-Domain-Policies off. An HTTPS HTTP/1.1 response keeps X-Download-Options noopen. The request leaves X-Download-Options off. An HTTPS HTTP/1.1 request sends Want-Digest sha-256. Content-Digest stays off the response. The request leaves Content-Digest off. An HTTPS HTTP/1.1 response keeps Sunset Sun, 06 Nov 1994 08:49:37 GMT. Date stays unset. The request leaves Sunset off. An HTTPS HTTP/1.1 request sends A-IM identity. IM stays off the response. The request leaves IM off. An HTTPS HTTP/1.1 request sends Upgrade-Insecure-Requests 1. Upgrade stays off the response. The request leaves Upgrade off. An HTTPS HTTP/1.1 response keeps Cross-Origin-Opener-Policy same-origin. Cross-Origin-Embedder-Policy stays off. The request leaves Cross-Origin-Opener-Policy and Origin off. An HTTPS HTTP/1.1 response keeps CDN-Cache-Control no-store. Cache-Control stays unset. The request leaves CDN-Cache-Control and Cache-Control off. An HTTPS HTTP/1.1 response keeps Access-Control-Allow-Methods GET. Access-Control-Allow-Origin stays off. The request leaves Access-Control-Allow-Methods and Origin off. An HTTPS HTTP/1.1 response keeps X-UA-Compatible IE=edge. The request leaves X-UA-Compatible off. An HTTPS HTTP/1.1 request sends ECT 4g. RTT and Downlink stay off. The response leaves ECT off. An HTTPS HTTP/1.1 request sends Service-Worker script. Service-Worker-Allowed stays off the response. The request leaves Service-Worker-Allowed off.</summary>
    public IWebProxy? Proxy
    {
        get => _sockets.Proxy;
        set => _sockets.Proxy = value;
    }

    /// <summary>Gets or sets whether the inner handler uses <see cref="Proxy"/>. False sends an exact HTTPS HTTP/2 request to the origin while a proxy is set.</summary>
    public bool UseProxy
    {
        get => _sockets.UseProxy;
        set => _sockets.UseProxy = value;
    }

    /// <summary>Gets or sets the cookie container forwarded to the inner handler. A direct HTTP/3 request leaves it unchanged. An HTTPS HTTP/1.1 request sends a stored cookie, and a <c>Set-Cookie</c> on that response is stored. A <c>Set-Cookie</c> path limits where that cookie is sent later. An expired <c>Set-Cookie</c> drops the stored cookie, and the next request leaves it off. An HTTPS HTTP/2 request sends a stored cookie, and a <c>Set-Cookie</c> on that response is stored. <see cref="UseCookies"/> false leaves that stored cookie off the request, and <c>Set-Cookie</c> stays out of the container.</summary>
    public CookieContainer? CookieContainer
    {
        get => _sockets.CookieContainer;
        set => _sockets.CookieContainer = value;
    }

    /// <summary>Gets or sets whether the inner handler sends cookies. False leaves a stored cookie off an HTTPS HTTP/1.1 request and off an HTTPS HTTP/2 request, and <c>Set-Cookie</c> stays out of the container.</summary>
    public bool UseCookies
    {
        get => _sockets.UseCookies;
        set => _sockets.UseCookies = value;
    }

    /// <summary>
    /// Gets or sets whether a 3xx response is followed.
    /// Each hop is sent through this handler, so an https Location stays on the managed stream.
    /// A 302 with no Location is returned, and the origin is contacted once.
    /// A relative Location is resolved against the request path.
    /// With redirects off, an unseekable HTTPS HTTP/1.1 POST uses chunked transfer encoding and leaves Content-Length off.
    /// </summary>
    public bool AllowAutoRedirect { get; set; } = true;

    /// <summary>Gets or sets how many redirects this handler follows, including an HTTP/3 chain.</summary>
    public int MaxAutomaticRedirections
    {
        get => _sockets.MaxAutomaticRedirections;
        set => _sockets.MaxAutomaticRedirections = value;
    }

    /// <summary>Gets or sets the decompression methods forwarded to the inner handler. Gzip decodes an HTTPS HTTP/1.1 response. Deflate decodes an HTTPS HTTP/1.1 response. Gzip, deflate, and brotli decode an HTTP/3 response.</summary>
    public DecompressionMethods AutomaticDecompression
    {
        get => _sockets.AutomaticDecompression;
        set => _sockets.AutomaticDecompression = value;
    }

    /// <summary>Gets or sets how long the inner handler keeps a pooled connection. A short lifetime opens another CONNECT tunnel for the next HTTPS request.</summary>
    public TimeSpan PooledConnectionLifetime
    {
        get => _sockets.PooledConnectionLifetime;
        set => _sockets.PooledConnectionLifetime = value;
    }

    /// <summary>Gets or sets how long the inner handler keeps an idle pooled connection. A short idle timeout leaves a CONNECT tunnel in place.</summary>
    public TimeSpan PooledConnectionIdleTimeout
    {
        get => _sockets.PooledConnectionIdleTimeout;
        set => _sockets.PooledConnectionIdleTimeout = value;
    }

    /// <summary>Gets or sets how many connections the inner handler opens to one server. One connection keeps a second in-flight HTTPS request on the same CONNECT tunnel. A second origin waits while that request is still outstanding.</summary>
    public int MaxConnectionsPerServer
    {
        get => _sockets.MaxConnectionsPerServer;
        set => _sockets.MaxConnectionsPerServer = value;
    }

    /// <summary>Gets or sets how long a TCP connect, the managed TLS handshake, and an HTTP/3 handshake may take. A silent TCP peer stops an HTTP/2 request within that budget. The default matches the inner handler.</summary>
    public TimeSpan ConnectTimeout
    {
        get => _sockets.ConnectTimeout;
        set => _sockets.ConnectTimeout = value;
    }

    /// <summary>Gets or sets whether additional HTTP/2 connections may open to one server after every existing connection reaches its stream limit. The default is false.</summary>
    public bool EnableMultipleHttp2Connections
    {
        get => _sockets.EnableMultipleHttp2Connections;
        set => _sockets.EnableMultipleHttp2Connections = value;
    }

    /// <summary>Gets or sets whether additional HTTP/3 connections may open to one server after every existing connection reaches its stream limit. The default is false.</summary>
    public bool EnableMultipleHttp3Connections
    {
        get => _sockets.EnableMultipleHttp3Connections;
        set => _sockets.EnableMultipleHttp3Connections = value;
    }

    /// <summary>Gets or sets the delay before a keep-alive ping is sent on an idle connection. The default is <see cref="Timeout.InfiniteTimeSpan"/>.</summary>
    public TimeSpan KeepAlivePingDelay
    {
        get => _sockets.KeepAlivePingDelay;
        set => _sockets.KeepAlivePingDelay = value;
    }

    /// <summary>Gets or sets how long a connection waits for a keep-alive ping response before it is closed. The default is 20 seconds.</summary>
    public TimeSpan KeepAlivePingTimeout
    {
        get => _sockets.KeepAlivePingTimeout;
        set => _sockets.KeepAlivePingTimeout = value;
    }

    /// <summary>Gets or sets when the inner handler sends keep-alive pings. The default is <see cref="HttpKeepAlivePingPolicy.Always"/>.</summary>
    public HttpKeepAlivePingPolicy KeepAlivePingPolicy
    {
        get => _sockets.KeepAlivePingPolicy;
        set => _sockets.KeepAlivePingPolicy = value;
    }

    /// <summary>Gets or sets how long a request with <c>Expect: 100-continue</c> waits for the interim response. The default is 1 second.</summary>
    public TimeSpan Expect100ContinueTimeout
    {
        get => _sockets.Expect100ContinueTimeout;
        set => _sockets.Expect100ContinueTimeout = value;
    }

    /// <summary>Gets or sets the maximum response header length, in kilobytes. The default is 64.</summary>
    public int MaxResponseHeadersLength
    {
        get => _sockets.MaxResponseHeadersLength;
        set => _sockets.MaxResponseHeadersLength = value;
    }

    /// <summary>Gets or sets the maximum response body size, in bytes, that the inner handler drains to reuse a connection. The default is 1,048,576 bytes.</summary>
    public int MaxResponseDrainSize
    {
        get => _sockets.MaxResponseDrainSize;
        set => _sockets.MaxResponseDrainSize = value;
    }

    /// <summary>Gets or sets how long the inner handler may spend draining a response body after reading its headers. The default is 2 seconds.</summary>
    public TimeSpan ResponseDrainTimeout
    {
        get => _sockets.ResponseDrainTimeout;
        set => _sockets.ResponseDrainTimeout = value;
    }

    /// <summary>Gets or sets the initial HTTP/2 stream receive window, in bytes. The default is 65,535.</summary>
    public int InitialHttp2StreamWindowSize
    {
        get => _sockets.InitialHttp2StreamWindowSize;
        set => _sockets.InitialHttp2StreamWindowSize = value;
    }

    /// <summary>Gets or sets the credentials used to authenticate the request. The default is null.</summary>
    public ICredentials? Credentials
    {
        get => _sockets.Credentials;
        set => _sockets.Credentials = value;
    }

    /// <summary>Gets or sets the credentials sent to a proxy. The default is null.</summary>
    public ICredentials? DefaultProxyCredentials
    {
        get => _sockets.DefaultProxyCredentials;
        set => _sockets.DefaultProxyCredentials = value;
    }

    /// <summary>Gets or sets whether the inner handler sends an authentication header with every request after a challenge. The default is false.</summary>
    public bool PreAuthenticate
    {
        get => _sockets.PreAuthenticate;
        set => _sockets.PreAuthenticate = value;
    }

    /// <summary>Gets or sets the propagator for distributed tracing headers on inner HTTP/1.1 and HTTP/2 requests. The default is <see cref="DistributedContextPropagator.Current"/>. Null disables propagation.</summary>
    public DistributedContextPropagator? ActivityHeadersPropagator
    {
        get => _sockets.ActivityHeadersPropagator;
        set => _sockets.ActivityHeadersPropagator = value;
    }

    /// <summary>
    /// Builds the request the inner handler sends.
    /// An <c>https</c> URI becomes <c>http</c> with an explicit port, and the managed-TLS option is set.
    /// </summary>
    /// <param name="request">The caller's request. This method does not modify it.</param>
    /// <param name="version">The version the inner handler must use.</param>
    /// <param name="policy">The version policy the inner handler must use.</param>
    /// <returns>The request handed to the inner handler.</returns>
    internal static HttpRequestMessage CreateInnerRequest(HttpRequestMessage request, Version version, HttpVersionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(request);
        return FillInner(new HttpRequestMessage(), request, version, policy);
    }

    private static readonly ConcurrentBag<HttpRequestMessage> InnerPool = new();
    private static int _innerPoolCount;

    private static HttpRequestMessage RentInner(HttpRequestMessage request, Version version, HttpVersionPolicy policy)
    {
        if (!IsHttps(request) || !InnerPool.TryTake(out HttpRequestMessage? inner) || inner is null)
        {
            return CreateInnerRequest(request, version, policy);
        }

        Interlocked.Decrement(ref _innerPoolCount);
        if (request.Content is null
            && request.Headers.NonValidated.Count == 0
            && inner.Content is null
            && inner.Headers.NonValidated.Count == 1
            && inner.Method == request.Method
            && ReferenceEquals(inner.Version, version)
            && inner.VersionPolicy == policy
            && inner.Options.TryGetValue(PreparedOriginOption, out Uri? origin)
            && origin is not null
            && origin.Equals(request.RequestUri))
        {
            return inner;
        }

        inner.Headers.Clear();
        inner.Content = null;
        return FillInner(inner, request, version, policy);
    }

    private static void ReleaseInner(HttpRequestMessage inner, bool https)
    {
        inner.Content = null;
        if (!https)
        {
            inner.Dispose();
            return;
        }

        // A headerless HTTPS send leaves only Host. The next matching request reuses that message.
        if (inner.Headers.NonValidated.Count != 1)
        {
            inner.Headers.Clear();
        }
        if (Interlocked.Increment(ref _innerPoolCount) > 256)
        {
            Interlocked.Decrement(ref _innerPoolCount);
            inner.Dispose();
            return;
        }

        InnerPool.Add(inner);
    }

    private static HttpRequestMessage FillInner(HttpRequestMessage inner, HttpRequestMessage request, Version version, HttpVersionPolicy policy)
    {
        Uri original = request.RequestUri ?? throw new InvalidOperationException("The request URI is required.");
        bool rewritten = string.Equals(original.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal);
        HttpRewrite rewrite = default;
        Uri uri = original;
        if (rewritten)
        {
            rewrite = CachedHttpUri(original);
            uri = rewrite.Uri;
        }

        inner.Method = request.Method;
        inner.RequestUri = uri;
        inner.Version = version;
        inner.VersionPolicy = policy;
        inner.Content = request.Content;
        if (request.Headers.NonValidated.Count > 0)
        {
            foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
            {
                inner.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        if (rewritten)
        {
            string host = string.IsNullOrEmpty(request.Headers.Host) ? rewrite.Host : request.Headers.Host;
            if (!string.Equals(inner.Headers.Host, host, StringComparison.Ordinal))
            {
                inner.Headers.Host = host;
            }

            if (!inner.Options.TryGetValue(ManagedTlsOption, out bool managed) || !managed)
            {
                inner.Options.Set(ManagedTlsOption, true);
            }

            inner.Options.Set(
                PreparedOriginOption,
                request.Content is null && request.Headers.NonValidated.Count == 0 ? original : UnpreparedOrigin);
        }

        return inner;
    }

    private readonly struct HttpRewrite
    {
        internal HttpRewrite(Uri uri, string host)
        {
            Uri = uri;
            Host = host;
        }

        internal Uri Uri { get; }

        internal string Host { get; }
    }

    private static readonly ConcurrentDictionary<Uri, HttpRewrite> HttpUris = new();

    private static HttpRewrite CachedHttpUri(Uri original)
    {
        if (HttpUris.TryGetValue(original, out HttpRewrite found))
        {
            return found;
        }

        UriBuilder builder = new(original)
        {
            Scheme = Uri.UriSchemeHttp,
            Port = original.IsDefaultPort ? 443 : original.Port,
        };
        string host = original.IsDefaultPort ? HostForDefaultPort(original) : original.Authority;
        var created = new HttpRewrite(builder.Uri, host);
        if (HttpUris.Count < 256)
        {
            HttpUris.TryAdd(original, created);
        }

        return created;
    }

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireFips();
        if (NeedsRedirectBuffer(request))
        {
            return SendAfterBufferAsync(request, cancellationToken);
        }

        return SendPrepared(request, cancellationToken);
    }

    private bool NeedsRedirectBuffer(HttpRequestMessage request)
    {
        HttpContent? content = request.Content;
        if (!AllowAutoRedirect || content is null)
        {
            return false;
        }

        if ((request.Method == HttpMethod.Get || request.Method == HttpMethod.Head)
            && content.Headers.ContentLength is 0)
        {
            return false;
        }

        return true;
    }

    private async Task<HttpResponseMessage> SendAfterBufferAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await request.Content!.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);
        return await SendPrepared(request, cancellationToken).ConfigureAwait(false);
    }

    private Task<HttpResponseMessage> SendPrepared(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // An exact-version request has no fallback. Both HTTP/1.1 and HTTP/2 stay on the small send below,
        // which reuses the pooled inner request.
        if (!WantsHttp3(request)
            && !(EnableAltSvc && IsHttps(request) && request.VersionPolicy == HttpVersionPolicy.RequestVersionOrHigher))
        {
            VersionChoice choice = Choose(request);
            if (!choice.CanFallBack)
            {
                return SendPlainAsync(request, choice, cancellationToken);
            }
        }

        return SendAsyncSlow(request, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendPlainAsync(
        HttpRequestMessage request,
        VersionChoice choice,
        CancellationToken cancellationToken)
    {
        if (IsHttps(request) && choice.Version.Major == 2)
        {
            HttpResponseMessage directResponse = await Http2Client.SendAsync(this, request, cancellationToken).ConfigureAwait(false);
            directResponse.RequestMessage = request;
            if (!AllowAutoRedirect || request.RequestUri is null || !IsRedirect(directResponse.StatusCode))
            {
                NoteAltSvc(request, directResponse);
                return directResponse;
            }

            directResponse = await FollowRedirectsAsync(request, directResponse, cancellationToken).ConfigureAwait(false);
            NoteAltSvc(request, directResponse);
            return directResponse;
        }

        HttpRequestMessage innerRequest = RentInner(request, choice.Version, choice.Policy);
        HttpResponseMessage direct;
        try
        {
            direct = await _inner.SendAsync(innerRequest, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseInner(innerRequest, IsHttps(request));
        }

        direct.RequestMessage = request;
        if (!AllowAutoRedirect || request.RequestUri is null || !IsRedirect(direct.StatusCode))
        {
            NoteAltSvc(request, direct);
            return direct;
        }

        direct = await FollowRedirectsAsync(request, direct, cancellationToken).ConfigureAwait(false);
        NoteAltSvc(request, direct);
        return direct;
    }

    private async Task<HttpResponseMessage> SendAsyncSlow(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpResponseMessage response = await SendOnceAsync(request, cancellationToken).ConfigureAwait(false);
        response = await FollowRedirectsAsync(request, response, cancellationToken).ConfigureAwait(false);
        NoteAltSvc(request, response);
        return response;
    }

    private async Task<HttpResponseMessage> SendOnceAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        bool viaAlt = false;
        int? altPort = null;
        if (!WantsHttp3(request)
            && IsHttps(request)
            && EnableAltSvc
            && request.VersionPolicy == HttpVersionPolicy.RequestVersionOrHigher
            && request.RequestUri is Uri origin
            && _alt.TryGet(origin, DateTimeOffset.UtcNow, out int cachedPort))
        {
            viaAlt = true;
            altPort = cachedPort;
        }

        if (ProxyApplies(request.RequestUri))
        {
            // HTTP/3 is UDP to the origin. An HTTP proxy never sees that datagram, so an exact
            // HTTP/3 request fails closed and any other policy stays on the proxied TCP path.
            if (WantsHttp3(request))
            {
                if (request.VersionPolicy == HttpVersionPolicy.RequestVersionExact)
                {
                    throw new NotSupportedException("HTTP/3 over an HTTP proxy is not supported.");
                }

                return await SendCoreAsync(request, HttpVersion.Version11, HttpVersionPolicy.RequestVersionExact, cancellationToken).ConfigureAwait(false);
            }

            viaAlt = false;
        }

        if (WantsHttp3(request) || viaAlt)
        {
            try
            {
                return await Http3Client.SendAsync(this, request, altPort, cancellationToken).ConfigureAwait(false);
            }
            catch (Http3ConnectException) when (viaAlt || request.VersionPolicy == HttpVersionPolicy.RequestVersionOrLower)
            {
                // HTTP/3 was optional. Fall through to the TCP adapter.
            }
        }

        return await SendAdapterAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> FollowRedirectsAsync(
        HttpRequestMessage original,
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (!AllowAutoRedirect || original.RequestUri is null)
        {
            return response;
        }

        HttpRequestMessage current = original;
        HttpRequestMessage? owned = null;
        int left = _sockets.MaxAutomaticRedirections;
        while (IsRedirect(response.StatusCode))
        {
            if (response.Headers.Location is not Uri location)
            {
                break;
            }

            if (left <= 0)
            {
                ThrowRedirectLimit(response, owned);
            }

            HttpRequestMessage next = CreateRedirectRequest(original, current, response, location);
            NoteAltSvc(original, response);
            response.Dispose();
            ReleaseOwnedRedirect(owned);
            owned = next;
            current = next;
            left--;
            response = await SendOnceAsync(current, cancellationToken).ConfigureAwait(false);
        }

        response.RequestMessage = original;
        ReleaseOwnedRedirect(owned);
        return response;
    }

    private static void ThrowRedirectLimit(HttpResponseMessage response, HttpRequestMessage? owned)
    {
        response.Dispose();
        ReleaseOwnedRedirect(owned);
        throw new HttpRequestException("The redirect limit was reached.");
    }

    private static void ReleaseOwnedRedirect(HttpRequestMessage? owned)
    {
        if (owned is not null)
        {
            owned.Content = null;
            owned.Dispose();
        }
    }

    private HttpRequestMessage CreateRedirectRequest(HttpRequestMessage original, HttpRequestMessage current, HttpResponseMessage response, Uri location)
    {
        Uri nextUri = location.IsAbsoluteUri ? location : new Uri(current.RequestUri!, location);
        if (nextUri.Fragment.Length > 0)
        {
            UriBuilder builder = new(nextUri) { Fragment = string.Empty };
            nextUri = builder.Uri;
        }

        HttpMethod method = RedirectMethod(current.Method, response.StatusCode);
        bool keepBody = current.Content is not null
            && method == current.Method
            && response.StatusCode is HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
        Version hopVersion = original.Version;
        HttpVersionPolicy hopPolicy = original.VersionPolicy;
        if (!string.Equals(nextUri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) && original.Version.Major == 3)
        {
            hopVersion = HttpVersion.Version11;
            hopPolicy = HttpVersionPolicy.RequestVersionExact;
        }

        HttpRequestMessage next = new(method, nextUri)
        {
            Version = hopVersion,
            VersionPolicy = hopPolicy,
        };
        CopyRedirectHeaders(current, next, nextUri);
        if (keepBody)
        {
            next.Content = current.Content;
        }

        return next;
    }

    private void CopyRedirectHeaders(HttpRequestMessage current, HttpRequestMessage next, Uri nextUri)
    {
        foreach (KeyValuePair<string, IEnumerable<string>> header in current.Headers)
        {
            if (SkipRedirectHeader(header.Key, current, nextUri))
            {
                continue;
            }

            next.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
    }

    private bool SkipRedirectHeader(string key, HttpRequestMessage current, Uri nextUri)
    {
        if (key.Equals("Host", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (UseCookies && key.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(current.RequestUri?.IdnHost, nextUri.IdnHost, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<HttpResponseMessage> SendAdapterAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        VersionChoice choice = Choose(request);
        HttpResponseMessage response;
        bool retried = false;
        try
        {
            response = await SendCoreAsync(request, choice.Version, choice.Policy, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (choice.CanFallBack && IsAlpnDowngrade(ex))
        {
            retried = true;
            RememberHttp11(request.RequestUri);
            response = await SendCoreAsync(request, HttpVersion.Version11, HttpVersionPolicy.RequestVersionExact, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (choice.UsedH2 && choice.CanFallBack && IsReplaySafe(request.Method) && ex.HttpRequestError == HttpRequestError.HttpProtocolError)
        {
            retried = true;
            RetireHttp2(request.RequestUri);
            RememberHttp11(request.RequestUri);
            response = await SendCoreAsync(request, HttpVersion.Version11, HttpVersionPolicy.RequestVersionExact, cancellationToken).ConfigureAwait(false);
        }

        if (!retried && choice.UsedH2 && choice.CanFallBack && IsReplaySafe(request.Method) && IsSchemeRejection(response.StatusCode))
        {
            response.Dispose();
            RetireHttp2(request.RequestUri);
            RememberHttp11(request.RequestUri);
            response = await SendCoreAsync(request, HttpVersion.Version11, HttpVersionPolicy.RequestVersionExact, cancellationToken).ConfigureAwait(false);
        }

        return response;
    }

    private static bool IsRedirect(HttpStatusCode status) =>
        status is HttpStatusCode.MultipleChoices
            or HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static HttpMethod RedirectMethod(HttpMethod method, HttpStatusCode status)
    {
        if (status == HttpStatusCode.SeeOther)
        {
            return method == HttpMethod.Head ? HttpMethod.Head : HttpMethod.Get;
        }

        if (method == HttpMethod.Post
            && status is HttpStatusCode.MultipleChoices or HttpStatusCode.MovedPermanently or HttpStatusCode.Found)
        {
            return HttpMethod.Get;
        }

        return method;
    }

    private void NoteAltSvc(HttpRequestMessage request, HttpResponseMessage response)
    {
        if (!EnableAltSvc || request.RequestUri is null || !response.Headers.TryGetValues("Alt-Svc", out IEnumerable<string>? values))
        {
            return;
        }

        _alt.Note(request.RequestUri, string.Join(",", values), DateTimeOffset.UtcNow);
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposeOnce, 1) == 0)
        {
            _pool.Dispose();
            _h2Pool.Dispose();
            _inner.Dispose();
            _sockets.Dispose();
            _sessions?.Dispose();
            _sessions = null;
        }

        base.Dispose(disposing);
    }

    private async Task<HttpResponseMessage> SendCoreAsync(
        HttpRequestMessage request,
        Version version,
        HttpVersionPolicy policy,
        CancellationToken cancellationToken)
    {
        if (version.Major == 2 && IsHttps(request))
        {
            HttpResponseMessage h2 = await Http2Client.SendAsync(this, request, cancellationToken).ConfigureAwait(false);
            h2.RequestMessage = request;
            return h2;
        }

        HttpRequestMessage innerRequest = CreateInnerRequest(request, version, policy);
        try
        {
            HttpResponseMessage response = await _inner.SendAsync(innerRequest, cancellationToken).ConfigureAwait(false);
            response.RequestMessage = request;
            return response;
        }
        finally
        {
            innerRequest.Content = null;
            innerRequest.Dispose();
        }
    }

    private VersionChoice Choose(HttpRequestMessage request)
    {
        if (request.Version.Major == 3 && !IsHttps(request))
        {
            return new VersionChoice(HttpVersion.Version11, HttpVersionPolicy.RequestVersionExact, false, false);
        }

        bool allowHigher = request.VersionPolicy == HttpVersionPolicy.RequestVersionOrHigher;
        bool asksForHttp2 = request.Version.Major >= 2;
        if (!asksForHttp2 && !allowHigher)
        {
            return new VersionChoice(HttpVersion.Version11, HttpVersionPolicy.RequestVersionExact, false, false);
        }

        bool knownHttp11 = TryKnownHttp11(request.RequestUri);
        bool exact = request.VersionPolicy == HttpVersionPolicy.RequestVersionExact;
        bool tryHttp2 = true;
        if (knownHttp11 && !(exact && asksForHttp2))
        {
            tryHttp2 = false;
        }

        if (!tryHttp2)
        {
            return new VersionChoice(HttpVersion.Version11, HttpVersionPolicy.RequestVersionExact, false, false);
        }

        bool canFallBack = request.VersionPolicy == HttpVersionPolicy.RequestVersionOrLower
            || (allowHigher && request.Version.Major < 2);
        return new VersionChoice(HttpVersion.Version20, HttpVersionPolicy.RequestVersionExact, true, canFallBack);
    }

    private void RequireFips()
    {
        if (AllowManagedStackUnderFips || !FipsEnvironment.IsEnabled() || OverrideIsSet())
        {
            return;
        }

        throw new NotSupportedException(FipsRefusal);
    }

    private static bool WantsHttp3(HttpRequestMessage request) => request.Version.Major == 3 && IsHttps(request);

    internal bool ProxyApplies(Uri? requestUri)
    {
        if (!UseProxy || Proxy is null || requestUri is null || Proxy.IsBypassed(requestUri))
        {
            return false;
        }

        Uri? proxyUri = Proxy.GetProxy(requestUri);
        return proxyUri is not null && !proxyUri.Equals(requestUri);
    }

    private static bool IsHttps(HttpRequestMessage request) =>
        request.RequestUri is Uri uri && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal);

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        CancellationTokenSource? linked = null;
        CancellationToken token = cancellationToken;
        TimeSpan budget = _sockets.ConnectTimeout;
        if (budget > TimeSpan.Zero && budget != Timeout.InfiniteTimeSpan)
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(budget);
            token = linked.Token;
        }

        try
        {
            return await OpenAsync(context, token).ConfigureAwait(false);
        }
        finally
        {
            linked?.Dispose();
        }
    }

    private async ValueTask<Stream> OpenAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        bool useTls = context.InitialRequestMessage.Options.TryGetValue(ManagedTlsOption, out bool managed) && managed;
        Socket socket = new(SocketType.Stream, ProtocolType.Tcp);
        socket.NoDelay = true;
        try
        {
            await socket.ConnectAsync(context.DnsEndPoint, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        Stream network = OperatingSystem.IsWindows()
            ? new WindowsSocketStream(socket)
            : new NetworkStream(socket, ownsSocket: true);
        if (!useTls)
        {
            return network;
        }

        Uri? requestUri = context.InitialRequestMessage.RequestUri;
        if (requestUri is not null && IsProxyEndpoint(context.DnsEndPoint, requestUri))
        {
            try
            {
                await OpenProxyTunnelAsync(network, requestUri, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await network.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        bool requireHttp2 = context.InitialRequestMessage.Version.Major >= 2;
        TlsStream tls = new(network, new TlsStreamOptions
        {
            FingerprintProfile = FingerprintProfile,
            AllowManagedStackUnderFips = AllowManagedStackUnderFips,
            AlgorithmPolicy = AlgorithmPolicy,
            CipherSuites = TlsCipherSuites,
            SessionCache = Sessions,
        });
        bool handedOff = false;
        try
        {
            await tls.AuthenticateAsClientAsync(CopySslOptions(context, requireHttp2), cancellationToken).ConfigureAwait(false);
            SslApplicationProtocol negotiated = tls.NegotiatedApplicationProtocol;
            string key = AuthorityKey(context.InitialRequestMessage.RequestUri);
            if (negotiated != SslApplicationProtocol.Http2)
            {
                Remember(key, SslApplicationProtocol.Http11);
                if (requireHttp2)
                {
                    throw new ServerChoseHttp11Exception();
                }
            }
            else
            {
                Remember(key, SslApplicationProtocol.Http2);
            }

            handedOff = true;
            return tls;
        }
        finally
        {
            if (!handedOff)
            {
                await tls.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The ticket cache this handler's managed handshakes share, or null when <see cref="AllowTlsResume"/> or
    /// <see cref="SslClientAuthenticationOptions.AllowTlsResume"/> is off, or the handler has been disposed.
    /// It is created once, on the first handshake, so a handler that never speaks TLS allocates nothing.
    /// </summary>
    private MemoryTlsSessionCache? Sessions
    {
        get
        {
            if (!AllowTlsResume || !_sslOptions.AllowTlsResume || Volatile.Read(ref _disposeOnce) != 0)
            {
                return null;
            }

            MemoryTlsSessionCache? existing = Volatile.Read(ref _sessions);
            if (existing is not null)
            {
                return existing;
            }

            var created = new MemoryTlsSessionCache();
            MemoryTlsSessionCache? prior = Interlocked.CompareExchange(ref _sessions, created, null);
            if (prior is not null)
            {
                created.Dispose();
                return prior;
            }

            return created;
        }
    }

    /// <summary>The resumption cache this handler holds, or null before its first managed handshake.</summary>
    internal MemoryTlsSessionCache? SessionsForTest => Volatile.Read(ref _sessions);

    /// <summary>The resumption cache a handshake would use, creating the handler's cache on first call.</summary>
    internal MemoryTlsSessionCache? ResolveSessionsForTest() => Sessions;

    /// <summary>The pooled inner request count kept for reuse.</summary>
    internal static int PooledInnerCountForTest => Volatile.Read(ref _innerPoolCount);

    /// <summary>Rents an inner request through the same pool the plain send uses.</summary>
    internal static HttpRequestMessage RentInnerForTest(HttpRequestMessage request, Version version, HttpVersionPolicy policy) =>
        RentInner(request, version, policy);

    /// <summary>Returns an inner request to the same pool the plain send uses.</summary>
    internal static void ReleaseInnerForTest(HttpRequestMessage inner, bool https) =>
        ReleaseInner(inner, https);

    private static bool IsProxyEndpoint(DnsEndPoint endpoint, Uri origin)
    {
        if (endpoint.Port != origin.Port)
        {
            return true;
        }

        if (string.Equals(endpoint.Host, origin.IdnHost, StringComparison.OrdinalIgnoreCase)
            || string.Equals(endpoint.Host, origin.DnsSafeHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string endpointHost = endpoint.Host.Trim('[', ']');
        return !(IPAddress.TryParse(endpointHost, out IPAddress? endpointAddress)
            && IPAddress.TryParse(origin.IdnHost, out IPAddress? originAddress)
            && endpointAddress.Equals(originAddress));
    }

    private static string ProxyAuthority(Uri origin)
    {
        string host = origin.Host;
        if (IPAddress.TryParse(host.Trim('[', ']'), out IPAddress? address)
            && address.AddressFamily == AddressFamily.InterNetworkV6
            && host[0] != '[')
        {
            host = "[" + host + "]";
        }

        return host + ":" + origin.Port.ToString(CultureInfo.InvariantCulture);
    }

    private static string HostForDefaultPort(Uri origin)
    {
        string host = origin.IdnHost;
        if (host.Contains(':'))
        {
            return "[" + host + "]";
        }

        return host;
    }

    private static async Task OpenProxyTunnelAsync(Stream stream, Uri origin, CancellationToken cancellationToken)
    {
        string authority = ProxyAuthority(origin);
        string connect = "CONNECT " + authority + " HTTP/1.1\r\nHost: " + authority + "\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(connect), cancellationToken).ConfigureAwait(false);
        string headers = await ReadAsciiHeadersAsync(stream, cancellationToken).ConfigureAwait(false);
        if (!IsProxySuccess(headers))
        {
            throw new HttpRequestException("The proxy refused the tunnel.");
        }
    }

    private static async Task<string> ReadAsciiHeadersAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[1024];
        int length = 0;
        while (length < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(length, 1), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new HttpRequestException("The proxy closed the connection.");
            }

            length += read;
            if (length >= 4
                && buffer[length - 4] == (byte)'\r'
                && buffer[length - 3] == (byte)'\n'
                && buffer[length - 2] == (byte)'\r'
                && buffer[length - 1] == (byte)'\n')
            {
                return Encoding.ASCII.GetString(buffer, 0, length);
            }
        }

        throw new HttpRequestException("The proxy response headers are too long.");
    }

    private static bool IsProxySuccess(string headers)
    {
        int end = headers.IndexOf("\r\n", StringComparison.Ordinal);
        string line = end >= 0 ? headers[..end] : headers;
        string[] parts = line.Split(' ');
        return parts.Length >= 2 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int status) && status is >= 200 and <= 299;
    }

    private SslClientAuthenticationOptions CopySslOptions(SocketsHttpConnectionContext context, bool requireHttp2)
    {
        string host = _sslOptions.TargetHost ?? string.Empty;
        if (host.Length == 0)
        {
            host = context.InitialRequestMessage.RequestUri?.IdnHost ?? string.Empty;
        }

        if (host.Length == 0)
        {
            host = context.DnsEndPoint.Host;
        }

        List<SslApplicationProtocol> protocols = new();
        if (requireHttp2)
        {
            protocols.Add(SslApplicationProtocol.Http2);
        }

        protocols.Add(SslApplicationProtocol.Http11);
        return CopySslOptions(_sslOptions, host, AllowTlsResume, protocols);
    }

    internal static SslClientAuthenticationOptions CopySslOptions(
        SslClientAuthenticationOptions source,
        string host,
        bool allowTlsResume,
        List<SslApplicationProtocol> protocols) =>
        new()
        {
            TargetHost = host,
            ClientCertificates = source.ClientCertificates,
            CertificateRevocationCheckMode = source.CertificateRevocationCheckMode,
            CertificateChainPolicy = source.CertificateChainPolicy,
            EncryptionPolicy = source.EncryptionPolicy,
            EnabledSslProtocols = source.EnabledSslProtocols,
            RemoteCertificateValidationCallback = source.RemoteCertificateValidationCallback,
            LocalCertificateSelectionCallback = source.LocalCertificateSelectionCallback,
            ClientCertificateContext = source.ClientCertificateContext,
            CipherSuitesPolicy = source.CipherSuitesPolicy,
            AllowTlsResume = source.AllowTlsResume && allowTlsResume,
            AllowRenegotiation = false,
            ApplicationProtocols = protocols,
        };

    private bool TryKnownHttp11(Uri? uri)
    {
        string key = AuthorityKey(uri);
        if (!_alpn.TryGetValue(key, out AlpnEntry entry))
        {
            return false;
        }

        if (entry.ExpiresAt <= Environment.TickCount64)
        {
            _alpn.TryRemove(key, out _);
            return false;
        }

        return entry.Protocol == SslApplicationProtocol.Http11;
    }

    private void RememberHttp11(Uri? uri) => Remember(AuthorityKey(uri), SslApplicationProtocol.Http11);

    private void Remember(string key, SslApplicationProtocol protocol)
    {
        if (key.Length == 0)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (_alpn.Count >= MaxAuthorities)
        {
            foreach (KeyValuePair<string, AlpnEntry> entry in _alpn)
            {
                if (entry.Value.ExpiresAt <= now)
                {
                    _alpn.TryRemove(entry.Key, out _);
                }
            }
        }

        if (_alpn.Count >= MaxAuthorities)
        {
            _alpn.Clear();
        }

        _alpn[key] = new AlpnEntry(protocol, now + (long)TimeSpan.FromMinutes(10).TotalMilliseconds);
    }

    private static string AuthorityKey(Uri? uri)
    {
        if (uri is null)
        {
            return string.Empty;
        }

        return uri.IdnHost + ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
    }

    private static bool IsReplaySafe(HttpMethod method) =>
        method == HttpMethod.Get
        || method == HttpMethod.Head
        || method == HttpMethod.Options
        || method == HttpMethod.Trace;

    private static bool IsSchemeRejection(HttpStatusCode status) =>
        status == HttpStatusCode.BadRequest || status == HttpStatusCode.MisdirectedRequest;

    private static bool IsAlpnDowngrade(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is ServerChoseHttp11Exception)
            {
                return true;
            }
        }

        return false;
    }

    private static bool OverrideIsSet() =>
        string.Equals(
            Environment.GetEnvironmentVariable("TITANIUM_MANAGED_STACK_FIPS_OVERRIDE"),
            "1",
            StringComparison.Ordinal);

    private readonly struct VersionChoice
    {
        public VersionChoice(Version version, HttpVersionPolicy policy, bool usedH2, bool canFallBack)
        {
            Version = version;
            Policy = policy;
            UsedH2 = usedH2;
            CanFallBack = canFallBack;
        }

        public Version Version { get; }

        public HttpVersionPolicy Policy { get; }

        public bool UsedH2 { get; }

        public bool CanFallBack { get; }
    }

    private readonly struct AlpnEntry
    {
        public AlpnEntry(SslApplicationProtocol protocol, long expiresAt)
        {
            Protocol = protocol;
            ExpiresAt = expiresAt;
        }

        public SslApplicationProtocol Protocol { get; }

        public long ExpiresAt { get; }
    }

    internal sealed class ServerChoseHttp11Exception : HttpRequestException
    {
        public ServerChoseHttp11Exception()
            : base("The server selected HTTP/1.1.")
        {
        }
    }
}
