using System.Net;
using System.Text;
using Akiroute.Services;

namespace Akiroute.Tests.Services;

/// <summary>Bounded HTTP subscription client contract (fake transport, no network).</summary>
public class SubscriptionClientTests
{
    [Fact]
    public async Task NormalBody_IsReturned()
    {
        using var client = Client(_ => Response(HttpStatusCode.OK, "ss://payload"));

        var body = await client.FetchAsync(new Uri("https://feed.example.com/sub"), CancellationToken.None);

        Assert.Equal("ss://payload", body);
    }

    [Fact]
    public async Task OversizeBody_IsRejected()
    {
        using var client = Client(_ => Response(HttpStatusCode.OK, new string('x', HttpSubscriptionClient.MaxBodyBytes + 1)));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.FetchAsync(new Uri("https://feed.example.com/sub"), CancellationToken.None));
    }

    [Fact]
    public async Task HttpsToHttpRedirect_IsRejected()
    {
        using var client = Client(_ =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("http://feed.example.com/sub");
            return redirect;
        });

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.FetchAsync(new Uri("https://feed.example.com/sub"), CancellationToken.None));
    }

    [Fact]
    public async Task TooManyRedirects_IsRejected()
    {
        using var client = Client(_ =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://feed.example.com/loop");
            return redirect;
        });

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.FetchAsync(new Uri("https://feed.example.com/loop"), CancellationToken.None));
    }

    [Fact]
    public async Task NonHttpRedirect_IsRejected()
    {
        using var client = Client(_ =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("file:///c:/secret");
            return redirect;
        });

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.FetchAsync(new Uri("https://feed.example.com/sub"), CancellationToken.None));
    }

    private static HttpSubscriptionClient Client(Func<HttpRequestMessage, HttpResponseMessage> responder) =>
        new(new FakeHandler(responder));

    private static HttpResponseMessage Response(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "text/plain"),
    };

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }
}
