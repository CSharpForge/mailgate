using Mailgate.Core.Sites;
using Mailgate.Core.Templates;

namespace Mailgate.Core.Tests.Templates;

/// <summary>TPL-001, TPL-002, TPL-008, TPL-009: the rules behind the Templates pages.</summary>
public class TemplateAdminTests
{
    private const string Caller = "10.0.0.5";
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    private readonly InMemoryTemplateStore _store = new();
    private readonly InMemorySiteStore _sites = new();
    private readonly InMemoryAuditLog _audit = new();
    private readonly FakeTime _time = new(Now);
    private readonly TemplateAdmin _admin;

    public TemplateAdminTests()
    {
        _admin = new TemplateAdmin(_store, _sites, _audit, _time);
        _sites.Put(new SiteRecord("site-a", "Site A", null, "hash-a", 60, [], true, Now, Now, "support@a.test"));
        _sites.Put(new SiteRecord("site-b", "Site B", null, "hash-b", 60, [], false, Now, Now, "support@b.test"));
    }

    private static TemplateForm Form(string? site = "site-a", string? name = "welcome") =>
        new(site, name, "Welcome, {{name}}", "<p>Hi {{ name }}</p>", "Hi {{name}}");

    private IEnumerable<string> Audit() => _audit.Entries.Select(e => $"{e.Action} {e.Target} {e.Address}");

    [Fact]
    public async Task A_valid_template_is_created_for_its_site_and_audited_without_its_text()
    {
        var change = await _admin.CreateAsync(Form(), Caller);

        Assert.True(change.Succeeded);
        var stored = Assert.Single(await _store.ListAsync());
        Assert.Equal(("site-a", "welcome", "Welcome, {{name}}", "<p>Hi {{ name }}</p>", "Hi {{name}}", Now),
            (stored.SiteId, stored.Name, stored.Subject, stored.HtmlBody, stored.TextBody, stored.UpdatedAt));
        Assert.Equal(stored.Id, change.Template!.Id);
        Assert.Equal(["template.created site-a/welcome " + Caller], Audit());
        Assert.DoesNotContain(_audit.Entries, e => (e.Target ?? "").Contains("Welcome", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_disabled_site_can_have_templates_but_an_unknown_site_cannot()
    {
        Assert.True((await _admin.CreateAsync(Form("site-b"), Caller)).Succeeded);

        var change = await _admin.CreateAsync(Form("nope"), Caller);

        Assert.Contains("SiteId", change.Errors.Keys);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Welcome")]
    [InlineData("wel come")]
    [InlineData("welcome_1")]
    [InlineData("a-very-long-name-that-goes-on-and-on-and-on-and-on-and-on-and-on-x")]
    public async Task A_name_that_is_not_1_to_64_lower_case_letters_digits_or_dashes_is_refused(string? name)
    {
        var change = await _admin.CreateAsync(Form(name: name), Caller);

        Assert.Contains("Name", change.Errors.Keys);
        Assert.Empty(await _store.ListAsync());
    }

    [Fact]
    public async Task A_name_is_unique_within_its_site_only()
    {
        await _admin.CreateAsync(Form(), Caller);

        var same = await _admin.CreateAsync(Form(), Caller);
        var other = await _admin.CreateAsync(Form("site-b"), Caller);

        Assert.Contains("Name", same.Errors.Keys);
        Assert.True(other.Succeeded);
    }

    [Theory]
    [InlineData(null, "<p>x</p>", null, "Subject")]
    [InlineData("  ", "<p>x</p>", null, "Subject")]
    [InlineData("Line\nbreak", "<p>x</p>", null, "Subject")]
    [InlineData("Hi", null, null, "Body")]
    [InlineData("Hi", " ", "\n", "Body")]
    [InlineData("Hi {{name}", "<p>x</p>", null, "Subject")]
    [InlineData("Hi", "<p>{{name}</p>", null, "HtmlBody")]
    [InlineData("Hi", null, "{{ first name }}", "TextBody")]
    public async Task A_subject_or_body_that_breaks_the_rules_is_refused_naming_the_field(string? subject, string? html, string? text, string field)
    {
        var change = await _admin.CreateAsync(new TemplateForm("site-a", "welcome", subject, html, text), Caller);

        Assert.Contains(field, change.Errors.Keys);
        Assert.Empty(await _store.ListAsync());
    }

    [Fact]
    public async Task Subject_and_bodies_have_the_send_API_limits()
    {
        var longSubject = await _admin.CreateAsync(Form() with { Subject = new string('s', 256) }, Caller);
        var bigBody = await _admin.CreateAsync(Form() with { HtmlBody = new string('h', 200 * 1024), TextBody = new string('t', 57 * 1024) }, Caller);

        Assert.Contains("Subject", longSubject.Errors.Keys);
        Assert.Contains("Body", bigBody.Errors.Keys);
    }

    [Fact]
    public async Task An_update_changes_name_subject_and_bodies_but_never_the_site()
    {
        var created = (await _admin.CreateAsync(Form(), Caller)).Template!;
        _time.Set(Now.AddHours(1));

        var change = await _admin.UpdateAsync(created.Id, new TemplateForm("site-b", "hello", "Hello", null, "Plain"), Caller);

        Assert.True(change.Succeeded);
        var stored = (await _store.GetAsync(created.Id))!;
        Assert.Equal(("site-a", "hello", "Hello", (string?)null, "Plain", Now.AddHours(1)),
            (stored.SiteId, stored.Name, stored.Subject, stored.HtmlBody, stored.TextBody, stored.UpdatedAt));
        Assert.Equal("template.updated site-a/hello " + Caller, Audit().Last());
    }

    [Fact]
    public async Task An_update_to_a_taken_name_or_of_a_missing_template_is_refused()
    {
        var first = (await _admin.CreateAsync(Form(), Caller)).Template!;
        await _admin.CreateAsync(Form(name: "reset"), Caller);

        var taken = await _admin.UpdateAsync(first.Id, Form(name: "reset"), Caller);
        var missing = await _admin.UpdateAsync(Guid.NewGuid(), Form(), Caller);

        Assert.Contains("Name", taken.Errors.Keys);
        Assert.True(missing.NotFound);
        Assert.Equal("welcome", (await _store.GetAsync(first.Id))!.Name);
    }

    [Fact]
    public async Task Removing_needs_the_confirmation_and_is_audited()
    {
        var created = (await _admin.CreateAsync(Form(), Caller)).Template!;

        var unconfirmed = await _admin.RemoveAsync(created.Id, confirmed: false, Caller);
        Assert.Contains("Confirm", unconfirmed.Errors.Keys);
        Assert.NotNull(await _store.GetAsync(created.Id));

        var removed = await _admin.RemoveAsync(created.Id, confirmed: true, Caller);

        Assert.True(removed.Succeeded);
        Assert.Null(await _store.GetAsync(created.Id));
        Assert.Equal("template.removed site-a/welcome " + Caller, Audit().Last());
        Assert.True((await _admin.RemoveAsync(created.Id, confirmed: true, Caller)).NotFound);
    }

    [Fact]
    public async Task A_preview_renders_the_sample_values_and_stores_and_audits_nothing()
    {
        var created = (await _admin.CreateAsync(Form(), Caller)).Template!;
        var entries = _audit.Entries.Count;

        var preview = TemplateAdmin.Preview(created, new Dictionary<string, string> { ["name"] = "<Ada>" });

        Assert.Empty(preview.Errors);
        Assert.Equal(("Welcome, <Ada>", "<p>Hi &lt;Ada&gt;</p>", "Hi <Ada>"), (preview.Subject, preview.HtmlBody, preview.TextBody));
        Assert.Equal(entries, _audit.Entries.Count);
        Assert.Single(await _store.ListAsync());
    }

    [Fact]
    public void A_preview_without_a_value_names_the_missing_placeholders()
    {
        var template = new MessageTemplate(Guid.NewGuid(), "site-a", "t", "{{a}} {{b}}", null, "{{c}}", Now);

        var preview = TemplateAdmin.Preview(template, new Dictionary<string, string> { ["b"] = "x" });

        Assert.Equal("No value for: a, c.", preview.Errors["Values"]);
        Assert.Equal(["a", "b", "c"], TemplateAdmin.Placeholders(template));
    }
}
