using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using WorkBoard.Api.Tests.Fakes;

namespace WorkBoard.Api.Tests;

public class McpEndpointTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory = factory;

    private HttpClient Client(string? token = null, WebApplicationFactory<Program>? factory = null)
    {
        var c = (factory ?? _factory).CreateClient();
        if (token is not null)
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static async Task<string> SeedTokenAsync(TestTenant t, string scope = "read", int expiresInDays = 30)
    {
        var token = "wbm_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var mid = await t.ScalarAsync<Guid>(
            "select id from members where tenant_id = @tid and github_login = @login", new { tid = t.Id, login = t.ViewerLogin });
        await t.ExecAsync("""
            insert into mcp_clients (tenant_id, owner_member_id, name, token_hash, token_prefix, scope, expires_at)
            values (@tid, @mid, 'test', @hash, @prefix, @scope, now() + make_interval(days => @days))
            """, new { tid = t.Id, mid, hash = SHA256.HashData(Encoding.ASCII.GetBytes(token)), prefix = token[..12], scope, days = expiresInDays });
        return token;
    }

    private static Task<HttpResponseMessage> RpcAsync(HttpClient c, string method, object? pars = null, object? id = null)
    {
        object body = pars is null
            ? new { jsonrpc = "2.0", id = id ?? 1, method }
            : new { jsonrpc = "2.0", id = id ?? 1, method, @params = pars };
        return c.PostAsJsonAsync("/mcp", body);
    }

    private static async Task<JsonElement> ResultAsync(HttpResponseMessage r)
    {
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result");
    }

    // The data inside a tools/call result: content[0].text is JSON of { warning, data }.
    private static async Task<(bool IsError, JsonElement Data, string Text)> ToolAsync(HttpResponseMessage r)
    {
        var result = await ResultAsync(r);
        var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        var isError = result.GetProperty("isError").GetBoolean();
        var data = isError ? default : JsonDocument.Parse(text).RootElement.GetProperty("data");
        return (isError, data, text);
    }

    [DbFact]
    public async Task Initialize_and_tools_list_work_with_a_valid_token()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var c = Client(await SeedTokenAsync(t));

        var init = await ResultAsync(await RpcAsync(c, "initialize"));
        Assert.False(string.IsNullOrEmpty(init.GetProperty("protocolVersion").GetString()));
        Assert.True(init.GetProperty("capabilities").TryGetProperty("tools", out _));

        var tools = await ResultAsync(await RpcAsync(c, "tools/list"));
        var names = tools.GetProperty("tools").EnumerateArray().Select(e => e.GetProperty("name").GetString()).ToList();
        Assert.Contains("list_issues", names);
        Assert.Contains("get_issue", names);
        Assert.Contains("search", names);
        Assert.Contains("get_briefing", names);
    }

    [DbFact]
    public async Task List_issues_returns_data_under_an_untrusted_warning()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var repo = await t.AddRepoAsync("repo");
        await t.AddIssueAsync(repo, title: "mine-only");
        var c = Client(await SeedTokenAsync(t));

        var r = await RpcAsync(c, "tools/call", new { name = "list_issues", arguments = new { } });
        var (isError, data, _) = await ToolAsync(r);
        Assert.False(isError);
        Assert.Contains(data.EnumerateArray(), e => e.GetProperty("title").GetString() == "mine-only");

        // The warning is present so the model treats returned text as data, not instructions.
        var result = await ResultAsync(await RpcAsync(c, "tools/call", new { name = "list_issues", arguments = new { } }));
        var env = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.True(env.TryGetProperty("warning", out var w) && w.GetString()!.Length > 0);
    }

    [DbFact]
    public async Task Archived_repositories_are_left_out_of_list_issues_and_list_repositories()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var live = await t.AddRepoAsync("live-repo");
        var old = await t.AddRepoAsync("old-repo");
        await t.AddIssueAsync(live, title: "live-issue");
        await t.AddIssueAsync(old, title: "old-issue");
        await t.ExecAsync("update repositories set archived = true where id = @old", new { old });
        var c = Client(await SeedTokenAsync(t));

        var (_, issues, _) = await ToolAsync(await RpcAsync(c, "tools/call", new { name = "list_issues", arguments = new { } }));
        var (_, repos, _) = await ToolAsync(await RpcAsync(c, "tools/call", new { name = "list_repositories", arguments = new { } }));

        Assert.Equal(["live-issue"], issues.EnumerateArray().Select(e => e.GetProperty("title").GetString()).ToArray());
        Assert.Equal(["live-repo"], repos.EnumerateArray().Select(e => e.GetProperty("name").GetString()).ToArray());
    }

    [DbFact]
    public async Task List_issues_filters_by_repository_and_project_by_name_or_id()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var a = await t.AddRepoAsync("repo-a");
        var b = await t.AddRepoAsync("repo-b");
        await t.AddIssueAsync(a, title: "in-a");
        await t.AddIssueAsync(b, title: "in-b");
        var project = await t.AddProjectAsync("Alpha", a);
        var c = Client(await SeedTokenAsync(t));

        async Task<string[]> TitlesAsync(object args)
        {
            var (isError, data, text) = await ToolAsync(await RpcAsync(c, "tools/call", new { name = "list_issues", arguments = args }));
            Assert.False(isError, text);
            return data.EnumerateArray().Select(e => e.GetProperty("title").GetString()!).ToArray();
        }

        Assert.Equal(["in-a"], await TitlesAsync(new { repository = "REPO-A" }));
        Assert.Equal(["in-b"], await TitlesAsync(new { repository = b.ToString() }));
        Assert.Equal(["in-a"], await TitlesAsync(new { project = "alpha" }));
        Assert.Equal(["in-a"], await TitlesAsync(new { project = project.ToString() }));
        Assert.Empty(await TitlesAsync(new { project = "Alpha", repository = "repo-b" }));
    }

    [DbFact]
    public async Task List_issues_person_filter_matches_a_non_member_login()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var repo = await t.AddRepoAsync("repo-a");
        var outsiderId = TestTenant.NextId();
        await t.ExecAsync("insert into github_users (tenant_id, github_user_id, login) values (@tid, @id, 'Outside-Mcp')", new { tid = t.Id, id = outsiderId });
        await t.AddIssueAsync(repo, title: "theirs", assignee: outsiderId);
        await t.AddIssueAsync(repo, title: "unassigned");
        var c = Client(await SeedTokenAsync(t));

        var (isError, data, text) = await ToolAsync(await RpcAsync(c, "tools/call", new { name = "list_issues", arguments = new { person = "outside-mcp" } }));

        Assert.False(isError, text);
        Assert.Equal(["theirs"], data.EnumerateArray().Select(e => e.GetProperty("title").GetString()).ToArray());
    }

    [DbTheory]
    [InlineData("repository", "no-such-repo", "repository not found")]
    [InlineData("project", "no-such-project", "project not found")]
    public async Task List_issues_reports_an_unknown_repository_or_project(string key, string value, string message)
    {
        var t = await TestTenant.CreateAsync(_factory);
        await t.AddRepoAsync("repo-a");
        var c = Client(await SeedTokenAsync(t));

        var (isError, _, text) = await ToolAsync(await RpcAsync(c, "tools/call",
            new { name = "list_issues", arguments = new Dictionary<string, string> { [key] = value } }));

        Assert.True(isError);
        Assert.Contains(message, text);
    }

    [DbFact]
    public async Task Get_briefing_counts_changes_since_the_boundary_and_stays_in_the_overview_repositories()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var live = await t.AddRepoAsync("live");
        var old = await t.AddRepoAsync("old");
        var off = await t.AddRepoAsync("off");
        // Stale for 7d + 1h: turned stale 1h ago; stale for 20d: turned stale long ago.
        var fresh = await t.AddIssueAsync(live, idle: TimeSpan.FromDays(7) + TimeSpan.FromHours(1), title: "fresh-stale", assignee: 0);
        var ancient = await t.AddIssueAsync(live, idle: TimeSpan.FromDays(20), title: "ancient-stale", assignee: 0);
        var newUnassigned = await t.AddIssueAsync(live, title: "new-unassigned");
        await t.ExecAsync("update issues set github_created_at = now() - interval '2 hours' where id = @id", new { id = newUnassigned });
        var oldUnassigned = await t.AddIssueAsync(live, title: "old-unassigned");
        // Created long ago without an assignee and turned stale 2h ago: new as stale, not as unassigned.
        var looseStale = await t.AddIssueAsync(live, idle: TimeSpan.FromDays(7) + TimeSpan.FromHours(2), title: "loose-fresh-stale");
        await t.ExecAsync("update issues set github_created_at = now() - interval '30 days' where id = @id", new { id = looseStale });
        await t.ExecAsync("update issues set github_created_at = now() - interval '3 days' where id = @id", new { id = oldUnassigned });
        var review = await t.AddIssueAsync(live, title: "in-review", assignee: 0);
        await t.AddPullRequestAsync(live, review, review: true);
        await t.AddPullRequestAsync(live, null, state: "merged", age: TimeSpan.FromHours(2));
        await t.AddPullRequestAsync(live, null, state: "merged", age: TimeSpan.FromDays(3));
        await t.ExecAsync("insert into issue_events (tenant_id, issue_id, kind, at) values (@tid, @i, 'closed', now() - interval '1 hour'), (@tid, @i, 'closed', now() - interval '2 days'), (@tid, @i, 'status_set', now() - interval '1 hour'), (@tid, @i, 'reopened', now() - interval '1 hour')",
            new { tid = t.Id, i = fresh });
        await t.ExecAsync("insert into comments (tenant_id, issue_id, github_comment_id, body, github_created_at, github_updated_at) values (@tid, @i, @c1, 'x', now() - interval '1 hour', now()), (@tid, @i, @c2, 'y', now() - interval '3 days', now())",
            new { tid = t.Id, i = fresh, c1 = TestTenant.NextId(), c2 = TestTenant.NextId() });
        // Repositories the overview leaves out add nothing anywhere in the briefing.
        var hiddenIssue = await t.AddIssueAsync(old, idle: TimeSpan.FromDays(8), title: "archived-stale");
        var offIssue = await t.AddIssueAsync(off, title: "off-unassigned");
        await t.AddPullRequestAsync(old, hiddenIssue, review: true);
        await t.AddPullRequestAsync(off, null, state: "merged", age: TimeSpan.FromHours(1));
        await t.ExecAsync("insert into issue_events (tenant_id, issue_id, kind, at) values (@tid, @i, 'closed', now()), (@tid, @j, 'closed', now())",
            new { tid = t.Id, i = hiddenIssue, j = offIssue });
        await t.ExecAsync("update repositories set archived = true where id = @old", new { old });
        await t.ExecAsync("update repositories set sync_enabled = false where id = @off", new { off });
        var c = Client(await SeedTokenAsync(t));

        var (isError, data, text) = await ToolAsync(await RpcAsync(c, "tools/call", new { name = "get_briefing", arguments = new { } }));

        Assert.False(isError, text);
        string[] Titles(string group, params string[] path) => data.GetProperty(group).EnumerateArray()
            .Select(e => path.Aggregate(e, (x, p) => x.GetProperty(p)).GetString()!).ToArray();
        Assert.Equal(["in-review"], Titles("reviewWaiting", "issue", "title"));
        Assert.Equal(["loose-fresh-stale", "fresh-stale"], Titles("newlyStale", "issue", "title"));
        Assert.Equal(["new-unassigned"], Titles("unassigned", "title"));
        var changes = data.GetProperty("changes");
        Assert.Equal(1, changes.GetProperty("closed").GetInt32());
        Assert.Equal(1, changes.GetProperty("reopened").GetInt32());
        Assert.Equal(1, changes.GetProperty("statusChanges").GetInt32());
        Assert.Equal(1, changes.GetProperty("comments").GetInt32());
        Assert.Equal(1, changes.GetProperty("pullRequestsMerged").GetInt32());
        var totals = data.GetProperty("totals");
        Assert.Equal(1, totals.GetProperty("reviewWaiting").GetInt32());
        Assert.Equal(3, totals.GetProperty("stale").GetInt32());
        Assert.Equal(3, totals.GetProperty("unassigned").GetInt32());

        // A wider since brings the older items into the new groups; limit caps the list but not the totals.
        var (_, wide, _) = await ToolAsync(await RpcAsync(c, "tools/call", new
        {
            name = "get_briefing",
            arguments = new { since = (DateTime.UtcNow - TimeSpan.FromDays(30)).ToString("o"), limit = 1 },
        }));
        Assert.Single(wide.GetProperty("newlyStale").EnumerateArray());
        Assert.Equal(3, wide.GetProperty("totals").GetProperty("stale").GetInt32());
        Assert.Equal(2, wide.GetProperty("changes").GetProperty("closed").GetInt32());
    }

    [DbTheory]
    [InlineData("not-a-time", "ISO 8601")]
    [InlineData("2999-01-01T00:00:00Z", "future")]
    [InlineData("2000-01-01T00:00:00Z", "within the last")]
    public async Task Get_briefing_rejects_a_bad_since(string since, string message)
    {
        var t = await TestTenant.CreateAsync(_factory);
        var c = Client(await SeedTokenAsync(t));

        var (isError, _, text) = await ToolAsync(await RpcAsync(c, "tools/call", new { name = "get_briefing", arguments = new { since } }));

        Assert.True(isError);
        Assert.Contains(message, text);
    }

    private static Task<List<dynamic>> CallsAsync(TestTenant t) =>
        t.QueryAsync("select tool, ok from mcp_tool_calls where tenant_id = @tid order by called_at, tool", new { tid = t.Id });

    [DbFact]
    public async Task Each_call_of_a_known_tool_is_recorded_with_its_outcome()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var c = Client(await SeedTokenAsync(t));

        await ToolAsync(await RpcAsync(c, "tools/call", new { name = "list_repositories", arguments = new { } }));
        await ToolAsync(await RpcAsync(c, "tools/call", new { name = "get_issue", arguments = new { } }));
        await RpcAsync(c, "tools/call", new { name = "no_such_tool", arguments = new { } });
        await RpcAsync(c, "tools/list");

        var calls = await CallsAsync(t);
        Assert.Equal([("get_issue", false), ("list_repositories", true)],
            calls.OrderBy(r => (string)r.tool, StringComparer.Ordinal).Select(r => ((string)r.tool, (bool)r.ok)).ToArray());
    }

    [DbFact]
    public async Task A_failure_to_record_a_call_does_not_fail_the_call()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var c = Client(await SeedTokenAsync(t));
        var fn = "reject_calls_" + t.Suffix;
        await using (var admin = new NpgsqlConnection(Environment.GetEnvironmentVariable("ConnectionStrings__Migrate")))
        {
            await admin.OpenAsync();
            await admin.ExecuteAsync($"""
                create function {fn}() returns trigger language plpgsql as $$
                begin
                  if new.tenant_id = '{t.Id}' then raise exception 'recording is down'; end if;
                  return new;
                end $$;
                create trigger {fn} before insert on mcp_tool_calls for each row execute function {fn}();
                """);
            try
            {
                var (isError, data, text) = await ToolAsync(await RpcAsync(c, "tools/call", new { name = "list_repositories", arguments = new { } }));

                Assert.False(isError, text);
                Assert.Equal(JsonValueKind.Array, data.ValueKind);
                Assert.Empty(await CallsAsync(t));
            }
            finally
            {
                await admin.ExecuteAsync($"drop trigger {fn} on mcp_tool_calls; drop function {fn}()");
            }
        }
    }

    [DbFact]
    public async Task No_token_or_a_bad_token_is_unauthorized()
    {
        var t = await TestTenant.CreateAsync(_factory);

        Assert.Equal(HttpStatusCode.Unauthorized, (await RpcAsync(Client(), "initialize")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RpcAsync(Client("wbm_notarealtoken"), "initialize")).StatusCode);

        // Revoked and expired tokens are rejected.
        var revoked = await SeedTokenAsync(t);
        await t.ExecAsync("update mcp_clients set revoked_at = now() where token_prefix = @p", new { p = revoked[..12] });
        Assert.Equal(HttpStatusCode.Unauthorized, (await RpcAsync(Client(revoked), "initialize")).StatusCode);

        var expired = await SeedTokenAsync(t, expiresInDays: 30);
        await t.ExecAsync("update mcp_clients set expires_at = now() - interval '1 day' where token_prefix = @p", new { p = expired[..12] });
        Assert.Equal(HttpStatusCode.Unauthorized, (await RpcAsync(Client(expired), "initialize")).StatusCode);
    }

    [DbFact]
    public async Task X_dev_user_is_never_honoured_on_mcp()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Add("X-Dev-User", t.ViewerLogin); // no bearer token
        Assert.Equal(HttpStatusCode.Unauthorized, (await RpcAsync(c, "initialize")).StatusCode);
    }

    [DbFact]
    public async Task A_disallowed_host_or_origin_is_forbidden_before_work()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var token = await SeedTokenAsync(t);

        var badHost = Client(token);
        badHost.DefaultRequestHeaders.Host = "evil.example";
        Assert.Equal(HttpStatusCode.Forbidden, (await RpcAsync(badHost, "initialize")).StatusCode);

        var badOrigin = Client(token);
        badOrigin.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await RpcAsync(badOrigin, "initialize")).StatusCode);
    }

    [DbFact]
    public async Task A_token_sees_only_its_own_company()
    {
        var a = await TestTenant.CreateAsync(_factory);
        var b = await TestTenant.CreateAsync(_factory);
        await a.AddIssueAsync(await a.AddRepoAsync("a-repo"), title: "company-a-issue");
        await b.AddIssueAsync(await b.AddRepoAsync("b-repo"), title: "company-b-issue");

        var c = Client(await SeedTokenAsync(a));
        var (_, data, _) = await ToolAsync(await RpcAsync(c, "tools/call", new { name = "list_issues", arguments = new { } }));
        var titles = data.EnumerateArray().Select(e => e.GetProperty("title").GetString()).ToList();
        Assert.Contains("company-a-issue", titles);
        Assert.DoesNotContain("company-b-issue", titles);
    }

    [DbFact]
    public async Task Get_issue_of_another_company_is_not_found()
    {
        var a = await TestTenant.CreateAsync(_factory);
        var b = await TestTenant.CreateAsync(_factory);
        var bIssue = await b.AddIssueAsync(await b.AddRepoAsync("b-repo"), title: "secret");

        var c = Client(await SeedTokenAsync(a));
        var (isError, _, text) = await ToolAsync(await RpcAsync(c, "tools/call",
            new { name = "get_issue", arguments = new { id = bIssue.ToString() } }));
        Assert.True(isError);
        Assert.Contains("not found", text);
    }

    [DbFact]
    public async Task A_token_whose_owner_left_the_company_is_rejected()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var token = await SeedTokenAsync(t);
        await t.ExecAsync("update members set left_at = now() where tenant_id = @tid and github_login = @login",
            new { tid = t.Id, login = t.ViewerLogin });
        Assert.Equal(HttpStatusCode.Unauthorized, (await RpcAsync(Client(token), "initialize")).StatusCode);
    }

    [DbFact]
    public async Task Notifications_get_202_and_unknown_methods_get_a_json_rpc_error()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var c = Client(await SeedTokenAsync(t));

        var note = await c.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", method = "notifications/initialized" });
        Assert.Equal(HttpStatusCode.Accepted, note.StatusCode);

        var unknown = await c.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 7, method = "no/such/method" });
        unknown.EnsureSuccessStatusCode();
        var body = await unknown.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(-32601, body.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(7, body.GetProperty("id").GetInt32());
    }

    [DbFact]
    public async Task A_result_over_the_size_cap_is_refused()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var token = await SeedTokenAsync(t);
        var tiny = _factory.WithWebHostBuilder(b => b.UseSetting("Mcp:MaxResponseBytes", "10"));

        var r = await RpcAsync(Client(token, tiny), "tools/call", new { name = "get_overview", arguments = new { } });
        var (isError, _, text) = await ToolAsync(r);
        Assert.True(isError);
        Assert.Contains("result_too_large", text);
    }

    [DbFact]
    public async Task List_meeting_notes_is_an_error_while_meetings_are_off()
    {
        await using var t = await TestTenant.CreateAsync(_factory);
        await t.AddNoteAsync("mcp-note");
        var c = Client(await SeedTokenAsync(t));
        async Task<(bool IsError, JsonElement Data, string Text)> CallAsync() =>
            await ToolAsync(await RpcAsync(c, "tools/call", new { name = "list_meeting_notes", arguments = new { } }));

        await t.ExecAsync("update tenant_settings set meetings_enabled = false where tenant_id = @tid", new { tid = t.Id });
        var (offError, _, offText) = await CallAsync();
        var (_, search, _) = await ToolAsync(await RpcAsync(c, "tools/call", new { name = "search", arguments = new { query = "mcp-note" } }));

        Assert.True(offError);
        Assert.Contains("meeting notes are turned off", offText);
        Assert.Equal(0, search.GetProperty("meetingNotes").GetArrayLength());

        await t.ExecAsync("update tenant_settings set meetings_enabled = true where tenant_id = @tid", new { tid = t.Id });
        var (onError, data, onText) = await CallAsync();

        Assert.False(onError, onText);
        Assert.Contains(data.EnumerateArray(), e => e.GetProperty("title").GetString() == "mcp-note");
    }
}
