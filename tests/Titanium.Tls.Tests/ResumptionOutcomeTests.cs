using System;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
///     Ticket issuance and PSK acceptance, told apart by the reason the server recorded. The client is the
///     engine, and the cases that need a different offer shape set the engine's test knob rather than editing
///     a built hello, so the transcript stays consistent and the handshake can actually complete.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class ResumptionOutcomeTests
{
    private const long Clock = 1_000;

    /// <summary>A well-formed <c>psk_key_exchange_modes</c> body naming only <c>psk_ke</c>.</summary>
    private static readonly byte[] PskKeOnly = [0x01, 0x00];

    [TestMethod]
    public void AClientWithACacheOffersPskDheKeAndOneWithoutItOffersNothing()
    {
        using var cache = new MemoryTlsSessionCache();
        using (var cached = new TlsEngine(TlsRole.Client, serverName: "localhost", cache: cache))
        {
            var output = new TlsOutput();
            cached.Advance([], out _, output);
            byte[] hello = output.Bytes.ToArray();
            Assert.IsTrue(HasExtension(hello, ExtensionType.PskKeyExchangeModes), "a cache-bearing client must offer psk_key_exchange_modes");
            CollectionAssert.AreEqual(
                new byte[] { 0x01, 0x01 },
                ExtensionBody(hello, ExtensionType.PskKeyExchangeModes).ToArray(),
                "the only mode offered is psk_dhe_ke");
        }

        using (var bare = new TlsEngine(TlsRole.Client, serverName: "localhost"))
        {
            var output = new TlsOutput();
            bare.Advance([], out _, output);
            Assert.IsFalse(
                HasExtension(output.Bytes.ToArray(), ExtensionType.PskKeyExchangeModes),
                "a client that cannot store a ticket must not offer a PSK mode");
        }
    }

    [TestMethod]
    public void ADualStackHelloAlsoOffersPskDheKeSoAPooledClientCanResume()
    {
        // TitaniumHttpHandler leaves EnabledSslProtocols at None, so its hello offers TLS 1.2 as well. A client
        // in that shape must still offer psk_key_exchange_modes, or it could never be issued a ticket and no
        // pooled connection could ever resume.
        using var cache = new MemoryTlsSessionCache();
        using var dual = new TlsEngine(TlsRole.Client, serverName: "localhost", cache: cache)
        {
            EnabledProtocols = System.Security.Authentication.SslProtocols.None,
        };
        var output = new TlsOutput();
        dual.Advance([], out _, output);
        byte[] hello = output.Bytes.ToArray();
        Assert.IsTrue(HasExtension(hello, ExtensionType.SupportedVersions), "a dual-stack hello offers both versions");
        Assert.IsTrue(HasExtension(hello, ExtensionType.PskKeyExchangeModes), "and it still asks to resume");

        using var legacy = new TlsEngine(TlsRole.Client, serverName: "localhost", cache: cache)
        {
            EnabledProtocols = System.Security.Authentication.SslProtocols.Tls12,
        };
        var legacyOutput = new TlsOutput();
        legacy.Advance([], out _, legacyOutput);
        Assert.IsFalse(
            HasExtension(legacyOutput.Bytes.ToArray(), ExtensionType.PskKeyExchangeModes),
            "a TLS 1.2-only hello has no TLS 1.3 resumption to offer");
    }

    [TestMethod]
    public void TheServerRecordsResumedOnTheSecondHandshake()
    {
        using X509Certificate2 leaf = ServerHandshakeTests.Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = Clock };
        using var cache = new MemoryTlsSessionCache();
        using (Exchange first = Run(leaf, tickets, cache, Clock))
        {
            Assert.AreEqual(TlsResumptionOutcome.NoPskExtension, first.Server.ResumptionOutcome,
                "the first hello asks to resume but has no ticket to present");
            Assert.IsTrue(first.TicketIssued, "the first handshake has to issue the ticket the second one resumes");
        }

        using Exchange second = Run(leaf, tickets, cache, Clock + 1);
        Assert.AreEqual(TlsResumptionOutcome.Resumed, second.Server.ResumptionOutcome);
        Assert.IsTrue(second.Server.AcceptedResumption);
        Assert.AreEqual(TlsEngineState.Connected, second.Client.State);
    }

    [TestMethod]
    public void AListenerWithoutAProtectorRecordsNoTicketProtector()
    {
        using X509Certificate2 leaf = ServerHandshakeTests.Certificate();
        using var cache = new MemoryTlsSessionCache();
        using Exchange bare = Run(leaf, tickets: null, cache: cache, clock: Clock);
        Assert.AreEqual(TlsResumptionOutcome.NoTicketProtector, bare.Server.ResumptionOutcome);
        Assert.AreEqual(TlsEngineState.Connected, bare.Server.State, "a listener without a protector still completes the handshake");
        Assert.IsFalse(bare.Server.AcceptedResumption);
        Assert.IsFalse(bare.TicketIssued, "a listener with no protector issues no ticket");
    }

    [TestMethod]
    public void AClientWithNoPskExtensionRecordsNoPskExtension()
    {
        using X509Certificate2 leaf = ServerHandshakeTests.Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = Clock };
        using Exchange exchange = Run(leaf, tickets, cache: null, Clock);
        Assert.AreEqual(TlsResumptionOutcome.NoPskExtension, exchange.Server.ResumptionOutcome);
        Assert.IsFalse(exchange.TicketIssued, "a client with no cache has nowhere to keep a ticket");
    }

    [TestMethod]
    public void AClientOfferingOnlyPskKeRecordsNoDheKeyExchange()
    {
        using X509Certificate2 leaf = ServerHandshakeTests.Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = Clock };
        using var cache = new MemoryTlsSessionCache();
        using (Exchange primed = Run(leaf, tickets, cache, Clock))
        {
            Assert.IsTrue(primed.TicketIssued);
        }

        // A ticket in hand, but the client offers only psk_ke: the DHE key exchange is what keeps a resumed
        // handshake forward secret, so this server refuses the ticket and falls back to a full handshake.
        using Exchange trimmed = Run(leaf, tickets, cache, Clock + 1, pskModes: PskKeOnly);
        Assert.AreEqual(TlsResumptionOutcome.NoDheKeyExchange, trimmed.Server.ResumptionOutcome);
        Assert.AreEqual(TlsEngineState.Connected, trimmed.Server.State, "a refused ticket falls back to a full handshake");
        Assert.IsFalse(trimmed.Server.AcceptedResumption);

        // The fallback issues a fresh ticket, so the handshake after it resumes again.
        using Exchange recovered = Run(leaf, tickets, cache, Clock + 2);
        Assert.AreEqual(TlsResumptionOutcome.Resumed, recovered.Server.ResumptionOutcome);
    }

    [TestMethod]
    public void AResumedHandshakeSharesTheTicketPskAndStillRejectsPskKeOnly()
    {
        using X509Certificate2 leaf = ServerHandshakeTests.Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = Clock };
        using var cache = new MemoryTlsSessionCache();
        using (Exchange primed = Run(leaf, tickets, cache, Clock))
        {
            Assert.IsTrue(primed.TicketIssued);
        }

        using (Exchange resumed = Run(leaf, tickets, cache, Clock + 1))
        {
            Assert.AreEqual(TlsResumptionOutcome.Resumed, resumed.Server.ResumptionOutcome);
            Assert.IsTrue(resumed.Server.AcceptedResumption);
            Assert.AreEqual(TlsEngineState.Connected, resumed.Server.State);
            Assert.AreEqual(TlsEngineState.Connected, resumed.Client.State);
            Assert.AreNotEqual((NamedGroup)0, resumed.Server.NegotiatedGroup, "psk_dhe_ke still performs a key exchange on resume");

            byte[] payload = [1, 2, 3, 4, 5, 6, 7];
            byte[] record = new byte[128];
            int written = resumed.Client.ProtectApplication(payload, record);
            resumed.Server.Advance(record.AsSpan(0, written), out _, new TlsOutput());
            byte[] plain = new byte[payload.Length];
            Assert.AreEqual(payload.Length, resumed.Server.ReadPlaintext(plain));
            CollectionAssert.AreEqual(payload, plain, "both sides share the PSK-derived handshake keys");

            written = resumed.Server.ProtectApplication(payload, record);
            resumed.Client.Advance(record.AsSpan(0, written), out _, new TlsOutput());
            byte[] back = new byte[payload.Length];
            Assert.AreEqual(payload.Length, resumed.Client.ReadPlaintext(back));
            CollectionAssert.AreEqual(payload, back);
        }

        using Exchange trimmed = Run(leaf, tickets, cache, Clock + 2, pskModes: PskKeOnly);
        Assert.AreEqual(TlsResumptionOutcome.NoDheKeyExchange, trimmed.Server.ResumptionOutcome);
        Assert.IsFalse(trimmed.Server.AcceptedResumption, "a missing psk_dhe_ke is still refused");
        Assert.AreEqual(TlsEngineState.Connected, trimmed.Server.State, "the refused ticket falls back to a full handshake");
    }

    [TestMethod]
    public void AClientThatOffersNoModeListAtAllRecordsNoPskExtension()
    {
        using X509Certificate2 leaf = ServerHandshakeTests.Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = Clock };
        using var cache = new MemoryTlsSessionCache();
        using (Exchange primed = Run(leaf, tickets, cache, Clock))
        {
            Assert.IsTrue(primed.TicketIssued);
        }

        // A ticket in hand and no mode list: the client cannot present the ticket, so it offers neither
        // extension and the server sees an ordinary full handshake.
        using Exchange stripped = Run(leaf, tickets, cache, Clock + 1, pskModes: []);
        Assert.AreEqual(TlsResumptionOutcome.NoPskExtension, stripped.Server.ResumptionOutcome);
        Assert.AreEqual(TlsEngineState.Connected, stripped.Server.State);
        Assert.IsFalse(stripped.Server.AcceptedResumption);
    }

    [TestMethod]
    public void AHelloCarryingPreSharedKeyWithoutAModeListIsMissingExtension()
    {
        // The engine's own client never builds this shape, so it is built here by removing the modes extension
        // from a hello that still carries pre_shared_key. RFC 8446 section 4.2.9 makes that missing_extension.
        using X509Certificate2 leaf = ServerHandshakeTests.Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = Clock };
        using var cache = new MemoryTlsSessionCache();
        using (Exchange primed = Run(leaf, tickets, cache, Clock))
        {
            Assert.IsTrue(primed.TicketIssued);
        }

        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost", cache: cache) { UnixTimeSeconds = Clock + 1 };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        byte[] hello = WithoutExtension(output.Bytes.ToArray(), ExtensionType.PskKeyExchangeModes);
        Assert.IsTrue(HasExtension(hello, ExtensionType.PreSharedKey), "the hello still carries pre_shared_key");

        using var server = new TlsEngine(TlsRole.Server) { UnixTimeSeconds = Clock + 1 };
        server.Advance(hello, out _, output);
        server.Resume(_ => new TlsServerSelection { Certificate = leaf, Tickets = tickets }, output);
        Assert.AreEqual(TlsResumptionOutcome.NoDheKeyExchange, server.ResumptionOutcome);
        Assert.AreEqual((byte)109, server.LastLocalAlert, "a pre_shared_key with no mode list is missing_extension");
        Assert.AreEqual(TlsEngineState.Closed, server.State);
    }

    [TestMethod]
    public void AnUnreadableModesExtensionIsReportedAsMalformed()
    {
        using X509Certificate2 leaf = ServerHandshakeTests.Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = Clock };
        using var cache = new MemoryTlsSessionCache();
        using (Exchange primed = Run(leaf, tickets, cache, Clock))
        {
            Assert.IsTrue(primed.TicketIssued);
        }

        // A count that disagrees with the body length is a decode error, not a mode the server rejects.
        using Exchange broken = Run(leaf, tickets, cache, Clock + 1, pskModes: [0x03, 0x01]);
        Assert.AreEqual(TlsResumptionOutcome.MalformedExtension, broken.Server.ResumptionOutcome);
        Assert.AreEqual((byte)HandshakeAlert.DecodeError, broken.Server.LastLocalAlert);
    }

    [TestMethod]
    public void ATamperedTicketRecordsTicketInvalid()
    {
        using X509Certificate2 leaf = ServerHandshakeTests.Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = Clock };
        using var cache = new MemoryTlsSessionCache();
        using (Exchange primed = Run(leaf, tickets, cache, Clock))
        {
            Assert.IsTrue(primed.TicketIssued);
        }

        Assert.IsTrue(cache.TryGet("localhost", "tls", Clock + 1, out TlsResumptionTicket stored));
        stored.Ticket[^1] ^= 0xFF;
        using Exchange tampered = Run(leaf, tickets, cache, Clock + 1);
        Assert.AreEqual(TlsResumptionOutcome.TicketInvalid, tampered.Server.ResumptionOutcome);
        Assert.AreEqual(TlsEngineState.Connected, tampered.Server.State, "an unreadable ticket falls back to a full handshake");
    }

    [TestMethod]
    public void ATicketBoundToAnotherLeafRecordsMetadataMismatch()
    {
        using X509Certificate2 leaf = ServerHandshakeTests.Certificate();
        using X509Certificate2 other = ServerHandshakeTests.Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = Clock };
        using var cache = new MemoryTlsSessionCache();
        using (Exchange primed = Run(leaf, tickets, cache, Clock))
        {
            Assert.IsTrue(primed.TicketIssued);
        }

        using Exchange swapped = Run(other, tickets, cache, Clock + 1);
        Assert.AreEqual(TlsResumptionOutcome.MetadataMismatch, swapped.Server.ResumptionOutcome);
        Assert.AreEqual(TlsEngineState.Connected, swapped.Server.State, "a ticket for another leaf falls back to a full handshake");
    }

    [TestMethod]
    public void AFlippedBinderRecordsBinderMismatchAndAlerts()
    {
        using X509Certificate2 leaf = ServerHandshakeTests.Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = Clock };
        using var cache = new MemoryTlsSessionCache();
        using (Exchange primed = Run(leaf, tickets, cache, Clock))
        {
            Assert.IsTrue(primed.TicketIssued);
        }

        using Exchange flipped = Run(leaf, tickets, cache, Clock + 1, editBinder: true);
        Assert.AreEqual(TlsResumptionOutcome.BinderMismatch, flipped.Server.ResumptionOutcome);
        Assert.AreEqual((byte)51, flipped.Server.LastLocalAlert, "a binder mismatch is decrypt_error");
        Assert.AreEqual(TlsEngineState.Closed, flipped.Server.State);
    }

    [TestMethod]
    public void ARequestedClientCertificateRecordsWhyResumptionWasSkipped()
    {
        using X509Certificate2 leaf = ServerHandshakeTests.Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = Clock };
        using var cache = new MemoryTlsSessionCache();
        using (Exchange primed = Run(leaf, tickets, cache, Clock))
        {
            Assert.IsTrue(primed.TicketIssued);
        }

        using Exchange request = Run(
            leaf,
            tickets,
            cache,
            Clock + 1,
            selection: () => new TlsServerSelection
            {
                Certificate = leaf,
                Tickets = tickets,
                RequestClientCertificate = true,
            });
        Assert.AreEqual(TlsResumptionOutcome.ClientCertificateRequested, request.Server.ResumptionOutcome);
        Assert.IsFalse(
            request.Server.AcceptedResumption,
            "a ticket does not carry a client certificate, so resuming would skip CertificateRequest");
    }

    [TestMethod]
    public void AClientThatOfferedNoModesIsSentNoTicket()
    {
        using X509Certificate2 leaf = ServerHandshakeTests.Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = Clock };
        using var cache = new MemoryTlsSessionCache();

        // A fresh cache would normally offer the modes; suppressing them models a peer that cannot present a
        // ticket on a later handshake. The server completes the handshake and spends no ticket on it.
        using Exchange exchange = Run(leaf, tickets, cache, Clock, pskModes: []);
        Assert.AreEqual(TlsEngineState.Connected, exchange.Server.State);
        Assert.IsFalse(exchange.TicketIssued, "no NewSessionTicket may be spent on a client that could not use it");
        Assert.IsFalse(cache.TryGet("localhost", "tls", Clock, out _), "nothing was stored, so the cache stays empty");
    }

    [TestMethod]
    public void AClientThatOfferedPskDheKeIsSentATicket()
    {
        using X509Certificate2 leaf = ServerHandshakeTests.Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = Clock };
        using var cache = new MemoryTlsSessionCache();
        using Exchange exchange = Run(leaf, tickets, cache, Clock);
        Assert.IsTrue(exchange.TicketIssued);
        Assert.IsTrue(cache.TryGet("localhost", "tls", Clock, out _));
    }

    [TestMethod]
    public void AClientThatDropsToTls12DiscardsTheTicketItOffered()
    {
        using X509Certificate2 leaf = ServerHandshakeTests.Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = Clock };
        using var cache = new MemoryTlsSessionCache();
        using (Exchange primed = Run(leaf, tickets, cache, Clock))
        {
            Assert.IsTrue(primed.TicketIssued);
        }

        // The client offers both versions and a ticket in hand; the server picks TLS 1.2. The ticket cannot be
        // used on this handshake, so the engine drops it rather than holding a TLS 1.3 secret for a TLS 1.2
        // connection's lifetime.
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost", cache: cache)
        {
            EnabledProtocols = System.Security.Authentication.SslProtocols.None,
            UnixTimeSeconds = Clock + 1,
        };
        using var server = new TlsEngine(TlsRole.Server)
        {
            EnabledProtocols = System.Security.Authentication.SslProtocols.Tls12,
            UnixTimeSeconds = Clock + 1,
        };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        Assert.IsTrue(HasExtension(output.Bytes.ToArray(), ExtensionType.PskKeyExchangeModes),
            "the dual-stack hello asks to resume before the version is known");

        server.Advance(output.Bytes.ToArray(), out _, output);
        server.Resume(_ => new TlsServerSelection { Certificate = leaf, Tickets = tickets }, output);
        client.Advance(output.Bytes.ToArray(), out _, output);
        Assert.AreEqual(0, client.LastLocalAlert, "the dual-stack client must accept a TLS 1.2 answer");
        Assert.IsFalse(client.IsResumption, "a TLS 1.2 handshake cannot resume a TLS 1.3 ticket");
        Assert.IsFalse(server.AcceptedResumption, "the server never considered the ticket it could not use");

        // The ticket stays in the cache for a later TLS 1.3 handshake.
        Assert.IsTrue(cache.TryGet("localhost", "tls", Clock + 1, out _), "the TLS 1.2 fallback must not evict the ticket");
    }

    [TestMethod]
    public void ACertificateWithoutAPrivateKeyCannotSignAResaumptionHandshake()
    {
        using X509Certificate2 withKey = ServerHandshakeTests.Certificate();
        using X509Certificate2 publicOnly = X509CertificateLoader.LoadCertificate(withKey.Export(X509ContentType.Cert));
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = Clock };
        using var cache = new MemoryTlsSessionCache();
        using Exchange exchange = Run(publicOnly, tickets, cache, Clock);
        Assert.AreEqual(TlsEngineState.Closed, exchange.Server.State, "a listener with no signer cannot complete a handshake");
        Assert.AreEqual((byte)40, exchange.Server.LastLocalAlert, "no usable signer is handshake_failure");
    }

    /// <summary>Runs one exchange and records whether the client received a ticket.</summary>
    private static Exchange Run(
        X509Certificate2 leaf,
        MemoryTicketProtector? tickets,
        MemoryTlsSessionCache? cache,
        long clock,
        byte[]? pskModes = null,
        bool editBinder = false,
        Func<TlsServerSelection>? selection = null)
    {
        TlsEngine client = new(TlsRole.Client, serverName: "localhost", cache: cache) { UnixTimeSeconds = clock };
        if (pskModes is not null)
        {
            client.PskModesOffer = pskModes;
        }

        TlsEngine server = new(TlsRole.Server) { UnixTimeSeconds = clock };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        byte[] hello = output.Bytes.ToArray();
        if (editBinder)
        {
            // The binder MAC covers the transcript with the binder excluded, so a flipped final byte leaves a
            // hello the server parses and unwraps but cannot verify.
            hello[^1] ^= 0xFF;
        }

        server.Advance(hello, out _, output);
        server.Resume(_ => selection?.Invoke() ?? new TlsServerSelection { Certificate = leaf, Tickets = tickets }, output);
        if (server.State == TlsEngineState.Closed)
        {
            return new Exchange(client, server, ticketIssued: false);
        }

        client.Advance(output.Bytes.ToArray(), out _, output);
        if (client.State == TlsEngineState.WaitCertificateDecision)
        {
            client.Resume(true, output);
        }

        server.Advance(output.Bytes.ToArray(), out _, output);
        bool ticketIssued = false;
        if (output.Bytes.Length > 0)
        {
            client.Advance(output.Bytes.ToArray(), out _, output);
            ticketIssued = SawTicket(output);
        }

        return new Exchange(client, server, ticketIssued);
    }

    private static bool SawTicket(TlsOutput output)
    {
        for (var i = 0; i < output.EventCount; i++)
        {
            if (output.Event(i).Kind == TlsEventKind.TicketReceived)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasExtension(byte[] record, ushort type) => TryFindExtension(record, type, out _, out _);

    /// <summary>Removes one extension from a one-record ClientHello and repairs every enclosing length.</summary>
    private static byte[] WithoutExtension(byte[] record, ushort type)
    {
        Assert.IsTrue(TryFindExtension(record, type, out int bodyAt, out int bodyLength), "the extension to remove is present");
        Assert.IsTrue(TryGetExtensionBlock(record, out int blockStart, out _), "the hello has an extension block");
        int at = bodyAt - 4;
        int remove = 4 + bodyLength;
        var next = new byte[record.Length - remove];
        record.AsSpan(0, at).CopyTo(next);
        record.AsSpan(at + remove).CopyTo(next.AsSpan(at));

        int recordLength = next.Length - TlsRecordProtector.HeaderLength;
        next[3] = (byte)(recordLength >> 8);
        next[4] = (byte)recordLength;
        int handshakeLength = recordLength - HandshakeFraming.HeaderLength;
        next[TlsRecordProtector.HeaderLength + 1] = (byte)(handshakeLength >> 16);
        next[TlsRecordProtector.HeaderLength + 2] = (byte)(handshakeLength >> 8);
        next[TlsRecordProtector.HeaderLength + 3] = (byte)handshakeLength;
        int extensions = next.Length - blockStart;
        next[blockStart - 2] = (byte)(extensions >> 8);
        next[blockStart - 1] = (byte)extensions;
        return next;
    }

    private static ReadOnlySpan<byte> ExtensionBody(byte[] record, ushort type)
    {
        Assert.IsTrue(TryFindExtension(record, type, out int at, out int length), "the extension is present");
        return record.AsSpan(at, length);
    }

    /// <summary>Finds one extension in a one-record ClientHello and reports its body offset and length.</summary>
    private static bool TryFindExtension(byte[] record, ushort type, out int bodyAt, out int bodyLength)
    {
        bodyAt = 0;
        bodyLength = 0;
        if (!TryGetExtensionBlock(record, out int start, out int end))
        {
            return false;
        }

        int at = start;
        while (at + 4 <= end)
        {
            ushort found = (ushort)((record[at] << 8) | record[at + 1]);
            int length = (record[at + 2] << 8) | record[at + 3];
            if (at + 4 + length > end)
            {
                return false;
            }

            if (found == type)
            {
                bodyAt = at + 4;
                bodyLength = length;
                return true;
            }

            at += 4 + length;
        }

        return false;
    }

    /// <summary>Finds the extension block of a one-record ClientHello.</summary>
    private static bool TryGetExtensionBlock(byte[] record, out int start, out int end)
    {
        start = 0;
        end = 0;
        int at = TlsRecordProtector.HeaderLength + HandshakeFraming.HeaderLength + 2 + 32;
        if (record.Length < at + 1)
        {
            return false;
        }

        at += 1 + record[at];
        if (record.Length < at + 3)
        {
            return false;
        }

        at += 2 + ((record[at] << 8) | record[at + 1]);
        if (record.Length < at + 1)
        {
            return false;
        }

        at += 1 + record[at];
        if (record.Length < at + 2)
        {
            return false;
        }

        int length = (record[at] << 8) | record[at + 1];
        start = at + 2;
        end = start + length;
        return end <= record.Length;
    }

    private sealed class Exchange(TlsEngine client, TlsEngine server, bool ticketIssued) : IDisposable
    {
        internal TlsEngine Client { get; } = client;

        internal TlsEngine Server { get; } = server;

        /// <summary>True when the client received a NewSessionTicket in this exchange.</summary>
        internal bool TicketIssued { get; } = ticketIssued;

        public void Dispose()
        {
            Client.Dispose();
            Server.Dispose();
        }
    }
}
