namespace Titanium.Tls;

/// <summary>
/// A transport that can say whether a read would return bytes already queued by the kernel.
/// <see cref="TlsStream"/> uses it to decrypt several records into one caller buffer without
/// blocking for data that has not arrived.
/// </summary>
internal interface IPendingByteSource
{
    bool HasPendingBytes();
}
