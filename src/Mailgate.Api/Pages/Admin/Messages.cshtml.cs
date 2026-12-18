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
/// The message log (ADM-020 to ADM-022, ADM-024): newest first, 50 to a page. A filter value that means nothing is named and not applied.
/// A recipient search needs a complete address and is an exact match, so the page cannot be used to list addresses by guessing.
/// Its only changes are sending failed messages again (ADM-075, ADM-076); the handlers keep the filters in their address and return to
/// the same list.
/// </summary>
public class MessagesModel(IMessageLog log, ISiteStore sites, MessageRequeueAdmin requeue) : PageModel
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

    /// <summary>What the last "Send again" did, read from the address it returned to.</summary>
    public string? Notice { get; private set; }

    public string? Problem { get; private set; }

    /// <summary>The list is filtered to Failed messages and shows some, so "Send all again" is offered (ADM-076).</summary>
    public bool OffersRequeueAll => Errors.Count == 0 && Total > 0 && Filters.GetValueOrDefault("status") == nameof(MessageStatus.Failed);

    public async Task OnGetAsync(string? site, string? status, string? delivery, string? from, string? to, string? recipient, string? tests, string? p, string? requeued, CancellationToken ct)
    {
        SiteIds = (await sites.ListAsync(ct)).Select(s => s.Id).ToList();
        PageNumber = int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? Math.Clamp(number, 1, MaxPage) : 1;
        ReadRequeued(requeued);

        var query = Parse(site, status, delivery, from, to, recipient, tests);
        if (query is null)
        {
            return;
        }

        var page = await log.QueryAsync(query, (PageNumber - 1) * PageSize, PageSize, ct);
        Entries = page.Entries;
        Total = page.Total;
    }

    /// <summary>ADM-075: one failed message back into the queue.</summary>
    public async Task<IActionResult> OnPostRequeueAsync(Guid? id, string? site, string? status, string? delivery, string? from, string? to, string? recipient, string? tests, CancellationToken ct)
    {
        Parse(site, status, delivery, from, to, recipient, tests);
        var done = id is { } messageId && (await requeue.RequeueAsync(messageId, Caller.Address(HttpContext), ct)).Succeeded;
        return Redirect(ListLink(done ? "1" : "none"));
    }

    /// <summary>ADM-076: every failed message that matches the filters, with the confirmation ticked.</summary>
    public async Task<IActionResult> OnPostRequeueAllAsync(string? confirm, string? site, string? status, string? delivery, string? from, string? to, string? recipient, string? tests, CancellationToken ct)
    {
        var query = Parse(site, status, delivery, from, to, recipient, tests);
        if (query is null || Errors.Count > 0)
        {
            // A filter that means nothing would widen what is sent again; show the list and its errors instead.
            return Redirect(ListLink(null));
        }

        var result = await requeue.RequeueFailedAsync(query, confirm == "yes", Caller.Address(HttpContext), ct);
        return Redirect(ListLink(result.Succeeded ? result.Count.ToString(CultureInfo.InvariantCulture) : "unconfirmed"));
    }

    /// <summary>Not a handler for any verb that changes something: a POST must name its action.</summary>
    public IActionResult OnPost() => StatusCode(StatusCodes.Status405MethodNotAllowed);

    /// <summary>The address of a page of the log with the same filters.</summary>
    public string PageLink(int page)
    {
        var parts = FilterParts();
        parts.Add($"p={page}");
        return "/admin/messages?" + string.Join('&', parts);
    }

    /// <summary>The address a form posts to: the action and the current filters.</summary>
    public string ActionLink(string handler)
    {
        var parts = FilterParts();
        parts.Insert(0, "handler=" + handler);
        return "/admin/messages?" + string.Join('&', parts);
    }

    private string ListLink(string? requeued)
    {
        var parts = FilterParts();
        if (requeued is not null)
        {
            parts.Add("requeued=" + requeued);
        }

        return parts.Count == 0 ? "/admin/messages" : "/admin/messages?" + string.Join('&', parts);
    }

    private List<string> FilterParts() =>
        Filters.Where(f => f.Value.Length > 0).Select(f => $"{f.Key}={Uri.EscapeDataString(f.Value)}").ToList();

    private void ReadRequeued(string? requeued)
    {
        switch (requeued)
        {
            case null:
                return;
            case "none":
                Problem = "That message cannot be sent again: only a failed message that is not a test and whose content is still stored can.";
                return;
            case "unconfirmed":
                Problem = "Nothing was sent again: tick the confirmation first.";
                return;
            case "1":
                Notice = "The message is back in the queue and will be sent at the next turn.";
                return;
        }

        if (int.TryParse(requeued, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count <= MessageRequeueAdmin.MaxAtOnce)
        {
            Notice = count == 0
                ? "No failed message matching these filters could be sent again."
                : $"{AdminView.Count(count, "message is", "messages are")} back in the queue and will be sent at the next turns.";
        }
    }

    /// <summary>Reads the filters into <see cref="Filters"/> and <see cref="Errors"/>; null when nothing should be listed.</summary>
    private MessageLogQuery? Parse(string? site, string? status, string? delivery, string? from, string? to, string? recipient, string? tests)
    {
        var errors = new Dictionary<string, string>();
        var siteId = Clean(site);
        var statusText = Clean(status);
        var deliveryText = Clean(delivery);
        var fromText = Clean(from);
        var toText = Clean(to);
        var recipientText = Clean(recipient);
        var testsText = Clean(tests);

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

        bool? testsValue = testsText switch
        {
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
            return null;
        }

        return new MessageLogQuery(
            siteId,
            statusValue,
            deliveryValue,
            createdFrom,
            lastDay?.AddDays(1),
            searchRecipient is null ? null : SuppressionAddress.Normalize(searchRecipient),
            testsValue);
    }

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
