using System;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     Builds the request bytes the origin receives from the client's request, applying exactly the two edits a
///     cleartext forward listener's lane performs: the <c>Host</c> substitution the session path makes for a forward
///     target, and the removal of the client's <c>Connection</c> header.
///     <para>
///         This exists as a separate, pure type rather than as a branch inside the connection state machine for one
///         reason: the edited head has to be <em>byte-identical</em> to what the session path writes, and the ways that
///         can go wrong — a dropped body byte, a Host splice that shifts an offset, a retained hop-by-hop name — are
///         invisible in a passing response and easy to leave uncovered on the hot path. A pure copier can be driven over
///         every combination directly, including the ones a workload never produces.
///     </para>
///     <para>
///         The body is copied verbatim. Only the head is edited, and only at the two recorded offsets, so no length,
///         framing, or content byte is recomputed here.
///     </para>
/// </summary>
internal static class H1InlineOriginHead
{
    /// <summary>
    ///     The byte count <see cref="Write" /> will produce for this request. Computed before any copy so the caller can
    ///     refuse a request whose edited head would not fit its staging buffer, instead of overflowing it.
    /// </summary>
    /// <param name="head">The scanned request head.</param>
    /// <param name="length">Total bytes of the request (head plus any body).</param>
    /// <param name="hostOverride">The Host value to substitute, or an empty span to leave the client's Host alone.</param>
    /// <param name="stripConnection">True when the lane removes the client's <c>Connection</c> header line.</param>
    internal static int Length(in H1FlatRequestHead head, int length, ReadOnlySpan<byte> hostOverride,
        bool stripConnection)
    {
        var result = length;
        if (stripConnection && head.ConnectionLineOffset >= 0)
        {
            result -= head.ConnectionLineLength;
        }

        // The substitution only changes the total when the value's length differs; an equal-length splice is in place.
        if (!hostOverride.IsEmpty && head.HostValueOffset >= 0 && head.HostValueLength != hostOverride.Length)
        {
            result += hostOverride.Length - head.HostValueLength;
        }

        return result;
    }

    /// <summary>
    ///     Copies the request into <paramref name="destination" />, skipping the <c>Connection</c> line when the lane
    ///     strips it and writing <paramref name="hostOverride" /> in place of the client's Host value.
    /// </summary>
    /// <returns>Bytes written, which is exactly <see cref="Length" /> for the same arguments.</returns>
    internal static int Write(Span<byte> destination, ReadOnlySpan<byte> message, in H1FlatRequestHead head,
        ReadOnlySpan<byte> hostOverride, bool stripConnection)
    {
        var skipStart = stripConnection ? head.ConnectionLineOffset : -1;
        var skipEnd = skipStart >= 0 ? skipStart + head.ConnectionLineLength : -1;
        var hostStart = hostOverride.IsEmpty ? -1 : head.HostValueOffset;
        var hostEnd = hostStart >= 0 ? hostStart + head.HostValueLength : -1;

        var written = 0;
        var position = 0;
        while (position < message.Length)
        {
            if (skipStart >= 0 && position >= skipStart && position < skipEnd)
            {
                position = skipEnd;
                continue;
            }

            if (hostStart >= 0 && position >= hostStart && position < hostEnd)
            {
                hostOverride.CopyTo(destination[written..]);
                written += hostOverride.Length;
                position = hostEnd;
                continue;
            }

            // Copy up to whichever edit starts next, so both edits are applied in one forward pass and no offset has to
            // be recomputed after the buffer shifted.
            var next = message.Length;
            if (skipStart >= 0 && position < skipStart)
            {
                next = skipStart;
            }

            if (hostStart >= 0 && position < hostStart && hostStart < next)
            {
                next = hostStart;
            }

            var count = next - position;
            message.Slice(position, count).CopyTo(destination[written..]);
            written += count;
            position = next;
        }

        return written;
    }
}
