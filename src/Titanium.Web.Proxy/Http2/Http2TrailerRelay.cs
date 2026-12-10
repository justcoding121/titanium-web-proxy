namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Unchanged gRPC/MITM trailer blocks (grpc-status, grpc-message) stay on the original
///     compressed bytes. A handler that already edited <c>TrailingHeaders</c> must re-encode.
/// </summary>
internal static class Http2TrailerRelay
{
    internal static bool ShouldRelayVerbatim(bool isClient, bool endStream, bool forceStaticHpack,
        int trailingMutationCount, bool responseDataCompressedRelay) =>
        !isClient
        && endStream
        && forceStaticHpack
        && trailingMutationCount == 0
        && responseDataCompressedRelay;
}
