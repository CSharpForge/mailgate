using System.Net;
using System.Text;
using Mailgate.Core.Domains;

namespace Mailgate.Infrastructure.Tests.Providers;

/// <summary>
/// A provider's API for domain setup tests: answers by method and path (with query); each route answers its queued replies in turn and
/// keeps repeating the last. Anything not routed is answered 418, so an unexpected call shows up as a failed state.
/// </summary>
internal sealed class DomainApi
{
    private readonly Dictionary<string, List<Func<HttpResponseMessage>>> _routes = [];
    private readonly Dictionary<string, int> _served = [];

    public DomainApi() => Handler = new FakeHttpHandler((request, _) => Answer(request));

    public FakeHttpHandler Handler { get; }

    public Func<HttpClient> Http => () => new HttpClient(Handler);

    /// <summary>Every call as "METHOD /path?query".</summary>
    public IReadOnlyList<string> Calls => Handler.Requests.Select(r => $"{r.Method} {r.RequestUri!.PathAndQuery}").ToList();

    public DomainApi On(string method, string pathAndQuery, string json, HttpStatusCode status = HttpStatusCode.OK) =>
        On(method, pathAndQuery, () => new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });

    public DomainApi On(string method, string pathAndQuery, Func<HttpResponseMessage> reply)
    {
        var key = method + " " + pathAndQuery;
        if (!_routes.TryGetValue(key, out var replies))
        {
            _routes[key] = replies = [];
        }

        replies.Add(reply);
        return this;
    }

    /// <summary>The JSON body sent with the request of that method and path (the first one).</summary>
    public string BodyOf(string method, string pathAndQuery)
    {
        var index = Calls.ToList().IndexOf(method + " " + pathAndQuery);
        return index < 0 ? throw new InvalidOperationException("No such call: " + method + " " + pathAndQuery) : Handler.Bodies[index];
    }

    public HttpRequestMessage Request(string method, string pathAndQuery) =>
        Handler.Requests[Calls.ToList().IndexOf(method + " " + pathAndQuery)];

    public static IReadOnlyList<(string Type, string Name, string Value, string Purpose)> Records(DomainStatus status) =>
        status.Records.Select(r => (r.Record.Type, r.Record.Name, r.Record.Value, r.Purpose)).ToList();

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        var key = request.Method + " " + request.RequestUri!.PathAndQuery;
        if (!_routes.TryGetValue(key, out var replies))
        {
            return new HttpResponseMessage((HttpStatusCode)418) { Content = new StringContent("{\"message\":\"unexpected call " + key + "\"}") };
        }

        var served = _served.GetValueOrDefault(key);
        _served[key] = served + 1;
        return replies[Math.Min(served, replies.Count - 1)]();
    }
}
