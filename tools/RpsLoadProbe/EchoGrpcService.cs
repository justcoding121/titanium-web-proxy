using Grpc.Core;
using Titanium.Web.Proxy.RpsLoadProbe.GrpcEcho;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// gRPC echo surface for the compare-grpc arms: unary, server-stream (eight messages plus
/// trailers), and duplex. The streaming calls exist so a reverse proxy has to relay a genuinely
/// long-lived H2 stream with trailers instead of one request/response pair.
/// </summary>
internal sealed class EchoGrpcService : Echo.EchoBase
{
    /// <summary>Messages in one <c>ServerStreamEcho</c> response stream.</summary>
    internal const int ServerStreamMessages = 8;

    public override Task<EchoResponse> UnaryEcho(EchoRequest request, ServerCallContext context) =>
        Task.FromResult(Echo(request));

    public override async Task ServerStreamEcho(EchoRequest request, IServerStreamWriter<EchoResponse> responseStream,
        ServerCallContext context)
    {
        for (var i = 0; i < ServerStreamMessages; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            await responseStream.WriteAsync(Echo(request), context.CancellationToken);
        }
    }

    public override async Task BidiEcho(IAsyncStreamReader<EchoRequest> requestStream,
        IServerStreamWriter<EchoResponse> responseStream, ServerCallContext context)
    {
        await foreach (var request in requestStream.ReadAllAsync(context.CancellationToken))
        {
            await responseStream.WriteAsync(Echo(request), context.CancellationToken);
        }
    }

    private static EchoResponse Echo(EchoRequest request) => new()
    {
        Message = request.Message ?? string.Empty,
        Blob = request.Blob
    };
}
