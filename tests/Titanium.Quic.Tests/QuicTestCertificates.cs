using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace Titanium.Quic.Tests;

/// <summary>
/// Loopback tests mint a throwaway certificate. The managed client rejects it unless the test opts in,
/// the same as <see cref="System.Net.Quic.QuicConnection"/>.
/// </summary>
internal static class QuicTestCertificates
{
    internal static bool Accept(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors) => true;
}
