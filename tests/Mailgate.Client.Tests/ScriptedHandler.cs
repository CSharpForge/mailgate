using System.Net;
using System.Text;

namespace Mailgate.Client.Tests;

/// <summary>Answers requests from a script (a response, or an exception to throw) and records what was sent.</summary>
internal sealed class ScriptedHandler : HttpMessageHandler
{
    private readonly Queue<object> _script = new();

    public List<HttpRequestMessage> Requests { get; } = [];

    public List<string> Bodies { get; } = [];

    public ScriptedHandler Respond(HttpStatusCode status, string body = "{}", params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        foreach (var (name, value) in headers)
        {
            response.Headers.Add(name, value);
        }

        _script.Enqueue(response);
        return this;
    }

    public ScriptedHandler Throw(Exception exception)
    {
        _script.Enqueue(exception);
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();

        return _script.Count == 0
            ? throw new InvalidOperationException("The test script ran out of responses.")
            : _script.Dequeue() switch
            {
                Exception ex => throw ex,
                HttpResponseMessage response => response,
                _ => throw new InvalidOperationException("Bad script entry."),
            };
    }
}
