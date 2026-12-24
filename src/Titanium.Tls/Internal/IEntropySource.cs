using System;
using System.Security.Cryptography;

namespace Titanium.Tls;

internal interface IEntropySource
{
    void Fill(Span<byte> destination);
}

internal sealed class SystemEntropy : IEntropySource
{
    /// <summary>Test hook. When set, every <see cref="SystemEntropy"/> draw uses this source.</summary>
    internal static IEntropySource? OverrideForTest;

    public void Fill(Span<byte> destination)
    {
        IEntropySource? overrideSource = OverrideForTest;
        if (overrideSource is not null)
        {
            overrideSource.Fill(destination);
            return;
        }

        RandomNumberGenerator.Fill(destination);
    }
}
