namespace Mailgate.Core.Queue;

/// <summary>An adapter that sends one message through one email provider. Adding a provider means adding an adapter.</summary>
public interface IEmailProvider
{
    /// <summary>The name used in the rotation list. Must match a configured <c>ProviderDefinition</c>.</summary>
    string Name { get; }

    Task<SendResult> SendAsync(OutgoingEmail email, CancellationToken ct = default);
}
