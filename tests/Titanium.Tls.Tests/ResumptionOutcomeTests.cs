using System;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
///     Ticket issuance and PSK acceptance, told apart by the reason the server recorded. The client here is
///     the engine, so a case can hand the server a hello it has edited: an extension removed, a mode list
///     trimmed, a binder flipped.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class ResumptionOutcomeTests
{
    private const long Clock = 1_000;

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
        // TitaniumHttpHandler leaves EnabledSslProtocols at None, so the hello offers TLS 1.2 as well. A client
        // in that shape must still offer psk_key_exchange_modes, or it can never be issued a ticket and no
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
        // handshake forward secret, so this server refuses the ticket and falls back.
        using Exchange trimmed = Run(leaf, tickets, cache, Clock + 1, hello => ReplaceExtension(hello, ExtensionType.PskKeyExchangeModes, [0x01, 0x00]));
        Assert.AreEqual(TlsResumptionOutcome.NoDheKeyExchange, trimmed.Server.ResumptionOutcome);
        Assert.AreEqual(TlsEngineState.Connected, trimmed.Server.State, "a refused ticket falls back to a full handshake");

        // The fallback issues a fresh ticket, so the handshake after it resumes again.
        using Exchange recovered = Run(leaf, tickets, cache, Clock + 2);
        Assert.AreEqual(TlsResumptionOutcome.Resumed, recovered.Server.ResumptionOutcome);
    }

    [TestMethod]
    public void APreSharedKeyWithoutAModeListIsMissingExtension()
    {
        using X509Certificate2 leaf = ServerHandshakeTests.Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = Clock };
        using var cache = new MemoryTlsSessionCache();
        using (Exchange primed = Run(leaf, tickets, cache, Clock))
        {
            Assert.IsTrue(primed.TicketIssued);
        }

        // RFC 8446 section 4.2.9: pre_shared_key without psk_key_exchange_modes is missing_extension, so this
        // hello is refused outright rather than quietly resumed.
        using Exchange stripped = Run(leaf, tickets, cache, Clock + 1, hello => RemoveExtension(hello, ExtensionType.PskKeyExchangeModes));
        Assert.AreEqual(TlsResumptionOutcome.NoDheKeyExchange, stripped.Server.ResumptionOutcome);
        Assert.AreEqual((byte)109, stripped.Server.LastLocalAlert, "a missing mode list is missing_extension");
        Assert.AreEqual(TlsEngineState.Closed, stripped.Server.State);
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
        using Exchange broken = Run(leaf, tickets, cache, Clock + 1, hello => ReplaceExtension(hello, ExtensionType.PskKeyExchangeModes, [0x03, 0x01]));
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

        // The last byte of the hello is inside the binder, and the binder MAC covers the transcript with the
        // binder excluded, so flipping it leaves a well-formed extension the server unwraps but cannot verify.
        using Exchange flipped = Run(
            leaf,
            tickets,
            cache,
            Clock + 1,
            hello =>
            {
                hello[^1] ^= 0xFF;
                return hello;
            });
        Assert.AreEqual(TlsResumptionOutcome.BinderMismatch, flipped.Server.ResumptionOutcome);
        Assert.AreEqual((byte)51, flipped.Server.LastLocalAlert, "a binder mismatch is decrypt_error");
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
        Assert.IsFalse(request.Server.AcceptedResumption, "a ticket does not carry a client certificate, so resuming would skip the request");
    }

    [TestMethod]
    public void AClientThatDroppedItsModeListIsSentNoTicket()
    {
        using X509Certificate2 leaf = ServerHandshakeTests.Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = Clock };
        using var cache = new MemoryTlsSessionCache();

        // A fresh cache still offers psk_key_exchange_modes, and this edit removes it, which is the shape of a
        // peer that cannot present a ticket later. The server completes the handshake and issues nothing.
        using Exchange exchange = Run(
            leaf,
            tickets,
            cache,
            Clock,
            hello => RemoveExtension(hello, ExtensionType.PskKeyExchangeModes));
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

    /// <summary>Runs one exchange and records whether the client received a ticket.</summary>
    private static Exchange Run(
        X509Certificate2 leaf,
        MemoryTicketProtector? tickets,
        MemoryTlsSessionCache? cache,
        long clock,
        Func<byte[], byte[]>? editHello = null,
        Func<TlsServerSelection>? selection = null)
    {
        TlsEngine client = new(TlsRole.Client, serverName: "localhost", cache: cache) { UnixTimeSeconds = clock };
        TlsEngine server = new(TlsRole.Server) { UnixTimeSeconds = clock };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        byte[] hello = output.Bytes.ToArray();
        if (editHello is not null)
        {
            hello = editHello(hello);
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

    private static byte[] RemoveExtension(byte[] record, ushort type)
    {
        Assert.IsTrue(TryFindExtension(record, type, out int bodyAt, out int bodyLength), "the extension to remove is present");
        int at = bodyAt - 4;
        int remove = 4 + bodyLength;
        var next = new byte[record.Length - remove];
        record.AsSpan(0, at).CopyTo(next);
        record.AsSpan(at + remove).CopyTo(next.AsSpan(at));
        return FixLengths(next);
    }

    private static byte[] ReplaceExtension(byte[] record, ushort type, byte[] body)
    {
        Assert.IsTrue(TryFindExtension(record, type, out int bodyAt, out int bodyLength), "the extension to replace is present");
        int at = bodyAt - 4;
        int old = 4 + bodyLength;
        int added = 4 + body.Length;
        var next = new byte[record.Length - old + added];
        record.AsSpan(0, at).CopyTo(next);
        next[at] = (byte)(type >> 8);
        next[at + 1] = (byte)type;
        next[at + 2] = (byte)(body.Length >> 8);
        next[at + 3] = (byte)body.Length;
        body.CopyTo(next.AsSpan(at + 4));
        record.AsSpan(at + old).CopyTo(next.AsSpan(at + added));
        return FixLengths(next);
    }

    /// <summary>Repairs the record and handshake lengths after an edit, then the extension length.</summary>
    private static byte[] FixLengths(byte[] record)
    {
        int recordLength = record.Length - TlsRecordProtector.HeaderLength;
        record[3] = (byte)(recordLength >> 8);
        record[4] = (byte)recordLength;
        int handshakeLength = recordLength - HandshakeFraming.HeaderLength;
        record[TlsRecordProtector.HeaderLength + 1] = (byte)(handshakeLength >> 16);
        record[TlsRecordProtector.HeaderLength + 2] = (byte)(handshakeLength >> 8);
        record[TlsRecordProtector.HeaderLength + 3] = (byte)handshakeLength;
        Assert.IsTrue(TryGetExtensionBlock(record, out int start, out _), "the edited hello still has an extension block");
        // The block always runs to the end of the hello, so its length is read from the record rather than from
        // the field an edit just invalidated.
        int extensions = record.Length - start;
        record[start - 2] = (byte)(extensions >> 8);
        record[start - 1] = (byte)extensions;
        return record;
    }

    /// <summary>Finds where the extension block of a one-record ClientHello starts.</summary>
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

        start = at + 2;
        end = record.Length;
        return end >= start;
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
