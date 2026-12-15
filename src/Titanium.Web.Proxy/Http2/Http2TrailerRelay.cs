namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Unchanged gRPC/MITM trailer blocks (grpc-status, grpc-message) stay on the original
///     compressed bytes. A handler that already edited <c>TrailingHeaders</c> must re-encode.
/// </summary>
internal static class Http2TrailerRelay
{
    /// <summary>
    ///     Decides whether a trailer HEADERS block may be forwarded without decode + re-encode.
    /// </summary>
    /// <param name="isClient">True on the client-to-origin leg; trailers are only relayed toward the client.</param>
    /// <param name="endStream">The block carries END_STREAM, i.e. it really is the terminal trailer block.</param>
    /// <param name="forceStaticHpack">
    ///     Both legs were pinned to a zero-length dynamic table, so any block is interchangeable.
    /// </param>
    /// <param name="trailingMutationCount">Handler edits to <c>TrailingHeaders</c>; zero means the wire block still applies.</param>
    /// <param name="responseDataCompressedRelay">
    ///     This response stream relayed its HEADERS and DATA frames verbatim, so the downstream decoder's
    ///     dynamic table is an exact mirror of the origin encoder's state.
    /// </param>
    /// <param name="downstreamTableSize">SETTINGS_HEADER_TABLE_SIZE this proxy advertised to the peer being written to.</param>
    /// <param name="upstreamTableSize">SETTINGS_HEADER_TABLE_SIZE the other leg advertised, which bounds the block's encoder.</param>
    /// <remarks>
    ///     HPACK's dynamic table is connection-scoped (RFC 7541 §2.3.2) and sized by the receiver's own
    ///     advertised value, so a verbatim block is only decodable downstream when the two sizes agree: a
    ///     smaller downstream table evicts entries the upstream encoder still indexes (COMPRESSION_ERROR),
    ///     and a larger one leaves the two decoders permanently offset.
    /// </remarks>
    internal static bool ShouldRelayVerbatim(bool isClient, bool endStream, bool forceStaticHpack,
        int trailingMutationCount, bool responseDataCompressedRelay, int downstreamTableSize, int upstreamTableSize) =>
        !isClient
        && endStream
        && trailingMutationCount == 0
        && responseDataCompressedRelay
        && (forceStaticHpack || downstreamTableSize == upstreamTableSize);
}
