using System;
using System.Diagnostics;
using System.IO;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using Titanium.Tls;

namespace Titanium.Managed.Benchmarks;

/// <summary>
/// One-off cross-protocol sanity check, not a parity cell. The platform arm is <see cref="SslStream"/>
/// with <see cref="SslProtocols.Tls12"/> on both sides; the managed arm is <see cref="TlsStream"/>
/// with <see cref="SslProtocols.Tls13"/> on both sides. The official benchmark cells are untouched
/// and stay on <see cref="SslProtocols.Tls13"/> for both stacks. Resumed handshakes are skipped.
/// </summary>
internal static class CrossProtocolSanity
{
    private const int Iterations = 10;
    private const int HandshakesPerIteration = 20;
    private const int ExchangesPerIteration = 50;
    private const int BulkChunk = 16 * 1024;
    private const int ExchangeSmall = 100;
    private const int ExchangeLarge = 1024;

    public static void Run()
    {
        using X509Certificate2 certificate = TlsBenchHarness.CreateEcdsa();
        Console.WriteLine($"crossproto machine os={Environment.OSVersion} runtime={Environment.Version} processors={Environment.ProcessorCount}");

        WriteNegotiated(StackKind.Platform, SslProtocols.Tls12, TransportKind.Loopback, certificate);
        WriteNegotiated(StackKind.Managed, SslProtocols.Tls13, TransportKind.Loopback, certificate);

        foreach (StackKind stack in new[] { StackKind.Platform, StackKind.Managed })
        {
            SslProtocols protocols = ProtocolsFor(stack);
            WriteHandshake(stack, protocols, TransportKind.Loopback, "handshake-loopback", certificate);
            WriteHandshake(stack, protocols, TransportKind.Memory, "handshake-memory", certificate);
            WriteBulk(stack, protocols, certificate);
            WriteExchanges(stack, protocols, certificate);
        }
    }

    private static SslProtocols ProtocolsFor(StackKind stack) =>
        stack == StackKind.Platform ? SslProtocols.Tls12 : SslProtocols.Tls13;

    private static void WriteNegotiated(StackKind stack, SslProtocols protocols, TransportKind transport, X509Certificate2 certificate)
    {
        try
        {
            using OpenedConnection connection = Open(stack, protocols, transport, certificate);
            string protocol = connection.Client.GetType() == typeof(SslStream)
                ? ((SslStream)connection.Client).SslProtocol.ToString()
                : ((TlsStream)connection.Client).SslProtocol.ToString();
            string cipher = connection.Client.GetType() == typeof(SslStream)
                ? ((SslStream)connection.Client).NegotiatedCipherSuite.ToString()
                : ((TlsStream)connection.Client).NegotiatedCipherSuite.ToString();
            string serverProtocol = connection.Server.GetType() == typeof(SslStream)
                ? ((SslStream)connection.Server).SslProtocol.ToString()
                : ((TlsStream)connection.Server).SslProtocol.ToString();
            Console.WriteLine($"crossproto negotiated arm={stack} transport={transport} requested={protocols} client-protocol={protocol} client-cipher={cipher} server-protocol={serverProtocol}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"crossproto negotiated arm={stack} transport={transport} requested={protocols} error={ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void WriteHandshake(StackKind stack, SslProtocols protocols, TransportKind transport, string cell, X509Certificate2 certificate)
    {
        for (int i = 0; i < HandshakesPerIteration; i++)
        {
            using OpenedConnection warm = Open(stack, protocols, transport, certificate);
        }

        var medians = new double[Iterations];
        for (int iteration = 0; iteration < Iterations; iteration++)
        {
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < HandshakesPerIteration; i++)
            {
                using OpenedConnection connection = Open(stack, protocols, transport, certificate);
            }

            watch.Stop();
            medians[iteration] = watch.Elapsed.TotalMicroseconds / HandshakesPerIteration;
        }

        Console.WriteLine($"crossproto cell={cell} arm={stack} us-per-handshake={Median(medians):F2} iters={Summary(medians)}");
    }

    private static void WriteBulk(StackKind stack, SslProtocols protocols, X509Certificate2 certificate)
    {
        using OpenedConnection connection = Open(stack, protocols, TransportKind.Loopback, certificate);
        var chunk = new byte[BulkChunk];
        var readBuffer = new byte[64 * 1024];
        TlsBenchHarness.Transfer(connection.Client, connection.Server, chunk, readBuffer, TlsBenchHarness.BulkBytes);

        var medians = new double[Iterations];
        for (int iteration = 0; iteration < Iterations; iteration++)
        {
            var watch = Stopwatch.StartNew();
            TlsBenchHarness.Transfer(connection.Client, connection.Server, chunk, readBuffer, TlsBenchHarness.BulkBytes);
            watch.Stop();
            medians[iteration] = watch.Elapsed.TotalMilliseconds;
        }

        Console.WriteLine($"crossproto cell=bulk-256MiB-loopback-16KiB arm={stack} ms-per-256MiB={Median(medians):F2} iters={Summary(medians)}");
    }

    private static void WriteExchanges(StackKind stack, SslProtocols protocols, X509Certificate2 certificate)
    {
        using OpenedConnection connection = Open(stack, protocols, TransportKind.Loopback, certificate);
        var buffer = new byte[64 * 1024];
        var echo = new Thread(() =>
        {
            try
            {
                while (true)
                {
                    int count = connection.Server.Read(buffer, 0, buffer.Length);
                    if (count == 0)
                    {
                        return;
                    }

                    connection.Server.Write(buffer, 0, count);
                }
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        })
        {
            IsBackground = true,
        };
        echo.Start();

        try
        {
            MeasureExchange(connection, ExchangeSmall, "exchange-100-loopback");
            MeasureExchange(connection, ExchangeLarge, "exchange-1KiB-loopback");
        }
        finally
        {
            connection.Dispose();
            echo.Join();
        }

        void MeasureExchange(OpenedConnection opened, int size, string cell)
        {
            var payload = new byte[size];
            for (int i = 0; i < ExchangesPerIteration; i++)
            {
                opened.Client.Write(payload);
                ReadFull(opened.Client, payload);
            }

            var medians = new double[Iterations];
            for (int iteration = 0; iteration < Iterations; iteration++)
            {
                var watch = Stopwatch.StartNew();
                for (int i = 0; i < ExchangesPerIteration; i++)
                {
                    opened.Client.Write(payload);
                    ReadFull(opened.Client, payload);
                }

                watch.Stop();
                medians[iteration] = watch.Elapsed.TotalMicroseconds / ExchangesPerIteration;
            }

            Console.WriteLine($"crossproto cell={cell} arm={stack} us-per-exchange={Median(medians):F2} iters={Summary(medians)}");
        }
    }

    private static OpenedConnection Open(StackKind stack, SslProtocols protocols, TransportKind transport, X509Certificate2 certificate)
    {
        TransportPair pair = TransportPair.Create(transport);
        Stream? client = null;
        Stream? server = null;
        Exception? serverError = null;
        var serverThread = new Thread(() =>
        {
            try
            {
                server = AuthenticateServer(stack, pair.Server, certificate, protocols);
            }
            catch (Exception ex)
            {
                serverError = ex;
            }
        })
        {
            IsBackground = true,
        };
        serverThread.Start();
        try
        {
            client = AuthenticateClient(stack, pair.Client, protocols);
            serverThread.Join();
        }
        catch
        {
            pair.Dispose();
            serverThread.Join();
            throw;
        }

        if (serverError is not null || client is null || server is null)
        {
            pair.Dispose();
            throw serverError ?? new InvalidOperationException("The handshake did not finish.");
        }

        return new OpenedConnection(pair, client, server, resumed: false);
    }

    private static Stream AuthenticateClient(StackKind stack, Stream inner, SslProtocols protocols)
    {
        var options = new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = protocols,
            RemoteCertificateValidationCallback = static (_, _, _, _) => true,
        };
        if (stack == StackKind.Platform)
        {
            var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
            ssl.AuthenticateAsClient(options);
            return ssl;
        }

        var stream = new TlsStream(inner, new TlsStreamOptions());
        stream.AuthenticateAsClient(options);
        return stream;
    }

    private static Stream AuthenticateServer(StackKind stack, Stream inner, X509Certificate2 certificate, SslProtocols protocols)
    {
        var options = new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate,
            EnabledSslProtocols = protocols,
        };
        if (stack == StackKind.Platform)
        {
            var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
            ssl.AuthenticateAsServer(options);
            return ssl;
        }

        var stream = new TlsStream(inner, new TlsStreamOptions());
        stream.AuthenticateAsServer(options);
        return stream;
    }

    private static void ReadFull(Stream source, byte[] buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int count = source.Read(buffer, read, buffer.Length - read);
            if (count == 0)
            {
                throw new EndOfStreamException("The exchange ended early.");
            }

            read += count;
        }
    }

    private static double Median(double[] values)
    {
        double[] sorted = (double[])values.Clone();
        Array.Sort(sorted);
        int middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    private static string Summary(double[] values)
    {
        var text = new System.Text.StringBuilder();
        foreach (double value in values)
        {
            text.Append(' ').Append(value.ToString("F2"));
        }

        return text.ToString().Trim();
    }
}
