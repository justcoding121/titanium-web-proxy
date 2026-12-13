using Titanium.Web.Proxy.Options;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     <see cref="PolicyMode.Observe"/> keeps compressed relay on and validates a sample of streams.
///     Stream 1 is always validated so a bad setting shows up on the first request.
///     <see cref="PolicyMode.Enforce"/> validates every stream.
///     <see cref="PolicyMode.Disabled"/> does not sample.
/// </summary>
internal static class Http2RelayValidationSampling
{
    internal const int DefaultStride = 64;

    internal static bool ConnectionUsesCompressedRelay(bool canCompressedRelayTopology, bool httpInterceptionEnabled,
        PolicyMode mode) =>
        canCompressedRelayTopology && !httpInterceptionEnabled && mode != PolicyMode.Enforce;

    internal static bool StreamUsesCompressedRelay(bool connectionUsesCompressedRelay, PolicyMode mode, int streamId,
        int stride) =>
        connectionUsesCompressedRelay && !StreamRequiresValidation(mode, streamId, stride);

    internal static bool StreamRequiresValidation(PolicyMode mode, int streamId, int stride)
    {
        if (mode == PolicyMode.Enforce)
            return true;
        if (mode != PolicyMode.Observe)
            return false;

        if (stride < 1)
            stride = DefaultStride;
        // The first client stream is id 1. Later client streams are the odd ids 3, 5, 7, ...
        if (streamId == 1)
            return true;

        var ordinal = (streamId & 1) == 1 ? (streamId + 1) / 2 : streamId;
        return ordinal > 0 && ordinal % stride == 0;
    }
}
