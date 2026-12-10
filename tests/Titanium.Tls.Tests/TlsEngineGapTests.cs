using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls.Tests.Support;

namespace Titanium.Tls.Tests;

/// <summary>
/// Branches around an idle engine and a finished handshake: cleartext alerts, record skips,
/// key-log lines, and the slow path of the single-flight gate.
/// </summary>
[TestClass]
public sealed class TlsEngineGapTests
{
    [TestMethod]
    public void PlatformKeccakAndShortShakeOutputsMatchTheManagedSponge()
    {
        IKeccak platform = Keccak.Create();
        IKeccak managed = Keccak.Create(forceManaged: true);
        byte[] input = [1, 2, 3, 4, 5, 6, 7];
        var platformSha = new byte[32];
        var managedSha = new byte[32];
        platform.Sha3_256(input, platformSha);
        managed.Sha3_256(input, managedSha);
        CollectionAssert.AreEqual(platformSha, managedSha);
        var platformShake128 = new byte[7];
        var managedShake128 = new byte[7];
        platform.Shake128(input, platformShake128);
        managed.Shake128(input, managedShake128);
        CollectionAssert.AreEqual(platformShake128, managedShake128);
        var platformShake256 = new byte[7];
        var managedShake256 = new byte[7];
        platform.Shake256(input, platformShake256);
        managed.Shake256(input, managedShake256);
        CollectionAssert.AreEqual(platformShake256, managedShake256);
        var platformWide = new byte[64];
        var managedWide = new byte[64];
        platform.Sha3_512(input, platformWide);
        managed.Sha3_512(input, managedWide);
        CollectionAssert.AreEqual(platformWide, managedWide);
        Assert.Throws<ArgumentException>(() => managed.Sha3_256(input, new byte[16]));
        Assert.Throws<ArgumentException>(() => managed.Sha3_512(input, new byte[16]));
    }

    [TestMethod]
    public void ACleartextAlertIsSevenBytesBeforeAnyKeyExists()
    {
        using var engine = new TlsEngine(TlsRole.Client, serverName: "localhost");
        var destination = new byte[16];
        int written = engine.ProtectAlert(2, 10, destination);
        Assert.AreEqual(7, written);
        CollectionAssert.AreEqual(new byte[] { 21, 3, 3, 0, 2, 2, 10 }, destination[..7]);
        Assert.ThrowsExactly<InvalidOperationException>(() => engine.ProtectApplication([1], destination));
        Assert.IsFalse(engine.TryCopyEarlyTrafficSecret(destination));
        Assert.AreEqual(0, engine.CopyEarlyApplicationData(destination));
        engine.WriteKeyLog(new CountingSink());
    }

    [TestMethod]
    public void AFinishedHandshakeRejectsAnOversizedRecordAndLogsSecrets()
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        var output = new TlsOutput();
        client.Advance([], out _, output);
        using var server = ScriptedServer.Accept(output.Bytes.ToArray());
        client.Advance(server.Flight(), out _, output);
        client.Resume(true, output);
        Assert.AreEqual(TlsEngineState.Connected, client.State);

        Assert.ThrowsExactly<InvalidOperationException>(() => client.ProtectApplication(new byte[TlsRecordProtector.MaxPlaintext + 1], new byte[32]));
        var sink = new CountingSink();
        client.WriteKeyLog(sink);
        Assert.IsTrue(sink.Lines >= 3);

        var output2 = new TlsOutput();
        Assert.AreEqual(DirectRecordKind.Skip, client.TryDirectRecord(new byte[4], new byte[8], output2, out _, out _));
        byte[] shortCipher = [23, 3, 3, 0, 1, 0];
        Assert.AreEqual(DirectRecordKind.Skip, client.TryDirectRecord(shortCipher, new byte[8], output2, out _, out _));
        byte[] huge = [23, 3, 3, 0xFF, 0xFF];
        Assert.AreEqual(DirectRecordKind.Skip, client.TryDirectRecord(huge, new byte[8], output2, out _, out _));
    }

    [TestMethod]
    public void TheSecondCallerWaitsAndACancelReleasesTheCount()
    {
        var gate = new SingleFlightGate();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        ExpectCancel(() => gate.EnterAsync(canceled.Token).AsTask().GetAwaiter().GetResult());

        gate.Enter();
        var worker = Task.Run(() =>
        {
            gate.Enter();
            gate.Exit();
        });
        Assert.IsTrue(SpinWait.SpinUntil(() => GateState(gate) >= 2, TimeSpan.FromSeconds(2)));
        gate.Exit();
        Assert.IsTrue(worker.Wait(TimeSpan.FromSeconds(2)));

        gate.Enter();
        using var cancelWait = new CancellationTokenSource();
        Task waiting = Task.Run(() => gate.EnterAsync(cancelWait.Token).AsTask());
        Assert.IsTrue(SpinWait.SpinUntil(() => GateState(gate) >= 2, TimeSpan.FromSeconds(2)));
        cancelWait.Cancel();
        ExpectCancel(() => waiting.GetAwaiter().GetResult());
        gate.Exit();

        using var profiled = new TlsEngine(TlsRole.Client, serverName: "localhost")
        {
            FingerprintProfile = new ThrowingProfile(new InvalidOperationException("missing share")),
        };
        var profileOutput = new TlsOutput();
        profiled.Advance([], out _, profileOutput);
        Assert.AreEqual(TlsEngineState.Closed, profiled.State);
        Assert.AreEqual(80, profiled.LastLocalAlert);

        using var violated = new TlsEngine(TlsRole.Client, serverName: "localhost")
        {
            FingerprintProfile = new ThrowingProfile(new InvalidOperationException("bad template")),
        };
        violated.Advance([], out _, profileOutput);
        Assert.AreEqual(TlsEngineState.Closed, violated.State);

        using var chrome = new TlsEngine(TlsRole.Client, serverName: "example.com")
        {
            FingerprintProfile = TlsFingerprintProfiles.Chrome,
            ApplicationProtocols = ["h2", "http/1.1"],
        };
        var chromeOutput = new TlsOutput();
        chrome.Advance([], out _, chromeOutput);
        Assert.AreNotEqual(TlsEngineState.Closed, chrome.State);
        Assert.IsTrue(chromeOutput.Bytes.Length > 200);
    }

    [TestMethod]
    public void ApplicationSettingsAreSentBeforeTheClientFinished()
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost")
        {
            ApplicationProtocols = ["h2"],
            OfferApplicationSettings = true,
        };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        using var server = ScriptedServer.Accept(output.Bytes.ToArray(), applicationSettings: true);
        client.Advance(server.Flight(), out _, output);
        client.Resume(true, output);
        Assert.AreEqual(TlsEngineState.Connected, client.State);
        byte[][] messages = server.ClientHandshakeMessages(output.Bytes.ToArray());
        Assert.AreEqual(8, messages[0][0]);
        Assert.AreEqual(20, messages[1][0]);

        using var rejected = new TlsEngine(TlsRole.Client, serverName: "localhost") { OfferApplicationSettings = true };
        var rejectedOutput = new TlsOutput();
        rejected.Advance([], out _, rejectedOutput);
        using var settingsOnly = ScriptedServer.Accept(rejectedOutput.Bytes.ToArray(), settingsOnly: true);
        rejected.Advance(settingsOnly.Flight(), out _, rejectedOutput);
        Assert.AreEqual(TlsEngineState.Closed, rejected.State);
        Assert.AreEqual(47, rejected.LastLocalAlert);
    }

    [TestMethod]
    public void ACleartextRecordAfterTheHandshakeIsAFatalAlert()
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        var output = new TlsOutput();
        client.Advance([], out _, output);
        client.Advance([21, 3, 3, 0, 1, 2], out _, output);
        Assert.AreEqual(TlsEngineState.Closed, client.State);
        client.Advance([22, 3, 3, 0, 1, 0], out int consumed, output);
        Assert.AreEqual(0, consumed);
        Assert.ThrowsExactly<InvalidOperationException>(() => client.Resume(true, output));

        using var connected = new TlsEngine(TlsRole.Client, serverName: "localhost");
        connected.Advance([], out _, output);
        using var server = ScriptedServer.Accept(output.Bytes.ToArray());
        connected.Advance(server.Flight(), out _, output);
        connected.Resume(true, output);
        Assert.AreEqual(TlsEngineState.Connected, connected.State);
        connected.Advance([21, 3, 3, 0, 2, 2, 0], out _, output);
        Assert.AreEqual(TlsEngineState.Closed, connected.State);

        using var renegotiating = new TlsEngine(TlsRole.Client, serverName: "localhost");
        renegotiating.Advance([], out _, output);
        using var peer = ScriptedServer.Accept(output.Bytes.ToArray());
        renegotiating.Advance(peer.Flight(), out _, output);
        renegotiating.Resume(true, output);
        renegotiating.Advance([22, 3, 3, 0, 4, 1, 0, 0, 0], out _, output);
        Assert.AreEqual(TlsEngineState.Closed, renegotiating.State);
        Assert.AreEqual(10, renegotiating.LastLocalAlert);
    }

    [TestMethod]
    public void FipsProbesAndManagedKeccakCoverTheFallbackPaths()
    {
        try
        {
            FipsEnvironment.Use(new FixedFipsProbe { IsWindows = true, WindowsEnabled = 1 });
            Assert.IsTrue(FipsEnvironment.IsEnabled());
            Assert.IsNotNull(FipsEnvironment.ManagedStackRefusal(managedRequested: true, configOverride: false));
            Assert.IsNull(FipsEnvironment.ManagedStackRefusal(managedRequested: false, configOverride: false));
            Assert.IsNull(FipsEnvironment.ManagedStackRefusal(managedRequested: true, configOverride: true));
            Assert.IsFalse(FipsEnvironment.Evaluate(new FixedFipsProbe { IsMacOs = true }));
            Assert.IsFalse(FipsEnvironment.Evaluate(new FixedFipsProbe()));
            Assert.IsFalse(FipsEnvironment.Evaluate(new FixedFipsProbe { IsLinux = true }));
            Assert.IsFalse(FipsEnvironment.Evaluate(new FixedFipsProbe { IsLinux = true, LinuxFile = "0\n" }));
            Assert.IsTrue(FipsEnvironment.Evaluate(new FixedFipsProbe { IsLinux = true, LinuxFile = "1\n" }));
            Assert.IsFalse(FipsEnvironment.Evaluate(new FixedFipsProbe { IsWindows = true, WindowsEnabled = 0 }));
        }
        finally
        {
            FipsEnvironment.Reset();
        }

        IKeccak keccak = Keccak.Create(forceManaged: true);
        var sha256 = new byte[32];
        var sha512 = new byte[64];
        var shake = new byte[16];
        keccak.Sha3_256([1, 2, 3], sha256);
        keccak.Sha3_512([1, 2, 3], sha512);
        keccak.Shake128([1, 2, 3], shake);
        keccak.Shake256([1, 2, 3], shake);
        Assert.IsTrue(sha256[0] != 0 || sha512[0] != 0);

        var id = new byte[32];
        id[0] = 9;
        var master = new byte[48];
        var clientVerify = new byte[12];
        var serverVerify = new byte[12];
        master[0] = 4;
        clientVerify[0] = 5;
        serverVerify[0] = 6;
        Tls12ServerSessions.Store([1, 2, 3], SessionTestFactory.Session(master, clientVerify, serverVerify, 0xC02F, true, "h2", "thumb", 100));
        Assert.IsFalse(Tls12ServerSessions.TryCopy([1, 2, 3], 50, new byte[48], new byte[12], new byte[12], out _));
        Tls12ServerSessions.Store(id, SessionTestFactory.Session((byte[])master.Clone(), (byte[])clientVerify.Clone(), (byte[])serverVerify.Clone(), 0xC02F, true, "h2", "thumb", 100));
        var copied = new byte[48];
        Assert.IsTrue(Tls12ServerSessions.TryCopy(id, 50, copied, new byte[12], new byte[12], out Tls12ServerSessions.Tls12Copied resumed));
        ushort cipher = resumed.Cipher;
        bool ems = resumed.ExtendedMasterSecret;
        string? alpn = resumed.Alpn;
        string thumb = resumed.Thumbprint;
        Assert.AreEqual(0xC02F, cipher);
        Assert.IsTrue(ems);
        Assert.AreEqual("h2", alpn);
        Assert.AreEqual("thumb", thumb);
        Assert.AreEqual(4, copied[0]);
        Tls12ServerSessions.Store(id, SessionTestFactory.Session(new byte[48], new byte[12], new byte[12], 0xC02B, false, null, "next", 200));
        Assert.IsFalse(Tls12ServerSessions.TryCopy(id, 201, new byte[48], new byte[12], new byte[12], out _));
    }

    private sealed class ThrowingProfile : TlsFingerprintProfile
    {
        private readonly Exception _error;

        internal ThrowingProfile(Exception error) => _error = error;

        public override string Name => "gap";

        public override string Version => "1";

        public override TlsFingerprintFidelity Fidelity => TlsFingerprintFidelity.ReducedFipsPolicy;

        public override void BuildClientHello(ClientHelloContext context, IBufferWriter<byte> destination) => throw _error;
    }

    private static void ExpectCancel(Action action)
    {
        try
        {
            action();
            Assert.Fail("The gate accepted a cancelled waiter.");
        }
        catch (OperationCanceledException)
        {
        }
    }

    private sealed class FixedFipsProbe : IFipsProbe
    {
        public bool IsWindows { get; init; }

        public bool IsLinux { get; init; }

        public bool IsMacOs { get; init; }

        public int? WindowsEnabled { get; init; }

        public string? LinuxFile { get; init; }
    }

    private sealed class CountingSink : ITlsKeyLogSink
    {
        internal int Lines { get; private set; }

        public void Write(string line)
        {
            Assert.IsFalse(string.IsNullOrEmpty(line));
            Lines++;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_state")]
    private static extern ref int GateState(SingleFlightGate gate);
}
