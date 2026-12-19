using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;

namespace Mailgate.Api.Tests;

/// <summary>
/// API-019 on a real Kestrel server (WebApplicationFactory.UseKestrel), because TestServer does not enforce Kestrel's body limit: a site's
/// POST /v1/emails may be up to 15 MB, every other request keeps 1 MB.
/// </summary>
public class RequestSizeTests : IDisposable
{
    private readonly MailgateFactory _factory = new();
    private readonly HttpClient _client;

    public RequestSizeTests()
    {
        _factory.UseKestrel(0);
        _factory.StartServer();
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        GC.SuppressFinalize(this);
    }

    private static object Body(int attachmentBytes) => new
    {
        to = "user@example.test",
        subject = "Files",
        textBody = "Hi",
        attachments = new[] { new { filename = "a.zip", content = Convert.ToBase64String(new byte[attachmentBytes]) } },
    };

    private Task<HttpResponseMessage> PostAsync(object body, string? key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/emails") { Content = JsonContent.Create(body) };
        if (key is not null)
        {
            request.Headers.Add("X-Api-Key", key);
        }

        return _client.SendAsync(request);
    }

    [Fact]
    public async Task A_site_may_send_a_request_of_several_megabytes()
    {
        var response = await PostAsync(Body(3 * 1024 * 1024), MailgateFactory.KeyA);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    /// <summary>
    /// Kestrel answers 413 as soon as the declared length is over the limit and closes the connection, so a normal client fails while
    /// still uploading. This sends only the headers (and one byte) and reads the status code.
    /// </summary>
    private async Task<int> DeclaredLengthStatusAsync(long length, string? key)
    {
        var address = _client.BaseAddress!;
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(address.Host, address.Port);
        await using var stream = tcp.GetStream();
        var head = "POST /v1/emails HTTP/1.1\r\nHost: " + address.Authority + "\r\nContent-Type: application/json\r\n" +
            (key is null ? "" : "X-Api-Key: " + key + "\r\n") + "Content-Length: " + length + "\r\nConnection: close\r\n\r\n{";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        using var reader = new StreamReader(stream, Encoding.ASCII);
        var statusLine = await reader.ReadLineAsync() ?? string.Empty;
        return int.Parse(statusLine.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task A_request_over_15_mb_is_refused_with_413()
    {
        Assert.Equal(413, await DeclaredLengthStatusAsync(15L * 1024 * 1024 + 1, MailgateFactory.KeyA));
        Assert.Empty(_factory.Queue.Messages);
    }

    [Fact]
    public async Task Without_a_valid_key_the_1_mb_limit_stays()
    {
        Assert.Equal(413, await DeclaredLengthStatusAsync(1024 * 1024 + 1, "not-a-key"));
        Assert.Equal(413, await DeclaredLengthStatusAsync(1024 * 1024 + 1, null));
    }
}
