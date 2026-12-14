using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using WorkBoard.Api.Tests.Fakes;

namespace WorkBoard.Api.Tests;

public class AiActivityTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private static async Task<(Guid Member, Guid Client)> AiToolAsync(TestTenant t, string name)
    {
        var member = await t.ScalarAsync<Guid>(
            "select id from members where tenant_id = @tid and github_login = @login", new { tid = t.Id, login = t.ViewerLogin });
        var client = Guid.NewGuid();
        await t.ExecAsync("""
            insert into mcp_clients (id, tenant_id, owner_member_id, name, token_hash, token_prefix, scope, expires_at)
            values (@client, @tid, @member, @name, @hash, 'wbm_test', 'write', now() + interval '30 days')
            """, new { client, tid = t.Id, member, name, hash = Guid.NewGuid().ToByteArray() });
        return (member, client);
    }

    private static Task NoteAsync(TestTenant t, Guid issue, Guid member, Guid client, string kind, string body,
        string? label = null, TimeSpan? age = null) =>
        t.ExecAsync("""
            insert into ai_notes (tenant_id, issue_id, kind, body, extra, mcp_client_id, member_id, created_at)
            values (@tid, @issue, @kind, @body, @extra::jsonb, @client, @member, now() - @age)
            """, new
        {
            tid = t.Id, issue, kind, body, client, member, age = age ?? TimeSpan.FromMinutes(5),
            extra = label is null ? null : JsonSerializer.Serialize(new { label }),
        });

    private static Task AuditAsync(TestTenant t, Guid issue, Guid member, Guid? client, string action, TimeSpan? age = null,
        DateTime? at = null) =>
        t.ExecAsync("""
            insert into audit_log (tenant_id, member_id, action, target_type, target_id, mcp_client_id, created_at)
            values (@tid, @member, @action, 'issue', @issue, @client, coalesce(@at, now() - @age))
            """, new { tid = t.Id, member, action, issue, client, age = age ?? TimeSpan.FromMinutes(1), at });

    [DbFact]
    public async Task Overview_lists_ai_notes_and_ai_writes_of_the_last_day_only()
    {
        await using var t = await TestTenant.CreateAsync(factory);
        var repo = await t.AddRepoAsync("r");
        var issue = await t.AddIssueAsync(repo, title: "visible");
        var hiddenRepo = await t.AddRepoAsync("hidden");
        await t.ExecAsync("update repositories set sync_enabled = false where id = @hiddenRepo", new { hiddenRepo });
        var hidden = await t.AddIssueAsync(hiddenRepo);
        var (member, client) = await AiToolAsync(t, "Desk helper");

        await NoteAsync(t, issue, member, client, "note", "looks like a duplicate", age: TimeSpan.FromMinutes(30));
        await NoteAsync(t, issue, member, client, "classify", "", label: "bug", age: TimeSpan.FromMinutes(20));
        await NoteAsync(t, issue, member, client, "note", "old", age: TimeSpan.FromHours(25));
        await NoteAsync(t, hidden, member, client, "note", "hidden repo");
        await AuditAsync(t, issue, member, client, "issue.board_update", TimeSpan.FromMinutes(10));
        await AuditAsync(t, issue, member, client, "ai_note.create", TimeSpan.FromMinutes(10));
        await AuditAsync(t, issue, member, null, "issue.comment", TimeSpan.FromMinutes(2));

        var ai = (await t.OverviewAsync()).GetProperty("aiActivity");

        Assert.Equal(["write", "classify", "note"], ai.EnumerateArray().Select(e => e.GetProperty("kind").GetString()).ToList());
        Assert.All(ai.EnumerateArray(), e =>
        {
            Assert.Equal("Desk helper", e.GetProperty("clientName").GetString());
            Assert.Equal(issue.ToString(), e.GetProperty("issue").GetProperty("id").GetString());
            Assert.Equal(t.ViewerLogin, e.GetProperty("owner").GetProperty("githubLogin").GetString());
        });
        Assert.Equal("issue.board_update", ai[0].GetProperty("action").GetString());
        Assert.Equal("bug", ai[1].GetProperty("label").GetString());
        Assert.Equal(JsonValueKind.Null, ai[1].GetProperty("snippet").ValueKind);
        Assert.Equal("looks like a duplicate", ai[2].GetProperty("snippet").GetString());
    }

    [DbFact]
    public async Task Overview_ai_activity_is_empty_without_ai_tools()
    {
        await using var t = await TestTenant.CreateAsync(factory);
        await t.AddIssueAsync(await t.AddRepoAsync("r"));

        Assert.Equal(0, (await t.OverviewAsync()).GetProperty("aiActivity").GetArrayLength());
    }

    [DbFact]
    public async Task Last_board_change_says_when_an_ai_tool_made_it()
    {
        await using var t = await TestTenant.CreateAsync(factory);
        var issue = await t.AddIssueAsync(await t.AddRepoAsync("r"));
        var (member, client) = await AiToolAsync(t, "Desk helper");
        var first = DateTime.UtcNow.AddMinutes(-10);
        var second = DateTime.UtcNow.AddMinutes(-5);

        await t.ExecAsync(
            "insert into issue_events (tenant_id, issue_id, kind, to_value, member_id, at) values (@tid, @issue, 'priority_set', 'high', @member, @first)",
            new { tid = t.Id, issue, member, first });
        await AuditAsync(t, issue, member, null, "issue.board_update", at: first);

        var byHand = (await t.GetAsync($"/api/issues/{issue}")).GetProperty("lastBoardChange");
        Assert.Equal("board", byHand.GetProperty("via").GetString());
        Assert.Equal(JsonValueKind.Null, byHand.GetProperty("clientName").ValueKind);

        // closed/reopened are mirrored a moment before the audit row of the same change.
        await t.ExecAsync(
            "insert into issue_events (tenant_id, issue_id, kind, member_id, at) values (@tid, @issue, 'closed', @member, @second)",
            new { tid = t.Id, issue, member, second });
        await AuditAsync(t, issue, member, client, "issue.board_update", at: second.AddMilliseconds(40));

        var byAi = (await t.GetAsync($"/api/issues/{issue}")).GetProperty("lastBoardChange");
        Assert.Equal("ai_tool", byAi.GetProperty("via").GetString());
        Assert.Equal("Desk helper", byAi.GetProperty("clientName").GetString());
        Assert.Equal(t.ViewerLogin, byAi.GetProperty("by").GetProperty("githubLogin").GetString());
    }

    [DbFact]
    public async Task An_issue_created_by_an_ai_tool_with_a_status_is_not_shown_as_changed_on_the_board()
    {
        await using var t = await TestTenant.CreateAsync(factory);
        var issue = await t.AddIssueAsync(await t.AddRepoAsync("r"));
        var (member, client) = await AiToolAsync(t, "Desk helper");
        var at = DateTime.UtcNow.AddMinutes(-3);
        await t.ExecAsync(
            "insert into issue_events (tenant_id, issue_id, kind, to_value, member_id, at) values (@tid, @issue, 'status_set', 'in_progress', @member, @at)",
            new { tid = t.Id, issue, member, at });
        await AuditAsync(t, issue, member, client, "issue.create", at: at);

        var change = (await t.GetAsync($"/api/issues/{issue}")).GetProperty("lastBoardChange");

        Assert.Equal("ai_tool", change.GetProperty("via").GetString());
        Assert.Equal("Desk helper", change.GetProperty("clientName").GetString());
    }
}
