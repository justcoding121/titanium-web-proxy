#pragma warning disable CA1416 // The tool names the BCL stream type. It does not open a platform listener.
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using QuicInterop;
using Titanium.Quic;

if (args.Length == 1 && args[0] == "self-test")
{
    return await SelfTestAsync().ConfigureAwait(false);
}

if (args.Length != 3 || args[0] != "127.0.0.1" || !int.TryParse(args[1], out int port) || port < 0 || IsReserved(port))
{
    Console.Error.WriteLine("usage: QuicInterop 127.0.0.1 <port> <www>");
    return 2;
}

if (!Directory.Exists(args[2]))
{
    Console.Error.WriteLine("www directory does not exist");
    return 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    stop.Cancel();
};

try
{
    await InteropServer.RunAsync(new IPEndPoint(IPAddress.Loopback, port), args[2], endpoint =>
    {
        Console.WriteLine("port=" + endpoint.Port);
        Console.Out.Flush();
    }, stop.Token).ConfigureAwait(false);
}
catch (OperationCanceledException)
{
}

return 0;

static bool IsReserved(int port) => port is 8000 or 8866 or 9080 or 9464;

static async Task<int> SelfTestAsync()
{
    string www = Directory.CreateTempSubdirectory("quic-interop-").FullName;
    try
    {
        byte[] first = RandomNumberGenerator.GetBytes(32);
        byte[] second = new byte[1000];
        second.AsSpan().Fill(7);
        await File.WriteAllBytesAsync(Path.Combine(www, "a.bin"), first).ConfigureAwait(false);
        await File.WriteAllBytesAsync(Path.Combine(www, "b.bin"), second).ConfigureAwait(false);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ready = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task server = InteropServer.RunAsync(new IPEndPoint(IPAddress.Loopback, 0), www, endpoint => ready.TrySetResult(endpoint), stop.Token);
        IPEndPoint bound = await ready.Task.WaitAsync(stop.Token).ConfigureAwait(false);
        await using (ManagedQuicConnection client = await ConnectAsync(bound, stop.Token).ConfigureAwait(false))
        {
            byte[] gotA = await GetAsync(client, "/a.bin", stop.Token).ConfigureAwait(false);
            byte[] gotB = await GetAsync(client, "/b.bin", stop.Token).ConfigureAwait(false);
            byte[] escaped = await GetAsync(client, "/../a.bin", stop.Token).ConfigureAwait(false);
            if (!gotA.AsSpan().SequenceEqual(first) || !gotB.AsSpan().SequenceEqual(second) || escaped.Length != 0)
            {
                Console.Error.WriteLine("self-test body mismatch");
                return 1;
            }

            await client.CloseAsync(0, stop.Token).ConfigureAwait(false);
        }

        await using (ManagedQuicConnection again = await ConnectAsync(bound, stop.Token).ConfigureAwait(false))
        {
            byte[] got = await GetAsync(again, "/a.bin", stop.Token).ConfigureAwait(false);
            if (!got.AsSpan().SequenceEqual(first))
            {
                Console.Error.WriteLine("self-test second connection mismatch");
                return 1;
            }
        }

        Console.WriteLine("quic-interop self-test ok");
        stop.Cancel();
        try
        {
            await server.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        return 0;
    }
    finally
    {
        Directory.Delete(www, recursive: true);
    }
}

static Task<ManagedQuicConnection> ConnectAsync(IPEndPoint endpoint, CancellationToken cancellationToken) =>
    ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
    {
        RemoteEndPoint = endpoint,
        AllowManagedStackUnderFips = true,
        ClientAuthenticationOptions = new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            ApplicationProtocols = [new SslApplicationProtocol("hq-interop")],
        },
    }, cancellationToken).AsTask();

static async Task<byte[]> GetAsync(ManagedQuicConnection client, string path, CancellationToken cancellationToken)
{
    ManagedQuicStream stream = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken).ConfigureAwait(false);
    await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes("GET " + path + "\r\n"), cancellationToken).ConfigureAwait(false);
    await stream.CompleteWritesAsync(cancellationToken).ConfigureAwait(false);
    using var body = new MemoryStream();
    var buffer = new byte[4096];
    while (true)
    {
        int count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (count == 0)
        {
            break;
        }

        body.Write(buffer, 0, count);
    }

    return body.ToArray();
}
