using Mailgate.Core.Domains;

namespace Mailgate.Core.Tests.Domains;

/// <summary>DOM-004 to DOM-009: what mailgate would do with each record the providers ask for.</summary>
public class DnsPlannerTests
{
    private const string Domain = "example.test";

    private static ProviderRecord Need(string provider, string type, string name, string value, string purpose = "DKIM", int? priority = null) =>
        new(provider, new RequiredRecord(new DnsRecord(type, name, value, priority), purpose));

    private static ZoneRecord Have(string type, string name, string value, int? priority = null, string id = "id-1") => new(id, type, name, value, priority);

    private static DnsPlanItem Single(DnsPlan plan) => Assert.Single(plan.Items);

    [Theory]
    [InlineData("@", "example.test")]
    [InlineData("", "example.test")]
    [InlineData("example.test", "example.test")]
    [InlineData("EXAMPLE.test.", "example.test")]
    [InlineData("mail._domainkey", "mail._domainkey.example.test")]
    [InlineData("mail._domainkey.", "mail._domainkey.example.test")]
    [InlineData("s1._domainkey.example.test", "s1._domainkey.example.test")]
    public void Relative_names_become_full_names(string name, string expected) => Assert.Equal(expected, DnsNames.Full(name, Domain));

    [Theory]
    [InlineData("v=DKIM1; p=abc", "v=DKIM1; p=abc")]
    [InlineData("\"v=DKIM1; p=abc\"", "v=DKIM1; p=abc")]
    [InlineData("\"v=DKIM1; p=a\" \"bc\"", "v=DKIM1; p=abc")]
    [InlineData("  \"a\\\"b\"  ", "a\"b")]
    public void Txt_values_are_compared_without_quotes_or_splits(string value, string expected) => Assert.Equal(expected, DnsNames.TxtValue(value));

    [Fact]
    public void A_record_already_in_the_zone_is_present_even_when_quoted_and_relative()
    {
        var plan = DnsPlanner.Plan(Domain, [Need("brevo", "TXT", "mail._domainkey", "v=DKIM1; p=abc")], [Have("TXT", "mail._domainkey.example.test", "\"v=DKIM1; p=abc\"")]);

        var item = Single(plan);
        Assert.Equal(DnsAction.Present, item.Action);
        Assert.Equal("mail._domainkey.example.test", item.Record.Name);
        Assert.Equal(0, plan.Changes);
    }

    [Fact]
    public void A_cname_target_is_compared_without_case_or_final_dot()
    {
        var plan = DnsPlanner.Plan(Domain, [Need("postmark", "CNAME", "pm-bounces.example.test", "PM.MTASV.net.", "Return path")], [Have("CNAME", "pm-bounces.example.test", "pm.mtasv.net")]);

        Assert.Equal(DnsAction.Present, Single(plan).Action);
    }

    [Fact]
    public void A_missing_record_is_added()
    {
        var plan = DnsPlanner.Plan(Domain, [Need("postmark", "CNAME", "pm-bounces.example.test", "pm.mtasv.net", "Return path")], []);

        var item = Single(plan);
        Assert.Equal(DnsAction.Add, item.Action);
        Assert.Equal(new DnsRecord("CNAME", "pm-bounces.example.test", "pm.mtasv.net"), item.Record);
        Assert.Equal(["postmark"], item.Providers);
        Assert.Equal(1, plan.Changes);
    }

    [Fact]
    public void The_same_record_from_two_providers_appears_once_naming_both()
    {
        var plan = DnsPlanner.Plan(
            Domain,
            [Need("a", "TXT", "@", "verify=1", "Ownership"), Need("b", "TXT", "example.test", "\"verify=1\"", "Ownership")],
            []);

        var item = Single(plan);
        Assert.Equal(["a", "b"], item.Providers);
        Assert.Equal(DnsAction.Add, item.Action);
    }

    [Fact]
    public void A_cname_where_another_record_exists_is_a_conflict()
    {
        var plan = DnsPlanner.Plan(Domain, [Need("x", "CNAME", "mail", "send.example.net", "SPF")], [Have("A", "mail.example.test", "192.0.2.1")]);

        var item = Single(plan);
        Assert.Equal(DnsAction.Conflict, item.Action);
        Assert.Contains("already has", item.Note);
    }

    [Fact]
    public void A_different_cname_is_a_conflict()
    {
        var plan = DnsPlanner.Plan(Domain, [Need("x", "CNAME", "track", "a.example.net")], [Have("CNAME", "track.example.test", "b.example.net")]);

        Assert.Equal(DnsAction.Conflict, Single(plan).Action);
    }

    [Fact]
    public void A_txt_or_mx_where_a_cname_exists_is_a_conflict()
    {
        var plan = DnsPlanner.Plan(
            Domain,
            [Need("x", "TXT", "_dmarc", "v=DMARC1; p=none", "DMARC"), Need("y", "MX", "send", "feedback.example.net", "SPF", 10), Need("y", "TXT", "send", "hello", "Ownership")],
            [Have("CNAME", "send.example.test", "elsewhere.example.net")]);

        Assert.Equal(DnsAction.Conflict, plan.Items.Single(i => i.Record.Type == "MX").Action);
        Assert.Equal(DnsAction.Conflict, plan.Items.Single(i => i.Record.Name == "send.example.test" && i.Record.Type == "TXT").Action);
    }

    [Fact]
    public void A_different_dkim_key_at_the_same_name_is_a_conflict_but_other_txt_records_may_share_a_name()
    {
        var plan = DnsPlanner.Plan(
            Domain,
            [Need("x", "TXT", "mail._domainkey", "p=new"), Need("y", "TXT", "@", "brevo-code=1", "Ownership")],
            [Have("TXT", "mail._domainkey.example.test", "p=old", id: "k"), Have("TXT", "example.test", "google-site-verification=abc", id: "g")]);

        Assert.Equal(DnsAction.Conflict, plan.Items.Single(i => i.Record.Name.StartsWith("mail.", StringComparison.Ordinal)).Action);
        Assert.Equal(DnsAction.Add, plan.Items.Single(i => i.Record.Name == Domain).Action);
    }

    [Fact]
    public void Two_providers_asking_for_different_keys_at_one_dkim_name_conflict_with_each_other()
    {
        var plan = DnsPlanner.Plan(Domain, [Need("a", "TXT", "k._domainkey", "p=1"), Need("b", "TXT", "k._domainkey", "p=2")], []);

        Assert.Equal([DnsAction.Add, DnsAction.Conflict], plan.Items.Select(i => i.Action));
    }

    [Fact]
    public void An_mx_with_another_target_is_a_conflict_and_the_same_target_is_present()
    {
        var other = DnsPlanner.Plan(Domain, [Need("x", "MX", "@", "mx.provider.net", "Inbound", 10)], [Have("MX", "example.test", "mx00.ionos.com", 10)]);
        var same = DnsPlanner.Plan(Domain, [Need("x", "MX", "send", "feedback.example.net", "SPF", 10)], [Have("MX", "send.example.test", "feedback.example.net.", 10)]);

        Assert.Equal(DnsAction.Conflict, Single(other).Action);
        Assert.Equal(DnsAction.Present, Single(same).Action);
    }

    [Fact]
    public void Spf_terms_are_merged_into_the_existing_record_before_its_all_term()
    {
        var plan = DnsPlanner.Plan(
            Domain,
            [Need("mailjet", "TXT", "@", "v=spf1 include:spf.mailjet.com ~all", "SPF"), Need("maileroo", "TXT", "example.test", "v=spf1 include:spf.maileroo.com ~all", "SPF")],
            [Have("TXT", "example.test", "\"v=spf1 include:_spf-us.ionos.com ~all\"", id: "spf")]);

        var item = Single(plan);
        Assert.Equal(DnsAction.Update, item.Action);
        Assert.Equal("spf", item.ExistingId);
        Assert.Equal("v=spf1 include:_spf-us.ionos.com include:spf.mailjet.com include:spf.maileroo.com ~all", item.Record.Value);
        Assert.Equal(["mailjet", "maileroo"], item.Providers);
        Assert.Null(item.Note);
    }

    [Fact]
    public void An_spf_record_that_already_has_every_term_is_present()
    {
        var plan = DnsPlanner.Plan(Domain, [Need("m", "TXT", "@", "v=spf1 include:spf.mailjet.com ~all", "SPF")], [Have("TXT", "example.test", "v=spf1 INCLUDE:spf.mailjet.com -all")]);

        Assert.Equal(DnsAction.Present, Single(plan).Action);
    }

    [Fact]
    public void Without_an_spf_record_one_is_added()
    {
        var plan = DnsPlanner.Plan(
            Domain,
            [Need("resend", "TXT", "send", "\"v=spf1 include:amazonses.com ~all\"", "SPF")],
            [Have("TXT", "send.example.test", "something-else")]);

        var item = Single(plan);
        Assert.Equal(DnsAction.Add, item.Action);
        Assert.Equal("v=spf1 include:amazonses.com ~all", item.Record.Value);
    }

    [Fact]
    public void A_bare_spf_term_from_a_provider_is_read_as_a_term()
    {
        var plan = DnsPlanner.Plan(Domain, [Need("m", "TXT", "@", "include:spf.mailjet.com", "SPF")], [Have("TXT", "example.test", "v=spf1 mx ~all")]);

        Assert.Equal("v=spf1 mx include:spf.mailjet.com ~all", Single(plan).Record.Value);
    }

    [Fact]
    public void Two_spf_records_at_one_name_are_a_conflict()
    {
        var plan = DnsPlanner.Plan(
            Domain,
            [Need("m", "TXT", "@", "v=spf1 include:spf.mailjet.com ~all", "SPF")],
            [Have("TXT", "example.test", "v=spf1 mx ~all", id: "1"), Have("TXT", "example.test", "v=spf1 a ~all", id: "2")]);

        Assert.Equal(DnsAction.Conflict, Single(plan).Action);
    }

    [Fact]
    public void A_merged_spf_record_with_more_than_ten_lookups_carries_a_warning()
    {
        var existing = "v=spf1 a mx include:a.example include:b.example include:c.example include:d.example include:e.example include:f.example include:g.example ~all";
        var plan = DnsPlanner.Plan(
            Domain,
            [Need("m", "TXT", "@", "v=spf1 include:h.example include:i.example ~all", "SPF")],
            [Have("TXT", "example.test", existing)]);

        var item = Single(plan);
        Assert.Equal(DnsAction.Update, item.Action);
        Assert.Contains("11", item.Note);
    }

    [Fact]
    public void An_existing_dmarc_record_of_any_type_is_kept()
    {
        var plan = DnsPlanner.Plan(Domain, [Need("brevo", "TXT", "_dmarc", "v=DMARC1; p=none", "DMARC")], [Have("CNAME", "_dmarc.example.test", "dmarc.ionos.com")]);

        var item = Single(plan);
        Assert.Equal(DnsAction.Kept, item.Action);
        Assert.Equal(0, plan.Changes);
    }

    [Fact]
    public void Without_a_dmarc_record_the_first_one_asked_for_is_added_once()
    {
        var plan = DnsPlanner.Plan(
            Domain,
            [Need("brevo", "TXT", "_dmarc", "v=DMARC1; p=none; rua=mailto:x@example.test", "DMARC"), Need("maileroo", "TXT", "_dmarc.example.test", "v=DMARC1; p=none", "DMARC")],
            []);

        var item = Single(plan);
        Assert.Equal(DnsAction.Add, item.Action);
        Assert.Equal("v=DMARC1; p=none; rua=mailto:x@example.test", item.Record.Value);
        Assert.Equal(["brevo", "maileroo"], item.Providers);
    }

    [Fact]
    public void An_unsupported_record_type_is_a_conflict()
    {
        var plan = DnsPlanner.Plan(Domain, [Need("x", "A", "track", "192.0.2.1", "Tracking")], []);

        Assert.Equal(DnsAction.Conflict, Single(plan).Action);
    }
}
