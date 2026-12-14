using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using WorkBoard.Api.Infrastructure.GitHub;
using WorkBoard.Api.Infrastructure.Sync;
using WorkBoard.Api.Tests.Fakes;

namespace WorkBoard.Api.Tests;

public class McpWriteToolsTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory = factory;

    private HttpClient Client(string token)
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private sealed class FakeWriter : IGitHubWriter
    {
        public int Calls;
        public string? Actor;
        public List<string> Labels = [];
        private int _number = 100;

        public Task<SourceIssue> CreateIssueAsync(GitHubRepoRef repo, string actorLogin, string title, string? body,
            IReadOnlyList<string> labels, IReadOnlyList<string> assignees, CancellationToken ct, string? marker = null)
        {
            Interlocked.Increment(ref Calls);
            Actor = actorLogin;
            Labels = [.. labels];
            var n = Interlocked.Increment(ref _number);
            return Task.FromResult(new SourceIssue(TestTenant.NextId(), "node" + n, n, title, body, null, "open", null,
                new SourceUser(9, "app[bot]", null, null), DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow,
                $"https://x/{repo.Name}/{n}", null,
                labels.Select(l => new SourceLabel(null, null, l, "ededed", null)).ToList(), [], null, null));
        }

        public Task<SourceIssue?> FindCreatedIssueAsync(GitHubRepoRef repo, string marker, DateTimeOffset since, CancellationToken ct) => Task.FromResult<SourceIssue?>(null);
        public Task<SourceIssue> SetAssigneesAsync(GitHubRepoRef repo, int number, IReadOnlyList<string> assignees, CancellationToken ct) => throw new NotSupportedException();
        public Task<SourceComment> AddCommentAsync(GitHubRepoRef repo, string actorLogin, int number, string body, CancellationToken ct, string? marker = null) => throw new NotSupportedException();
        public Task<SourceComment?> FindCreatedCommentAsync(GitHubRepoRef repo, int number, string marker, DateTimeOffset since, CancellationToken ct) => throw new NotSupportedException();
        public Task<SourceIssue> CloseIssueAsync(GitHubRepoRef repo, int number, IssueCloseReason reason, CancellationToken ct) => throw new NotSupportedException();
        public Task<SourceIssue> ReopenIssueAsync(GitHubRepoRef repo, int number, CancellationToken ct) => throw new NotSupportedException();
    }

    private HttpClient Client(string token, FakeWriter writer)
    {
        var c = _factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
        {
            s.RemoveAll<IGitHubWriter>();
            s.AddSingleton<IGitHubWriter>(writer);
        })).CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static async Task<Guid> ConnectedRepoAsync(TestTenant t, string name = "api")
    {
        await t.ExecAsync("update github_connections set installation_id = @i where id = @id and installation_id is null",
            new { i = TestTenant.NextId(), id = t.ConnectionId });
        var repo = await t.AddRepoAsync(name);
        await t.ExecAsync("update repositories set full_name = @fullName where id = @repo", new { fullName = $"org-{t.Suffix}/{name}", repo });
        return repo;
    }

    private static async Task<(string Token, Guid Id)> SeedTokenAsync(TestTenant t, string scope)
    {
        var token = "wbm_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var mid = await t.ScalarAsync<Guid>(
            "select id from members where tenant_id = @tid and github_login = @login", new { tid = t.Id, login = t.ViewerLogin });
        var id = await t.ScalarAsync<Guid>("""
            insert into mcp_clients (tenant_id, owner_member_id, name, token_hash, token_prefix, scope, expires_at)
            values (@tid, @mid, 'test', @hash, @prefix, @scope, now() + interval '30 days')
            returning id
            """, new { tid = t.Id, mid, hash = SHA256.HashData(Encoding.ASCII.GetBytes(token)), prefix = token[..12], scope });
        return (token, id);
    }

    private static Task<HttpResponseMessage> RpcAsync(HttpClient c, string method, object? pars = null)
    {
        object body = pars is null ? new { jsonrpc = "2.0", id = 1, method } : new { jsonrpc = "2.0", id = 1, method, @params = pars };
        return c.PostAsJsonAsync("/mcp", body);
    }

    private static async Task<JsonElement> ResultAsync(HttpResponseMessage r)
    {
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result");
    }

    private static async Task<List<string>> ToolNamesAsync(HttpClient c) =>
        (await ResultAsync(await RpcAsync(c, "tools/list"))).GetProperty("tools").EnumerateArray()
            .Select(e => e.GetProperty("name").GetString()!).ToList();

    private static Task<HttpResponseMessage> CallAsync(HttpClient c, string name, object args) =>
        RpcAsync(c, "tools/call", new { name, arguments = args });

    [DbFact]
    public async Task A_read_token_cannot_see_or_run_write_tools()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var (token, _) = await SeedTokenAsync(t, "read");
        var c = Client(token);

        var names = await ToolNamesAsync(c);
        Assert.DoesNotContain("change_card", names);
        Assert.DoesNotContain("add_comment", names);
        Assert.DoesNotContain("create_issue", names);

        // Calling one is "Unknown tool" (a JSON-RPC error), never executed.
        var body = await (await CallAsync(c, "change_card", new { id = Guid.NewGuid(), status = "in_progress" })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(-32602, body.GetProperty("error").GetProperty("code").GetInt32());

        // create_issue is not run either: no GitHub call, no issue row.
        var writer = new FakeWriter();
        var readOnly = Client(token, writer);
        var repo = await ConnectedRepoAsync(t);
        var create = await (await CallAsync(readOnly, "create_issue", new { repositoryId = repo.ToString(), title = "nope" })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(-32602, create.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(0, writer.Calls);
        Assert.Equal(0, await t.ScalarAsync<int>("select count(*)::int from issues where tenant_id = @tid", new { tid = t.Id }));
    }

    [DbFact]
    public async Task A_write_token_lists_the_write_tools()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var (token, _) = await SeedTokenAsync(t, "write");
        var names = await ToolNamesAsync(Client(token));
        Assert.Contains("change_card", names);
        Assert.Contains("add_comment", names);
        Assert.Contains("create_issue", names);
        Assert.Contains("list_issues", names); // read tools are still there
    }

    [DbFact]
    public async Task Change_card_moves_the_card_and_records_the_mcp_client()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var issue = await t.AddIssueAsync(await t.AddRepoAsync("repo"));
        var (token, clientId) = await SeedTokenAsync(t, "write");

        var result = await ResultAsync(await CallAsync(Client(token), "change_card", new { id = issue.ToString(), status = "in_progress" }));
        Assert.False(result.GetProperty("isError").GetBoolean());

        Assert.Equal("in_progress", await t.ScalarAsync<string?>("select status_override from board_fields where issue_id = @i", new { i = issue }));
        // The audit row names the owner as member and this MCP client as the tool that did it.
        Assert.Equal(clientId, await t.ScalarAsync<Guid?>(
            "select mcp_client_id from audit_log where action = 'issue.board_update' and target_id = @i", new { i = issue }));
    }

    [DbFact]
    public async Task A_write_token_cannot_change_another_companys_card()
    {
        var a = await TestTenant.CreateAsync(_factory);
        var b = await TestTenant.CreateAsync(_factory);
        var bIssue = await b.AddIssueAsync(await b.AddRepoAsync("b-repo"));
        var (token, _) = await SeedTokenAsync(a, "write");

        // Company A's token sees nothing of company B, so the issue is not found and nothing changes.
        var result = await ResultAsync(await CallAsync(Client(token), "change_card", new { id = bIssue.ToString(), status = "in_progress" }));
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Equal(0, await b.ScalarAsync<int>("select count(*) from board_fields where issue_id = @i", new { i = bIssue }));
    }

    [DbFact]
    public async Task Change_card_rejects_a_bad_value_or_no_field()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var issue = await t.AddIssueAsync(await t.AddRepoAsync("repo"));
        var (token, _) = await SeedTokenAsync(t, "write");
        var c = Client(token);

        var bad = await ResultAsync(await CallAsync(c, "change_card", new { id = issue.ToString(), status = "flying" }));
        Assert.True(bad.GetProperty("isError").GetBoolean());

        var empty = await ResultAsync(await CallAsync(c, "change_card", new { id = issue.ToString() }));
        Assert.True(empty.GetProperty("isError").GetBoolean());

        // Closing an issue (done/cancelled) is out of scope for AI tools.
        var closing = await ResultAsync(await CallAsync(c, "change_card", new { id = issue.ToString(), status = "done" }));
        Assert.True(closing.GetProperty("isError").GetBoolean());
        Assert.Equal(0, await t.ScalarAsync<int>("select count(*) from board_fields where issue_id = @i", new { i = issue }));
    }

    [DbFact]
    public async Task Create_issue_creates_once_per_key_and_records_the_mcp_client()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var repo = await ConnectedRepoAsync(t);
        await t.ExecAsync("insert into labels (tenant_id, repository_id, github_label_id, name) values (@tid, @repo, @gid, 'Bug')",
            new { tid = t.Id, repo, gid = TestTenant.NextId() });
        var (token, clientId) = await SeedTokenAsync(t, "write");
        var writer = new FakeWriter();
        var c = Client(token, writer);
        var args = new { repositoryId = repo.ToString(), title = "From MCP", body = "details", labels = new[] { "bug" }, priority = "high", idempotencyKey = "k1" };

        var first = await ResultAsync(await CallAsync(c, "create_issue", args));
        var second = await ResultAsync(await CallAsync(c, "create_issue", args));

        Assert.False(first.GetProperty("isError").GetBoolean());
        var created = JsonSerializer.Deserialize<JsonElement>(first.GetProperty("content")[0].GetProperty("text").GetString()!);
        Assert.Equal("From MCP", created.GetProperty("title").GetString());
        var replay = JsonSerializer.Deserialize<JsonElement>(second.GetProperty("content")[0].GetProperty("text").GetString()!);
        Assert.Equal(created.GetProperty("id").GetGuid(), replay.GetProperty("id").GetGuid());
        Assert.Equal(1, writer.Calls);
        Assert.Equal(["Bug"], writer.Labels);
        Assert.Equal(t.ViewerLogin, writer.Actor);

        var id = created.GetProperty("id").GetGuid();
        Assert.Equal("high", await t.ScalarAsync<string?>("select priority from board_fields where issue_id = @id", new { id }));
        Assert.Equal(clientId, await t.ScalarAsync<Guid?>(
            "select mcp_client_id from audit_log where action = 'issue.create' and target_id = @id", new { id }));
    }

    [DbFact]
    public async Task Create_issue_rejects_bad_input_without_calling_github()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var repo = await ConnectedRepoAsync(t);
        var (token, _) = await SeedTokenAsync(t, "write");
        var writer = new FakeWriter();
        var c = Client(token, writer);

        foreach (var args in new object[]
        {
            new { repositoryId = repo.ToString() },
            new { repositoryId = repo.ToString(), title = "x", status = "done" },
            new { repositoryId = repo.ToString(), title = "x", labels = new[] { "missing" } },
            new { repositoryId = Guid.NewGuid().ToString(), title = "x" },
        })
        {
            var result = await ResultAsync(await CallAsync(c, "create_issue", args));
            Assert.True(result.GetProperty("isError").GetBoolean());
        }
        Assert.Equal(0, writer.Calls);
    }

    private static async Task<(bool IsError, JsonElement Data, string Text)> ToolAsync(HttpResponseMessage r)
    {
        var result = await ResultAsync(r);
        var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        var isError = result.GetProperty("isError").GetBoolean();
        return (isError, isError ? default : JsonDocument.Parse(text).RootElement, text);
    }

    [DbFact]
    public async Task A_read_token_cannot_run_add_note()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var issue = await t.AddIssueAsync(await t.AddRepoAsync("repo"));
        var (token, _) = await SeedTokenAsync(t, "read");
        var c = Client(token);

        Assert.DoesNotContain("add_note", await ToolNamesAsync(c));
        var body = await (await CallAsync(c, "add_note", new { notes = new[] { new { issueId = issue, kind = "note", body = "x" } } }))
            .Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(-32602, body.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(0, await t.ScalarAsync<int>("select count(*)::int from ai_notes where tenant_id = @tid", new { tid = t.Id }));
    }

    [DbFact]
    public async Task A_write_token_saves_notes_and_the_issue_detail_and_get_issue_show_them()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var issue = await t.AddIssueAsync(await t.AddRepoAsync("repo"));
        var (token, clientId) = await SeedTokenAsync(t, "write");
        var c = Client(token);
        Assert.Contains("add_note", await ToolNamesAsync(c));

        var (isError, data, text) = await ToolAsync(await CallAsync(c, "add_note", new
        {
            notes = new object[]
            {
                new { issueId = issue, kind = "note", body = "looks like a duplicate of the login bug" },
                new { issueId = issue, kind = "classify", label = "bug", reason = "crash on save" },
            },
        }));

        Assert.False(isError, text);
        Assert.Equal(2, data.GetProperty("saved").GetInt32());
        Assert.False(data.GetProperty("dryRun").GetBoolean());
        var rows = await t.QueryAsync("select kind, body, extra::text as extra, mcp_client_id from ai_notes where tenant_id = @tid order by kind", new { tid = t.Id });
        Assert.Equal(["classify", "note"], rows.Select(r => (string)r.kind).ToArray());
        Assert.All(rows, r => Assert.Equal(clientId, (Guid)r.mcp_client_id));
        Assert.Contains("\"label\"", (string)rows[0].extra);
        Assert.Equal(2, await t.ScalarAsync<int>(
            "select count(*)::int from audit_log where tenant_id = @tid and action = 'ai_note.create' and mcp_client_id = @clientId",
            new { tid = t.Id, clientId }));

        var detail = await t.GetAsync($"/api/issues/{issue}");
        var notes = detail.GetProperty("aiNotes").EnumerateArray().ToDictionary(n => n.GetProperty("kind").GetString()!);
        Assert.Equal("looks like a duplicate of the login bug", notes["note"].GetProperty("body").GetString());
        Assert.Equal("bug", notes["classify"].GetProperty("label").GetString());
        Assert.Equal("crash on save", notes["classify"].GetProperty("body").GetString());
        Assert.Equal("test", notes["note"].GetProperty("clientName").GetString());
        Assert.Equal(t.ViewerLogin, notes["note"].GetProperty("createdBy").GetProperty("githubLogin").GetString());

        var (_, viaMcp, _) = await ToolAsync(await CallAsync(c, "get_issue", new { id = issue }));
        Assert.Equal(2, viaMcp.GetProperty("data").GetProperty("aiNotes").GetArrayLength());
    }

    [DbFact]
    public async Task Add_note_rejects_more_than_20_notes_and_saves_none()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var issue = await t.AddIssueAsync(await t.AddRepoAsync("repo"));
        var (token, _) = await SeedTokenAsync(t, "write");
        var c = Client(token);

        object Notes(int n) => new { notes = Enumerable.Range(0, n).Select(i => new { issueId = issue, kind = "note", body = $"n{i}" }).ToArray() };
        var (over, _, text) = await ToolAsync(await CallAsync(c, "add_note", Notes(21)));
        var (exact, _, exactText) = await ToolAsync(await CallAsync(c, "add_note", Notes(20)));

        Assert.True(over);
        Assert.Contains("at most 20", text);
        Assert.False(exact, exactText);
        Assert.Equal(20, await t.ScalarAsync<int>("select count(*)::int from ai_notes where tenant_id = @tid", new { tid = t.Id }));
    }

    [DbFact]
    public async Task Add_note_dry_run_validates_and_saves_nothing()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var issue = await t.AddIssueAsync(await t.AddRepoAsync("repo"));
        var (token, _) = await SeedTokenAsync(t, "write");
        var c = Client(token);

        var (isError, data, text) = await ToolAsync(await CallAsync(c, "add_note", new
        {
            dryRun = true,
            notes = new[] { new { issueId = issue, kind = "classify", label = "bug" } },
        }));
        var (badError, _, badText) = await ToolAsync(await CallAsync(c, "add_note", new
        {
            dryRun = true,
            notes = new[] { new { issueId = issue, kind = "classify" } },
        }));

        Assert.False(isError, text);
        var result = data;
        Assert.True(result.GetProperty("dryRun").GetBoolean());
        Assert.Equal(1, result.GetProperty("valid").GetInt32());
        Assert.Equal(0, result.GetProperty("saved").GetInt32());
        Assert.True(badError);
        Assert.Contains("label is required", badText);
        Assert.Equal(0, await t.ScalarAsync<int>("select count(*)::int from ai_notes where tenant_id = @tid", new { tid = t.Id }));
    }

    [DbFact]
    public async Task Add_note_rejects_an_issue_of_another_company_and_an_unknown_kind()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var other = await TestTenant.CreateAsync(_factory);
        var mine = await t.AddIssueAsync(await t.AddRepoAsync("repo"));
        var theirs = await other.AddIssueAsync(await other.AddRepoAsync("repo"));
        var (token, _) = await SeedTokenAsync(t, "write");
        var c = Client(token);

        var (foreign, _, foreignText) = await ToolAsync(await CallAsync(c, "add_note", new
        {
            notes = new[] { new { issueId = mine, kind = "note", body = "ok" }, new { issueId = theirs, kind = "note", body = "no" } },
        }));
        var (dry, _, _) = await ToolAsync(await CallAsync(c, "add_note", new
        {
            dryRun = true, notes = new[] { new { issueId = theirs, kind = "note", body = "no" } },
        }));
        var (kind, _, kindText) = await ToolAsync(await CallAsync(c, "add_note", new
        {
            notes = new[] { new { issueId = mine, kind = "suggest", body = "x" } },
        }));

        Assert.True(foreign);
        Assert.Contains("issue not found", foreignText);
        Assert.True(dry);
        Assert.True(kind);
        Assert.Contains("kind must be one of", kindText);
        Assert.Equal(0, await t.ScalarAsync<int>("select count(*)::int from ai_notes where tenant_id = @tid", new { tid = t.Id }));
        Assert.Equal(0, await other.ScalarAsync<int>("select count(*)::int from ai_notes where tenant_id = @tid", new { tid = other.Id }));
    }

    [DbFact]
    public async Task Get_issue_shortens_ai_notes_so_many_long_notes_do_not_exceed_the_result_size()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var issue = await t.AddIssueAsync(await t.AddRepoAsync("repo"));
        var (token, clientId) = await SeedTokenAsync(t, "read");
        var long4000 = new string('가', 4000);
        for (var i = 0; i < 30; i++)
            await t.ExecAsync(
                "insert into ai_notes (tenant_id, issue_id, kind, body, mcp_client_id, created_at) values (@tid, @issue, 'note', @body, @clientId, now() - make_interval(mins => @i))",
                new { tid = t.Id, issue, body = long4000, clientId, i });
        var c = Client(token);

        var (isError, data, text) = await ToolAsync(await CallAsync(c, "get_issue", new { id = issue }));

        Assert.False(isError, text);
        var detail = data.GetProperty("data");
        Assert.Equal(30, detail.GetProperty("aiNoteCount").GetInt32());
        var notes = detail.GetProperty("aiNotes").EnumerateArray().ToList();
        Assert.Equal(5, notes.Count);
        Assert.All(notes, n =>
        {
            Assert.Equal(500, n.GetProperty("body").GetString()!.Length);
            Assert.True(n.GetProperty("bodyTruncated").GetBoolean());
        });

        var (_, none, _) = await ToolAsync(await CallAsync(c, "get_issue", new { id = issue, aiNotes = 0 }));
        Assert.Equal(0, none.GetProperty("data").GetProperty("aiNotes").GetArrayLength());
        var (tooMany, _, _) = await ToolAsync(await CallAsync(c, "get_issue", new { id = issue, aiNotes = 21 }));
        Assert.True(tooMany);

        // The screen still gets the newest 50 in full.
        var rest = await t.GetAsync($"/api/issues/{issue}");
        Assert.Equal(30, rest.GetProperty("aiNotes").GetArrayLength());
        Assert.Equal(4000, rest.GetProperty("aiNotes")[0].GetProperty("body").GetString()!.Length);
        Assert.False(rest.GetProperty("aiNotes")[0].GetProperty("bodyTruncated").GetBoolean());
    }
}
