using System;
using System.Collections.Generic;
using System.Net;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Transforms;

namespace Titanium.Web.Proxy.Routing;

/// <summary>Builds a header patch for flat H1 request and response splicing.</summary>
internal static class FlatWirePlan
{
    private static readonly TransformEngine SharedTransformEngine = new();

    internal static bool TransformsAreFlat(IReadOnlyList<TransformConfig>? transforms)
    {
        if (transforms is not { Count: > 0 })
            return true;

        for (var i = 0; i < transforms.Count; i++)
        {
            if (!IsFlatKind(transforms[i].Kind))
                return false;
        }

        return true;
    }

    internal static bool IsFlatKind(string? kind) => kind switch
    {
        TransformKinds.PathRemovePrefix or TransformKinds.PathPrefix or TransformKinds.PathSet
            or TransformKinds.PathPattern or TransformKinds.PathRegexReplace
            or TransformKinds.RequestHeaderSet or TransformKinds.RequestHeaderRemove
            or TransformKinds.RequestHeaderAppend
            or TransformKinds.ResponseHeaderSet or TransformKinds.ResponseHeaderRemove
            or TransformKinds.ResponseHeaderAppend
            or TransformKinds.QueryValueSet or TransformKinds.QueryValueAppend or TransformKinds.QueryRemove
            or TransformKinds.HttpMethodChange or TransformKinds.RequestHostUseDestination
            or TransformKinds.RequestHeaderOriginalHost or TransformKinds.ResponseCors => true,
        _ => false,
    };

    internal static bool ForwardedIsActive(ForwardedHeadersConfig? config) =>
        config is not null && (
            config.XForwardedFor != ForwardedHeaderAction.Off ||
            config.XForwardedProto != ForwardedHeaderAction.Off ||
            config.XForwardedHost != ForwardedHeaderAction.Off);

    internal static void Build(
        IReadOnlyList<TransformConfig>? transforms,
        ForwardedHeadersConfig? forwarded,
        ReadOnlySpan<byte> message,
        in H1FlatRequestHead head,
        string? destinationHost,
        bool useDestinationHost,
        IPAddress? client,
        bool clientHttps,
        ref HeaderWirePatch request,
        ref HeaderWirePatch response,
        string? clientIpText = null,
        bool? clientIsTrusted = null,
        string? knownHost = null,
        bool hostKnown = false)
    {
        var hostText = knownHost;
        var hostResolved = hostKnown;
        if (ForwardedIsActive(forwarded) && client is not null && forwarded is not null)
        {
            ApplyForwarded(
                forwarded, message, head, client, clientHttps, clientIpText, clientIsTrusted,
                ref request, ref hostText, ref hostResolved);
        }

        var useHost = useDestinationHost;
        if (transforms is { Count: > 0 })
            useHost |= ApplyTransforms(transforms, message, head, ref request, ref response, ref hostText, ref hostResolved);

        if (useHost && !string.IsNullOrEmpty(destinationHost))
            request.TrySet("Host", destinationHost);
    }

    private static void ApplyForwarded(
        ForwardedHeadersConfig config,
        ReadOnlySpan<byte> message,
        in H1FlatRequestHead head,
        IPAddress client,
        bool clientHttps,
        string? clientIpText,
        bool? clientIsTrusted,
        ref HeaderWirePatch request,
        ref string? hostText,
        ref bool hostResolved)
    {
        var trusted = clientIsTrusted ?? ForwardedHeadersApplier.IsTrusted(client, config.TrustedProxies);
        var text = clientIpText ?? (client.IsIPv4MappedToIPv6 ? client.MapToIPv4().ToString() : client.ToString());
        ApplyOne(ref request, message, head, "X-Forwarded-For", config.XForwardedFor, text, trusted);
        ApplyOne(ref request, message, head, "X-Forwarded-Proto", config.XForwardedProto, clientHttps ? "https" : "http", trusted);
        string? host = null;
        if (config.XForwardedHost != ForwardedHeaderAction.Off)
            host = EnsureHost(ref hostText, ref hostResolved, message, head);
        ApplyOne(ref request, message, head, "X-Forwarded-Host", config.XForwardedHost, host, trusted);
    }

    private static void ApplyOne(
        ref HeaderWirePatch request,
        ReadOnlySpan<byte> message,
        in H1FlatRequestHead head,
        string name,
        ForwardedHeaderAction action,
        string? value,
        bool trusted)
    {
        if (action == ForwardedHeaderAction.Off || string.IsNullOrEmpty(value))
            return;
        if (action == ForwardedHeaderAction.Remove)
        {
            request.TryRemove(name);
            return;
        }

        if (!trusted || action == ForwardedHeaderAction.Set)
        {
            request.TrySet(name, value);
            return;
        }

        _ = message;
        _ = head;
        request.TryAppend(name, value);
    }

    private static bool ApplyTransforms(
        IReadOnlyList<TransformConfig> transforms,
        ReadOnlySpan<byte> message,
        in H1FlatRequestHead head,
        ref HeaderWirePatch request,
        ref HeaderWirePatch response,
        ref string? hostText,
        ref bool hostResolved)
    {
        if (IsStaticHeaderList(transforms))
            return ApplyStaticHeaderTransforms(transforms, message, head, ref request, ref response, ref hostText, ref hostResolved);

        var target = message.Slice(head.TargetOffset, head.TargetLength);
        var path = PathOf(target);
        var method = Latin1(message.Slice(head.MethodOffset, head.MethodLength));
        var ownedMessage = message.ToArray();
        var capturedHead = head;
        var context = new TransformRequestContext
        {
            Path = path,
            Method = method,
            OriginalHost = head.HostValueLength > 0
                ? Latin1(message.Slice(head.HostValueOffset, head.HostValueLength))
                : null,
            ExistingRequestHeader = name => FindHeader(ownedMessage, capturedHead.HeadLength, name),
        };
        SharedTransformEngine.ApplyRequestTransforms(transforms, context);

        foreach (var name in context.HeadersToRemove)
        {
            if (!context.Headers.ContainsKey(name))
                request.TryRemove(name);
        }

        foreach (var pair in context.Headers)
            request.TrySet(pair.Key, pair.Value);

        if (!string.Equals(context.Path, path, StringComparison.Ordinal))
            request.TargetOverride = context.Path;
        if (!string.IsNullOrEmpty(context.Method) &&
            !string.Equals(context.Method, method, StringComparison.Ordinal))
            request.MethodOverride = context.Method;

        foreach (var name in context.ResponseHeadersToRemove)
        {
            if (!name.StartsWith('*'))
                response.TryRemove(name);
        }

        foreach (var pair in context.ResponseHeadersToSet)
        {
            if (context.ResponseHeadersToAppend is not null && context.ResponseHeadersToAppend.Contains(pair.Key))
                response.TryAppend(pair.Key, pair.Value);
            else
                response.TrySet(pair.Key, pair.Value);
        }

        return context.UseDestinationHost;
    }

    private static bool IsStaticHeaderList(IReadOnlyList<TransformConfig> transforms)
    {
        for (var i = 0; i < transforms.Count; i++)
        {
            if (!IsStaticHeaderKind(transforms[i].Kind))
                return false;
        }

        return true;
    }

    private static bool IsStaticHeaderKind(string? kind) => kind switch
    {
        TransformKinds.RequestHeaderSet or TransformKinds.RequestHeaderRemove
            or TransformKinds.RequestHeaderAppend
            or TransformKinds.ResponseHeaderSet or TransformKinds.ResponseHeaderRemove
            or TransformKinds.ResponseHeaderAppend
            or TransformKinds.RequestHostUseDestination
            or TransformKinds.RequestHeaderOriginalHost => true,
        _ => false,
    };

    private static bool ApplyStaticHeaderTransforms(
        IReadOnlyList<TransformConfig> transforms,
        ReadOnlySpan<byte> message,
        in H1FlatRequestHead head,
        ref HeaderWirePatch request,
        ref HeaderWirePatch response,
        ref string? hostText,
        ref bool hostResolved)
    {
        var useDestinationHost = false;
        for (var i = 0; i < transforms.Count; i++)
        {
            var transform = transforms[i];
            switch (transform.Kind)
            {
                case TransformKinds.RequestHeaderSet:
                    if (Param(transform, "name") is { } setName && Param(transform, "value") is { } setValue)
                        request.TrySet(setName, setValue);
                    break;
                case TransformKinds.RequestHeaderRemove:
                    if (Param(transform, "name") is { } removeName)
                        request.TryRemove(removeName);
                    break;
                case TransformKinds.RequestHeaderAppend:
                    if (Param(transform, "name") is { } appendName && Param(transform, "value") is { } appendValue)
                        request.TryAppend(appendName, appendValue);
                    break;
                case TransformKinds.ResponseHeaderSet:
                    if (Param(transform, "name") is { } responseName && Param(transform, "value") is { } responseValue)
                        response.TrySet(responseName, responseValue);
                    break;
                case TransformKinds.ResponseHeaderRemove:
                    if (Param(transform, "name") is { } responseRemove)
                        response.TryRemove(responseRemove);
                    break;
                case TransformKinds.ResponseHeaderAppend:
                    if (Param(transform, "name") is { } responseAppend && Param(transform, "value") is { } responseAppendValue)
                        response.TryAppend(responseAppend, responseAppendValue);
                    break;
                case TransformKinds.RequestHostUseDestination:
                    useDestinationHost = true;
                    break;
                case TransformKinds.RequestHeaderOriginalHost:
                    var original = EnsureHost(ref hostText, ref hostResolved, message, head);
                    if (!string.IsNullOrEmpty(original))
                        request.TrySet("X-Original-Host", original);
                    break;
            }
        }

        return useDestinationHost;
    }

    private static string? Param(TransformConfig transform, string name) =>
        transform.Parameters is not null && transform.Parameters.TryGetValue(name, out var value) ? value : null;

    private static string? EnsureHost(
        ref string? hostText,
        ref bool hostResolved,
        ReadOnlySpan<byte> message,
        in H1FlatRequestHead head)
    {
        if (hostResolved)
            return hostText;

        hostResolved = true;
        if (head.HostValueLength <= 0 || head.HostValueOffset < 0)
            return hostText = null;

        var offset = head.HostValueOffset;
        var length = head.HostValueLength;
        if ((uint)offset > (uint)message.Length || offset + length > message.Length)
            return hostText = null;

        return hostText = Latin1(message.Slice(offset, length));
    }

    internal static string PathOf(ReadOnlySpan<byte> target)
    {
        if (target.Length >= 7 && AsciiEquals(target.Slice(0, 7), "http://"))
        {
            var rest = target.Slice(7);
            var slash = rest.IndexOf((byte)'/');
            return slash < 0 ? "/" : Latin1(rest.Slice(slash));
        }

        return target.Length == 0 ? "/" : Latin1(target);
    }

    internal static string? FindHeader(ReadOnlySpan<byte> message, int headLength, string name)
    {
        var lineEnd = message.IndexOf("\r\n"u8);
        if (lineEnd < 0)
            return null;

        var pos = lineEnd + 2;
        var end = headLength - 2;
        string? joined = null;
        while (pos < end && pos < message.Length)
        {
            var next = message.Slice(pos).IndexOf("\r\n"u8);
            if (next < 0)
                break;

            var line = message.Slice(pos, next);
            var colon = line.IndexOf((byte)':');
            if (colon > 0 && AsciiEquals(line.Slice(0, colon), name))
            {
                var value = Latin1(TrimValue(line.Slice(colon + 1)));
                joined = joined == null ? value : joined + ", " + value;
            }

            pos += next + 2;
        }

        return joined;
    }

    private static ReadOnlySpan<byte> TrimValue(ReadOnlySpan<byte> raw)
    {
        var start = 0;
        while (start < raw.Length && (raw[start] == (byte)' ' || raw[start] == (byte)'\t'))
            start++;
        var end = raw.Length;
        while (end > start && (raw[end - 1] == (byte)' ' || raw[end - 1] == (byte)'\t'))
            end--;
        return raw.Slice(start, end - start);
    }

    private static bool AsciiEquals(ReadOnlySpan<byte> ascii, string text)
    {
        if (ascii.Length != text.Length)
            return false;
        for (var i = 0; i < ascii.Length; i++)
        {
            var a = ascii[i];
            var b = text[i];
            if (b > 255)
                return false;
            var bb = (byte)b;
            if ((uint)(a - (byte)'A') <= 25)
                a = (byte)(a + 32);
            if ((uint)(bb - (byte)'A') <= 25)
                bb = (byte)(bb + 32);
            if (a != bb)
                return false;
        }

        return true;
    }

    private static string Latin1(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return string.Empty;
        var chars = new char[bytes.Length];
        for (var i = 0; i < bytes.Length; i++)
            chars[i] = (char)bytes[i];
        return new string(chars);
    }
}
