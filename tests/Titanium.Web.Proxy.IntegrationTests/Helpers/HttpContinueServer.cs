using System;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Connections;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;

namespace Titanium.Web.Proxy.IntegrationTests.Helpers;

internal class HttpContinueServer
{
    private static readonly Encoding _msgEncoding = HttpHelper.GetEncodingFromContentType(null);
    public HttpStatusCode ExpectationResponse;
    public string ResponseBody = string.Empty;
    private string _pendingBody = string.Empty;

    public async Task HandleRequest(ConnectionContext context)
    {
        var         request = await ReadHeaders(context.Transport.Input);
        if (request == null)
        {
            return;
        }

        if (request.ExpectContinue)
        {
            var respondContinue = new Response
            {
                HttpVersion = request.HttpVersion,
                StatusCode = (int)ExpectationResponse,
                StatusDescription = ExpectationResponse.ToString()
            };
            await context.Transport.Output.WriteAsync(_msgEncoding.GetBytes(respondContinue.HeaderText));

            if (ExpectationResponse != HttpStatusCode.Continue)
            {
                return;
            }
        }

        request = await ReadBody(request, context.Transport.Input);
        if (request == null)
        {
            return;
        }

        var responseMsg = _msgEncoding.GetBytes(ResponseBody);
        var respondOk = new Response(responseMsg)
        {
            HttpVersion = new Version(1, 1),
            StatusCode = (int)HttpStatusCode.OK,
            StatusDescription = HttpStatusCode.OK.ToString()
        };
        await context.Transport.Output.WriteAsync(_msgEncoding.GetBytes(respondOk.HeaderText));
        await context.Transport.Output.WriteAsync(responseMsg);
        context.Transport.Output.Complete();
    }

    private async Task<Request?> ReadHeaders(PipeReader input)
    {
        Request? request = null;
        _pendingBody = string.Empty;
        try
        {
            var requestMsg = string.Empty;
            while ((request = HttpMessageParsing.ParseRequest(requestMsg, false)) == null)
            {
                var result = await input.ReadAsync();
                foreach (var seg in result.Buffer)
                {
                    requestMsg += _msgEncoding.GetString(seg.Span);
                }

                input.AdvanceTo(result.Buffer.End);
                if (result.IsCompleted)
                {
                    return null;
                }
            }

            // Headers are complete. Any body bytes that coalesced with the
            // headers in the same pipe read are already in requestMsg past the
            // \r\n\r\n terminator. Carry them into ReadBody so it does not wait
            // forever for body bytes that were already consumed from the pipe.
            var headerEnd = requestMsg.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (headerEnd >= 0)
            {
                _pendingBody = requestMsg.Substring(headerEnd + 4);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"{ex.GetType()}: {ex.Message}");
        }

        return request;
    }

    private async Task<Request?> ReadBody(Request? request, PipeReader input)
    {
        var msg = request!.HeaderText + _pendingBody;
        _pendingBody = string.Empty;
        try
        {
            while ((request = HttpMessageParsing.ParseRequest(msg, true)) == null)
            {
                var result = await input.ReadAsync();
                foreach (var seg in result.Buffer)
                {
                    msg += _msgEncoding.GetString(seg.Span);
                }

                input.AdvanceTo(result.Buffer.End);
                if (result.IsCompleted)
                {
                    return null;
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"{ex.GetType()}: {ex.Message}");
        }

        return request;
    }
}
