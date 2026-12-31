using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     When the origin-read leg of a single-origin HTTP/2 relay faults with an abortive IOException
///     instead of a clean EOF, the proxy must still send GOAWAY to the client so it is not left with
///     a bare connection close.
/// </summary>
[TestClass]
public class Http2OriginReadAbortGoAwayTests
{
    [TestMethod]
    public async Task OriginReadAbort_SingleOrigin_SendsGoAwayToClient()
    {
        // A minimal valid SETTINGS frame (9-byte header, empty payload), then the read faults.
        var settingsFrame = new byte[9];
        settingsFrame[3] = (byte)Http2FrameType.Settings;

        using var input = new FailingAfterFirstReadStream(settingsFrame);
        using var output = new MemoryStream();
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(1, cts);

        await Http2Helper.CopyHttp2FrameAsync(
                input,
                output,
                state,
                static () => throw new InvalidOperationException("single-origin relay must not build a session"),
                static (_, _) => Task.CompletedTask,
                static _ => Task.CompletedTask,
                null,
                false,
                CancellationToken.None,
                NullLogger.Instance,
                httpInterceptionEnabled: false)
            .WaitAsync(TimeSpan.FromSeconds(10));

        await state.ServerWriteChain.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.IsTrue(ContainsGoAway(output.ToArray()),
            "expected a GOAWAY toward the client when the single-origin read faults");
    }

    private static bool ContainsGoAway(byte[] wire)
    {
        for (var i = 0; i + 9 <= wire.Length;)
        {
            var len = (wire[i] << 16) | (wire[i + 1] << 8) | wire[i + 2];
            if ((Http2FrameType)wire[i + 3] == Http2FrameType.GoAway)
                return true;
            i += 9 + len;
        }

        return false;
    }

    private sealed class FailingAfterFirstReadStream : Stream
    {
        private readonly byte[] firstFrame;
        private bool served;

        public FailingAfterFirstReadStream(byte[] firstFrame)
        {
            this.firstFrame = firstFrame;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!served)
            {
                served = true;
                firstFrame.CopyTo(buffer);
                return new ValueTask<int>(firstFrame.Length);
            }

            return ValueTask.FromException<int>(new IOException("origin connection reset by peer"));
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
