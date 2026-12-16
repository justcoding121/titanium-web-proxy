using System;
using System.Threading;
using Microsoft.Extensions.Logging;
using Titanium.Quic.UdpOffload;
using Titanium.Tls;
using Titanium.Web.Proxy.Abstractions;
using Titanium.Web.Proxy.Abstractions.Clusters;

namespace Titanium.Web.Proxy;

public partial class ProxyServer
{
    private const string RunningChangeSuffix = " cannot be changed while the proxy is running.";

    private bool _useManagedTlsStack = true;

    private bool _useManagedQuicStack = true;

    private bool _allowManagedStackUnderFips;

    private bool _useChromeFingerprintForManagedTls = ChromeFingerprintEnabled();

    private LinuxTransportMode _linuxTransport = LinuxTransportMode.Auto;

    private int _ioUringShards = 4;

    private int _ioUringBuffers = 256;

    private bool _ioUringShardsExplicit;

    private bool _ioUringBuffersExplicit;

    private static int _fipsOverrideWarned;

    private static int _fipsFallbackWarned;

    /// <summary>
    ///     Gets or sets whether handshakes use the managed TLS stack.
    ///     The default is <see langword="true" />. Set this to <see langword="false" /> before
    ///     <see cref="Start" /> to keep <c>SslStream</c>. <c>TITANIUM_MANAGED_STACK</c> values
    ///     <c>0</c> and <c>false</c> force that opt-out and win over <c>TWP_MANAGED_TLS=1</c>.
    ///     While FIPS mode is on, <see cref="Start" /> falls back to the platform stack unless
    ///     <see cref="AllowManagedStackUnderFips" /> or <c>TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1</c> is set.
    ///     Reading this after <see cref="Start" /> is allowed.
    ///     Assigning a different value after <see cref="Start" /> throws <see cref="System.InvalidOperationException" />.
    /// </summary>
    public bool UseManagedTlsStack
    {
        get => _useManagedTlsStack;
        set => AssignManagedStack(ref _useManagedTlsStack, value, nameof(UseManagedTlsStack));
    }

    /// <summary>
    ///     Gets or sets whether QUIC connections use the managed QUIC stack.
    ///     The default is <see langword="true" />. Set this to <see langword="false" /> before
    ///     <see cref="Start" /> to keep <c>System.Net.Quic</c>. <c>TITANIUM_MANAGED_STACK</c> values
    ///     <c>0</c> and <c>false</c> force that opt-out and win over <c>TWP_MANAGED_TLS=1</c>.
    ///     While FIPS mode is on, <see cref="Start" /> falls back to the platform stack unless
    ///     <see cref="AllowManagedStackUnderFips" /> or <c>TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1</c> is set.
    ///     Reading this after <see cref="Start" /> is allowed.
    ///     Assigning a different value after <see cref="Start" /> throws <see cref="System.InvalidOperationException" />.
    /// </summary>
    public bool UseManagedQuicStack
    {
        get => _useManagedQuicStack;
        set => AssignManagedStack(ref _useManagedQuicStack, value, nameof(UseManagedQuicStack));
    }

    /// <summary>
    ///     Allows the managed stacks to start while FIPS mode is on.
    ///     The handshake then uses only FIPS-approved algorithms, so a browser fingerprint will not match,
    ///     and the managed stack is not a FIPS-validated module.
    ///     <c>TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1</c> is the same switch without this property.
    /// </summary>
    public bool AllowManagedStackUnderFips
    {
        get => _allowManagedStackUnderFips;
        set => AssignManagedStack(ref _allowManagedStackUnderFips, value, nameof(AllowManagedStackUnderFips));
    }

    /// <summary>
    ///     Gets or sets whether managed outbound TLS uses the captured browser ClientHello.
    ///     The default is <see langword="true" /> unless <c>TITANIUM_TLS_FINGERPRINT=0</c>.
    ///     Reading this after <see cref="Start" /> is allowed.
    ///     Assigning a different value after <see cref="Start" /> throws <see cref="System.InvalidOperationException" />.
    /// </summary>
    public bool UseChromeFingerprintForManagedTls
    {
        get => _useChromeFingerprintForManagedTls;
        set => AssignManagedStack(ref _useChromeFingerprintForManagedTls, value, nameof(UseChromeFingerprintForManagedTls));
    }

    /// <summary>
    ///     Gets or sets the Linux socket transport for this proxy.
    ///     The default is <see cref="LinuxTransportMode.Auto" />.
    ///     Auto TCP keeps epoll, or the socket stream when <c>TITANIUM_LINUX_EPOLL=0</c>, and takes
    ///     <c>io_uring</c> only for an explicit <c>TITANIUM_IO_URING=1</c>. The reactor is never chosen from
    ///     the processor count: an automatic default that can park a bulk read is worse than the throughput
    ///     it wins, so <see cref="LinuxTransportMode.IoUring" /> or that variable is the only way in.
    ///     Auto QUIC UDP stays on the socket transport unless <c>TITANIUM_IO_URING=1</c>.
    ///     Other operating systems keep the socket stream.
    ///     Reading this after <see cref="Start" /> is allowed.
    ///     Assigning a different value after <see cref="Start" /> throws <see cref="InvalidOperationException" />.
    /// </summary>
    public LinuxTransportMode LinuxTransport
    {
        get => _linuxTransport;
        set
        {
            if (ProxyRunning && value != _linuxTransport)
            {
                throw new InvalidOperationException(nameof(LinuxTransport) + RunningChangeSuffix);
            }

            _linuxTransport = value;
        }
    }

    /// <summary>
    ///     Gets or sets the <c>io_uring</c> reactor count. The default is 4. Values outside 1 through 16 throw
    ///     <see cref="ArgumentOutOfRangeException" />. Until this property is assigned,
    ///     <c>TITANIUM_IO_URING_SHARDS</c> applies when it is in range.
    ///     Reading this after <see cref="Start" /> is allowed.
    ///     Assigning a different value after <see cref="Start" /> throws <see cref="InvalidOperationException" />.
    /// </summary>
    public int IoUringShards
    {
        get => _ioUringShards;
        set
        {
            if (value is < 1 or > 16)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "IoUringShards must be from 1 through 16.");
            }

            if (ProxyRunning && value != _ioUringShards)
            {
                throw new InvalidOperationException(nameof(IoUringShards) + RunningChangeSuffix);
            }

            _ioUringShards = value;
            _ioUringShardsExplicit = true;
        }
    }

    /// <summary>
    ///     Gets or sets the <c>io_uring</c> buffer count. The default is 256. Values outside 8 through 4096 throw
    ///     <see cref="ArgumentOutOfRangeException" />. Until this property is assigned,
    ///     <c>TITANIUM_IO_URING_BUFFERS</c> applies when it is in range.
    ///     Reading this after <see cref="Start" /> is allowed.
    ///     Assigning a different value after <see cref="Start" /> throws <see cref="InvalidOperationException" />.
    /// </summary>
    public int IoUringBuffers
    {
        get => _ioUringBuffers;
        set
        {
            if (value is < 8 or > 4096)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "IoUringBuffers must be from 8 through 4096.");
            }

            if (ProxyRunning && value != _ioUringBuffers)
            {
                throw new InvalidOperationException(nameof(IoUringBuffers) + RunningChangeSuffix);
            }

            _ioUringBuffers = value;
            _ioUringBuffersExplicit = true;
        }
    }

    internal int EffectiveIoUringShards() =>
        _ioUringShardsExplicit ? _ioUringShards : ResolveIoUringCount("TITANIUM_IO_URING_SHARDS", 1, 16, _ioUringShards);

    internal int EffectiveIoUringBuffers() =>
        _ioUringBuffersExplicit ? _ioUringBuffers : ResolveIoUringCount("TITANIUM_IO_URING_BUFFERS", 8, 4096, _ioUringBuffers);

    /// <summary>
    ///     True when managed QUIC on this proxy should open the Linux <c>io_uring</c> UDP transport.
    /// </summary>
    internal bool ResolveQuicUseIoUring()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        return _linuxTransport switch
        {
            LinuxTransportMode.IoUring => true,
            LinuxTransportMode.Epoll or LinuxTransportMode.NetworkStream => false,
            _ => LinuxIoUringProbe.IsEnvRequested(),
        };
    }

    private static int ResolveIoUringCount(string variable, int minimum, int maximum, int fallback)
    {
        if (int.TryParse(Environment.GetEnvironmentVariable(variable), out int parsed) && parsed >= minimum && parsed <= maximum)
        {
            return parsed;
        }

        return fallback;
    }

    internal static bool ChromeFingerprintEnabled() =>
        !string.Equals(Environment.GetEnvironmentVariable("TITANIUM_TLS_FINGERPRINT"), "0", StringComparison.Ordinal);

    private void ApplyManagedStackSuiteSwitch()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("TWP_MANAGED_TLS"), "1", StringComparison.Ordinal))
        {
            _useManagedTlsStack = true;
            _useManagedQuicStack = true;
        }
    }

    /// <summary>
    ///     <c>TITANIUM_MANAGED_STACK</c> values <c>0</c> and <c>false</c> force the platform stacks.
    ///     Applied after <see cref="ApplyManagedStackSuiteSwitch" /> so the kill switch wins.
    /// </summary>
    private void ApplyManagedStackKillSwitch()
    {
        var value = Environment.GetEnvironmentVariable("TITANIUM_MANAGED_STACK");
        if (string.Equals(value, "0", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
        {
            _useManagedTlsStack = false;
            _useManagedQuicStack = false;
        }
    }

    private void AssignManagedStack(ref bool field, bool value, string name)
    {
        if (ProxyRunning && value != field)
        {
            throw new System.InvalidOperationException(name + RunningChangeSuffix);
        }

        field = value;
    }

    internal void RejectUpstreamFingerprint(ClusterHttpClientConfig? http)
    {
        if (string.IsNullOrWhiteSpace(http?.Fingerprint))
        {
            return;
        }

        if (!_useManagedTlsStack)
        {
            throw new ManagedStackRequiredException("Upstream fingerprint evasion", nameof(UseManagedTlsStack));
        }

        throw new NotSupportedException(
            "httpClient.fingerprint requests a browser ClientHello. The managed stack still sends its built-in hello, so the handshake is refused.");
    }

    internal TlsStream CreateManagedTlsStream(System.IO.Stream inner, bool leaveInnerStreamOpen) =>
        new(inner, leaveInnerStreamOpen, ManagedTlsOptions());

    internal TlsStreamOptions? ManagedTlsOptions()
    {
        if (!_allowManagedStackUnderFips && !_useChromeFingerprintForManagedTls)
        {
            return null;
        }

        return new TlsStreamOptions
        {
            AllowManagedStackUnderFips = _allowManagedStackUnderFips,
            FingerprintProfile = ManagedFingerprintProfile(),
            Tickets = ServerSessionTickets,
        };
    }

    private MemoryTicketProtector? _serverSessionTickets;

    /// <summary>
    ///     The ticket protector a managed <em>server</em> handshake uses to issue TLS 1.3 session
    ///     tickets. Without it the engine never sends <c>NewSessionTicket</c>, so no client — a browser,
    ///     an <c>HttpClient</c> pool, or the load probe — can ever resume against this listener, and
    ///     every request pays a full handshake.
    ///     <para>
    ///         One protector per process so tickets issued by any listener validate on any other, which
    ///         is what a client rotating connections across listeners expects. It is created lazily on
    ///         the first managed server handshake (never for a proxy that only dials out) and disposed
    ///         with the proxy. Key rotation is the protector's own 24-hour window.
    ///     </para>
    /// </summary>
    private MemoryTicketProtector ServerSessionTickets =>
        Interlocked.CompareExchange(ref _serverSessionTickets, null, null) ?? CreateServerSessionTickets();

    private MemoryTicketProtector CreateServerSessionTickets()
    {
        var created = new MemoryTicketProtector();
        MemoryTicketProtector? prior = Interlocked.CompareExchange(ref _serverSessionTickets, created, null);
        if (prior is not null)
        {
            created.Dispose();
            return prior;
        }

        return created;
    }

    /// <summary>
    ///     The ClientHello profile outbound managed handshakes use, over TCP and over QUIC alike.
    ///     Null keeps the built-in hello. FIPS mode reduces the profile's fidelity inside the engine rather
    ///     than dropping it here, so a FIPS override still sends the captured shape.
    /// </summary>
    internal TlsFingerprintProfile? ManagedFingerprintProfile() =>
        _useChromeFingerprintForManagedTls ? TlsFingerprintProfiles.Chrome : null;

    private void EnsureManagedStackAllowedUnderFips()
    {
        string? refusal = FipsEnvironment.ManagedStackRefusal(
            _useManagedTlsStack || _useManagedQuicStack, _allowManagedStackUnderFips);
        if (refusal is not null)
        {
            // Library and omitted-config callers fall back. A config file that explicitly requests
            // the managed stacks under FIPS is still rejected by TwpConfigValidator.
            _useManagedTlsStack = false;
            _useManagedQuicStack = false;
            if (System.Threading.Interlocked.Exchange(ref _fipsFallbackWarned, 1) == 0)
            {
                logger.LogWarning(
                    "FIPS mode is on. The managed TLS and QUIC stacks fell back to the platform stacks. Set AllowManagedStackUnderFips or TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1 to keep the managed stacks on the FIPS-approved algorithm set.");
            }

            return;
        }

        if ((_useManagedTlsStack || _useManagedQuicStack) && FipsEnvironment.IsEnabled()
            && System.Threading.Interlocked.Exchange(ref _fipsOverrideWarned, 1) == 0)
        {
            logger.LogWarning(
                "FIPS mode is on and the managed stack override is set. Fingerprint fidelity is reduced and the managed stack is not FIPS-validated.");
        }
    }
}
