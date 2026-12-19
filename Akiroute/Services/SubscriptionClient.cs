using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Akiroute.Services;

/// <summary>Fetches a subscription body. Implementations must be bounded.</summary>
public interface ISubscriptionClient
{
    Task<string> FetchAsync(Uri uri, CancellationToken cancellationToken);
}

/// <summary>
/// HTTP(S) subscription client: manual redirects (max 5, no https downgrade,
/// no cross-host credential forwarding), response size capped at 8 MiB while
/// streaming, and an overall 15 s timeout.
/// </summary>
public sealed class HttpSubscriptionClient : ISubscriptionClient, IDisposable
{
    /// <summary>Maximum accepted decompressed response bytes.</summary>
    public const int MaxBodyBytes = 8 * 1024 * 1024;

    private const int MaxRedirects = 5;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private readonly HttpMessageHandler _handler;
    private readonly bool _ownsHandler;

    public HttpSubscriptionClient()
    {
        _handler = new HttpClientHandler { AllowAutoRedirect = false };
        _ownsHandler = true;
    }

    /// <summary>Test seam: caller-supplied handler (no redirects assumed disabled by caller).</summary>
    internal HttpSubscriptionClient(HttpMessageHandler handler)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _ownsHandler = false;
    }

    public async Task<string> FetchAsync(Uri uri, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(uri);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);

        var current = uri;
        for (var redirect = 0; redirect <= MaxRedirects; redirect++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            using var response = await SendAsync(request, timeout.Token).ConfigureAwait(false);

            if (IsRedirect(response.StatusCode))
            {
                var location = response.Headers.Location;
                if (location is null)
                {
                    throw new HttpRequestException("Redirect response without a Location header.");
                }

                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps)
                {
                    throw new HttpRequestException("Redirect to a non-http(s) location was rejected.");
                }
                if (current.Scheme == Uri.UriSchemeHttps && next.Scheme == Uri.UriSchemeHttp)
                {
                    throw new HttpRequestException("HTTPS to HTTP redirect was rejected.");
                }
                if (!string.Equals(current.Host, next.Host, StringComparison.OrdinalIgnoreCase))
                {
                    // Never forward credentials to a different host.
                    request.Headers.Authorization = null;
                }

                current = next;
                continue;
            }

            response.EnsureSuccessStatusCode();
            return await ReadBoundedAsync(response, timeout.Token).ConfigureAwait(false);
        }

        throw new HttpRequestException($"Too many redirects (max {MaxRedirects}).");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var client = new HttpClient(_handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        }
        finally
        {
            client.Dispose();
        }
    }

    private static bool IsRedirect(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static async Task<string> ReadBoundedAsync(HttpResponseMessage response, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, token).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            if (buffer.Length + read > MaxBodyBytes)
            {
                throw new HttpRequestException($"Subscription body exceeds {MaxBodyBytes / (1024 * 1024)} MiB.");
            }
            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public void Dispose()
    {
        if (_ownsHandler)
        {
            _handler.Dispose();
        }
    }
}
