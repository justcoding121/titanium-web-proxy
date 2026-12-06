#pragma warning disable CA1416 // The probe names the BCL stream type. It does not open a platform listener.
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using H3Probe;
using Titanium.Quic;

if (args.Length == 1 && args[0] == "self-test")
{
    return await SelfTestAsync().ConfigureAwait(false);
}

if (args.Length != 2 || args[0] != "127.0.0.1" || !int.TryParse(args[1], out int port) || port < 0 || IsReserved(port))
{
    Console.Error.WriteLine("usage: H3Probe 127.0.0.1 <port>");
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
    await Probe.RunAsync(new IPEndPoint(IPAddress.Loopback, port), endpoint =>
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
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var ready = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
    Task server = Probe.RunAsync(new IPEndPoint(IPAddress.Loopback, 0), endpoint => ready.TrySetResult(endpoint), stop.Token);
    IPEndPoint bound = await ready.Task.WaitAsync(stop.Token).ConfigureAwait(false);
    await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
    {
        RemoteEndPoint = bound,
        AllowManagedStackUnderFips = true,
        ClientAuthenticationOptions = new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            ApplicationProtocols = [new SslApplicationProtocol("h3")],
        },
    }, stop.Token).ConfigureAwait(false);
    await Probe.WriteControlAsync(client, stop.Token).ConfigureAwait(false);
    ManagedQuicStream request = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, stop.Token).ConfigureAwait(false);
    await request.WriteAsync(Probe.HeadersFrame, stop.Token).ConfigureAwait(false);
    await request.CompleteWritesAsync(stop.Token).ConfigureAwait(false);
    var buffer = new byte[64];
    int got = 0;
    while (got < buffer.Length)
    {
        int count = await request.ReadAsync(buffer.AsMemory(got), stop.Token).ConfigureAwait(false);
        if (count == 0)
        {
            break;
        }

        got += count;
        if (buffer.AsSpan(0, got).IndexOf("ok"u8) >= 0)
        {
            Console.WriteLine("h3-probe self-test ok");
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
    }

    Console.Error.WriteLine("self-test read " + got + " bytes");
    return 1;
}
