namespace Mailgate.Core.Queue;

/// <summary>
/// What a provider needs to send one message. <see cref="FromAddress"/> is the site's own From address (SIT-010, API-015). <see cref="To"/>
/// is the first To address; <see cref="Others"/> holds the rest, CC and BCC included (API-017), and <see cref="Attachments"/> the files
/// (API-018).
/// </summary>
public sealed record OutgoingEmail(
    string To,
    string FromName,
    string? ReplyTo,
    string Subject,
    string? HtmlBody,
    string? TextBody,
    string? FromAddress = null,
    IReadOnlyList<Recipient>? Others = null,
    IReadOnlyList<EmailAttachment>? Attachments = null)
{
    // For the persistence layer, which keeps the other recipients and the files in their own tables.
    private OutgoingEmail()
        : this(string.Empty, string.Empty, null, string.Empty, null, null)
    {
    }

    /// <summary>Every recipient, <see cref="To"/> first.</summary>
    public IReadOnlyList<Recipient> AllRecipients => [new Recipient(To, RecipientKind.To), .. Others ?? []];

    /// <summary>The addresses of one kind, in order.</summary>
    public IReadOnlyList<string> AddressesOf(RecipientKind kind) =>
        AllRecipients.Where(r => r.Kind == kind).Select(r => r.Address).ToList();

    public IReadOnlyList<EmailAttachment> Files => Attachments ?? [];
}
