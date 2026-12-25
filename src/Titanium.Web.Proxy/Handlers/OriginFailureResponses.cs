using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http.Responses;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy;

/// <summary>
///     Shared status mapping for synthetic error responses the bridges send when the origin round trip fails
///     before any response byte reached the client: deadline / socket timeouts are 504, everything else 502.
///     The body keeps the historical "Bad Gateway. {message}" text for 502 so existing clients and tests
///     keep matching.
/// </summary>
internal static class OriginFailureResponses
{
    internal static bool IsTimeout(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is ProxyTimeoutException) return true;
            if (e is SocketException { SocketErrorCode: SocketError.TimedOut }) return true;
        }

        return false;
    }

    internal static HttpStatusCode StatusFor(Exception ex) =>
        IsTimeout(ex) ? HttpStatusCode.GatewayTimeout : HttpStatusCode.BadGateway;

    /// <summary>Populate <paramref name="args" /> with the 502/504 response for <paramref name="ex" />.</summary>
    internal static void Apply(SessionEventArgs args, Exception ex)
    {
        var (status, body, headers, capacity) = Map(ex);
        if (capacity != null)
        {
            // A full cap is backpressure, not a dead origin. Setting Exception lets
            // ReportUpstreamResult skip passive-health failure counting.
            args.Exception = capacity;
        }

        args.GenericResponse(body, status, headers);
        AddRouteCors(args);
    }

    /// <summary>Build the same 502/504 response without a <see cref="SessionEventArgs" />.</summary>
    internal static Response CreateResponse(Exception ex, Version httpVersion)
    {
        var (status, body, headers, _) = Map(ex);
        var response = new GenericResponse(status)
        {
            HttpVersion = httpVersion,
            IsSynthetic = true,
            Body = Encoding.UTF8.GetBytes(body)
        };
        response.Headers.AddHeaders(headers);
        return response;
    }

    private static (HttpStatusCode Status, string Body, HttpHeader[]? Headers, UpstreamCapacityException? Capacity)
        Map(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is UpstreamCapacityException capacity)
            {
                return (HttpStatusCode.ServiceUnavailable,
                    "Service Unavailable. The upstream connection limit was reached.",
                    [new HttpHeader("Retry-After", "1")],
                    capacity);
            }
        }

        var status = StatusFor(ex);
        var label = status == HttpStatusCode.GatewayTimeout ? "Gateway Timeout" : "Bad Gateway";
        return (status, $"{label}. {ex.Message}", null, null);
    }

    private static void AddRouteCors(SessionEventArgs args)
    {
        if (args.MatchedRoute is { } route && args.Server.ReverseProxy is { } options && args.HttpClient.Response is { } response)
        {
            Routing.RoutePolicies.ApplyLocalCors(response, route, args.HttpClient.Request, options);
        }
    }
}
