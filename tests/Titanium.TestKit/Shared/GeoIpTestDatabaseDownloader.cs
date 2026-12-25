using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.TestKit.Shared;

internal static class GeoIpTestDatabaseDownloader
{
    internal const int MaxAttempts = 5;

    private static readonly TimeSpan[] RetryWaits =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(16),
    ];

    private static readonly TimeSpan MaxTotalWait = TimeSpan.FromSeconds(60);

    internal static async Task<byte[]> DownloadAsync(
        HttpClient client,
        string url,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        CancellationToken cancellationToken = default)
    {
        delay ??= Task.Delay;
        Exception? lastFailure = null;
        var waited = TimeSpan.Zero;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            if (attempt > 1)
            {
                var wait = RetryWaits[Math.Min(attempt - 2, RetryWaits.Length - 1)];
                if (waited + wait > MaxTotalWait)
                {
                    wait = MaxTotalWait - waited;
                }

                if (wait > TimeSpan.Zero)
                {
                    await delay(wait, cancellationToken).ConfigureAwait(false);
                    waited += wait;
                }
            }

            HttpResponseMessage response;
            try
            {
                response = await client
                    .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTransient(ex, cancellationToken))
            {
                lastFailure = ex;
                continue;
            }

            using (response)
            {
                if (IsRetryableStatus(response.StatusCode))
                {
                    lastFailure = new HttpRequestException(
                        $"HTTP {(int)response.StatusCode} ({response.StatusCode})",
                        null,
                        response.StatusCode);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException(
                        $"Downloading '{url}' failed with HTTP {(int)response.StatusCode} ({response.StatusCode}); this status is not retried.",
                        null,
                        response.StatusCode);
                }

                try
                {
                    return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsTransient(ex, cancellationToken))
                {
                    lastFailure = ex;
                }
            }
        }

        throw new InvalidOperationException(
            $"Downloading '{url}' failed after {MaxAttempts} attempts: {lastFailure?.Message ?? "unknown error"}",
            lastFailure);
    }

    private static bool IsRetryableStatus(HttpStatusCode status)
    {
        var code = (int)status;
        return status == HttpStatusCode.RequestTimeout
            || status == HttpStatusCode.TooManyRequests
            || (code >= 500 && code <= 599);
    }

    private static bool IsTransient(Exception ex, CancellationToken cancellationToken)
    {
        if (ex is HttpRequestException or IOException)
        {
            return true;
        }

        return ex is OperationCanceledException && !cancellationToken.IsCancellationRequested;
    }
}
