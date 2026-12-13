using System.Net;
using System.Text;

namespace Pdc.Core.Tests;

/// <summary>Records requests and replies with canned JSON keyed by "METHOD path" (path without query).</summary>
internal sealed class FakeHandler : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string? Body)> Requests { get; } = [];
    private readonly Dictionary<string, Func<HttpRequestMessage, (HttpStatusCode, string)>> _routes = new();

    public FakeHandler On(string method, string path, string json, HttpStatusCode status = HttpStatusCode.OK)
    {
        _routes[$"{method} {path}"] = _ => (status, json);
        return this;
    }

    public FakeHandler On(string method, string path, Func<HttpRequestMessage, (HttpStatusCode, string)> responder)
    {
        _routes[$"{method} {path}"] = responder;
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        Requests.Add((request, body));
        var key = $"{request.Method} {request.RequestUri!.AbsolutePath}";
        if (!_routes.TryGetValue(key, out var responder))
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"data\":null}") };
        var (status, json) = responder(request);
        return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
