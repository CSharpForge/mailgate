namespace Mailgate.Client.Tests;

/// <summary>A hand-written client that records messages and returns a chosen result (or throws).</summary>
internal sealed class FakeMailgateClient : IMailgateClient
{
    public List<MailgateMessage> Sent { get; } = [];

    public MailgateSendResult Result { get; set; } = new MailgateSendResult.Accepted(Guid.NewGuid(), false);

    public Exception? Throws { get; set; }

    public Task<MailgateSendResult> SendAsync(MailgateMessage message, CancellationToken ct = default)
    {
        Sent.Add(message);
        return Throws is not null ? Task.FromException<MailgateSendResult>(Throws) : Task.FromResult(Result);
    }

    public Task<MailgateMessageStatus?> GetStatusAsync(Guid id, CancellationToken ct = default) => Task.FromResult<MailgateMessageStatus?>(null);
}

internal sealed class CapturingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
{
    public List<string> Warnings { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning)
        {
            Warnings.Add(formatter(state, exception));
        }
    }
}
