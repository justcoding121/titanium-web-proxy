using System.Buffers;

namespace Titanium.Tls;

internal sealed class TemplateFingerprintProfile : TlsFingerprintProfile
{
    private readonly ClientHelloTemplate _template;
    private readonly IEntropySource _entropy;

    internal TemplateFingerprintProfile(ClientHelloTemplate template, IEntropySource? entropy = null)
    {
        _template = template;
        _entropy = entropy ?? new SystemEntropy();
    }

    public string Name => _template.Name;

    public string Version => _template.Version;

    public TlsFingerprintFidelity Fidelity => _template.Fidelity;

    public void BuildClientHello(ClientHelloContext context, IBufferWriter<byte> destination)
    {
        ClientHelloBuilder.Write(_template, context, _entropy, destination);
    }
}
