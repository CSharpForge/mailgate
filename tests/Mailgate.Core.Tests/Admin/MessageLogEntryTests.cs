using Mailgate.Core.Admin;

namespace Mailgate.Core.Tests.Admin;

/// <summary>ADM-022: what the log can show is fixed by the type, so no subject or body can reach the page.</summary>
public class MessageLogEntryTests
{
    [Fact]
    public void An_entry_has_no_subject_body_or_full_recipient()
    {
        var names = typeof(MessageLogEntry).GetProperties().Select(p => p.Name).ToList();

        Assert.DoesNotContain(names, n => n.Contains("Subject", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Contains("Body", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n is "To" or "Recipient" or "Email" or "Address");
        Assert.Contains("MaskedRecipient", names);
    }
}
