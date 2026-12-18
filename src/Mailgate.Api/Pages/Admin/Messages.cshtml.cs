using System.Globalization;
using Mailgate.Core.Admin;
using Mailgate.Core.Delivery;
using Mailgate.Core.Queue;
using Mailgate.Core.Sites;
using Mailgate.Core.Submission;
using Mailgate.Core.Suppression;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mailgate.Api.Pages.Admin;

/// <summary>
/// The message log (ADM-020 to ADM-022, ADM-024): read only, newest first, 50 to a page. A filter value that means nothing is named and
/// not applied. A recipient search needs a complete address and is an exact match, so the page cannot be used to list addresses by guessing.
/// </summary>
public class MessagesModel(IMessageLog log, ISiteStore sites) : PageModel
{
    public const int PageSize = 50;
    private const int MaxPage = 100_000;

    public IReadOnlyList<MessageLogEntry> Entries { get; private set; } = [];

    public IReadOnlyList<string> SiteIds { get; private set; } = [];

    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();

    public int PageNumber { get; private set; } = 1;

    public int Total { get; private set; }

    public bool HasMore => (PageNumber - 1) * PageSize + Entries.Count < Total;

    /// <summary>What was typed, as typed, so the form shows it again.</summary>
    public IReadOnlyDictionary<string, string> Filters { get; private set; } = new Dictionary<string, string>();

    public async Task OnGetAsync(string? site, string? status, string? delivery, string? from, string? to, string? recipient, string? tests, string? p, CancellationToken ct)
    {
        SiteIds = (await sites.ListAsync(ct)).Select(s => s.Id).ToList();
        PageNumber = int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? Math.Clamp(number, 1, MaxPage) : 1;

        var errors = new Dictionary<string, string>();
        var siteId = Clean(site);
        var statusText = Clean(status);
        var deliveryText = Clean(delivery);
        var fromText = Clean(from);
        var toText = Clean(to);
        var recipientText = Clean(recipient);

        MessageStatus? statusValue = null;
        if (statusText is not null)
        {
            if (Enum.TryParse<MessageStatus>(statusText, ignoreCase: false, out var parsed) && Enum.IsDefined(parsed))
            {
                statusValue = parsed;
            }
            else
            {
                errors["status"] = "Not a status. Choose one from the list.";
            }
        }

        DeliveryState? deliveryValue = null;
        if (deliveryText is not null)
        {
            if (Enum.TryParse<DeliveryState>(deliveryText, ignoreCase: false, out var parsed) && Enum.IsDefined(parsed))
            {
                deliveryValue = parsed;
            }
            else
            {
                errors["delivery"] = "Not a delivery state. Choose one from the list.";
            }
        }

        var testsText = Clean(tests);
        bool? testsValue = testsText switch
        {
            null => null,
            "only" => true,
            "hide" => false,
            _ => null,
        };
        if (testsText is not null and not "only" and not "hide")
        {
            errors["tests"] = "Choose one from the list.";
        }

        var createdFrom = ParseDay(fromText, "from", errors);
        var lastDay = ParseDay(toText, "to", errors);

        var searchRecipient = recipientText;
        var recipientRefused = false;
        if (recipientText is not null && !EmailAddressRules.IsPlainAddress(recipientText))
        {
            // Only a whole address can be searched for. Anything else lists nothing rather than everything.
            errors["recipient"] = "Enter the complete address. Part of an address cannot be searched for.";
            searchRecipient = null;
            recipientRefused = true;
        }

        Errors = errors;
        Filters = new Dictionary<string, string>
        {
            ["site"] = siteId ?? string.Empty,
            ["status"] = statusText ?? string.Empty,
            ["delivery"] = deliveryText ?? string.Empty,
            ["from"] = fromText ?? string.Empty,
            ["to"] = toText ?? string.Empty,
            ["recipient"] = recipientText ?? string.Empty,
            ["tests"] = testsText ?? string.Empty,
        };

        if (recipientRefused)
        {
            return;
        }

        var query = new MessageLogQuery(
            siteId,
            statusValue,
            deliveryValue,
            createdFrom,
            lastDay?.AddDays(1),
            searchRecipient is null ? null : SuppressionAddress.Normalize(searchRecipient),
            testsValue);
        var page = await log.QueryAsync(query, (PageNumber - 1) * PageSize, PageSize, ct);
        Entries = page.Entries;
        Total = page.Total;
    }

    /// <summary>The address of a page of the log with the same filters.</summary>
    public string PageLink(int page)
    {
        var parts = Filters.Where(f => f.Value.Length > 0).Select(f => $"{f.Key}={Uri.EscapeDataString(f.Value)}").ToList();
        parts.Add($"p={page}");
        return "/admin/messages?" + string.Join('&', parts);
    }

    /// <summary>Not a handler for any verb that changes something: the page only reads.</summary>
    public IActionResult OnPost() => StatusCode(StatusCodes.Status405MethodNotAllowed);

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static DateTimeOffset? ParseDay(string? text, string field, Dictionary<string, string> errors)
    {
        if (text is null)
        {
            return null;
        }

        if (DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            return new DateTimeOffset(day, TimeSpan.Zero);
        }

        errors[field] = "Use a date written like 2026-12-31.";
        return null;
    }
}
