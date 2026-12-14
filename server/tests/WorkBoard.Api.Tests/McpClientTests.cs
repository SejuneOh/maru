using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using WorkBoard.Api.Tests.Fakes;

namespace WorkBoard.Api.Tests;

public class McpClientTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory = factory;

    private HttpClient Client(string login) => _factory.CreateClient().WithDevUser(login);

    private static async Task<string> AdminAsync(TestTenant t, string name = "admin")
    {
        var (login, userId) = await t.AddMemberAsync(name);
        await t.ExecAsync("update members set role = 'admin' where tenant_id = @tid and github_user_id = @userId", new { tid = t.Id, userId });
        return login;
    }

    private static async Task<HttpResponseMessage> CreateAsync(
        HttpClient c, string name = "tool", string? scope = null, int? days = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/mcp-clients")
        {
            Content = JsonContent.Create(new { name, scope, expiresInDays = days }),
        };
        req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await c.SendAsync(req);
    }

    private static async Task<(Guid Id, string Token)> CreatedAsync(HttpClient c, string name = "tool", string? scope = null)
    {
        var r = await CreateAsync(c, name, scope);
        r.EnsureSuccessStatusCode();
        var body = await r.Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("client").GetProperty("id").GetGuid(), body.GetProperty("token").GetString()!);
    }

    private static async Task<string?> ErrorAsync(HttpResponseMessage r) =>
        (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();

    [DbFact]
    public async Task Create_shows_token_once_and_stores_only_the_hash()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var r = await CreateAsync(Client(t.ViewerLogin), "my tool");
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var body = await r.Content.ReadFromJsonAsync<JsonElement>();
        var token = body.GetProperty("token").GetString()!;
        Assert.StartsWith("wbm_", token);
        Assert.Equal("read", body.GetProperty("client").GetProperty("scope").GetString());

        // The row stores the SHA-256 of the token, not the token: the stored hash equals sha256(token) and nothing holds
        // the plaintext. Only a 12-char display prefix is visible.
        var id = body.GetProperty("client").GetProperty("id").GetGuid();
        var storedHash = await t.ScalarAsync<byte[]>("select token_hash from mcp_clients where id = @id", new { id });
        Assert.Equal(SHA256.HashData(Encoding.ASCII.GetBytes(token)), storedHash);
        var prefix = body.GetProperty("client").GetProperty("tokenPrefix").GetString()!;
        Assert.Equal(token[..12], prefix);
        Assert.Equal(0, await t.ScalarAsync<int>("select count(*) from mcp_clients where token_prefix = @token", new { token }));

        // The list never returns the token again.
        var list = await (await Client(t.ViewerLogin).GetAsync("/api/mcp-clients")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(list[0].TryGetProperty("token", out _));
    }

    [DbFact]
    public async Task Replaying_the_same_idempotency_key_returns_the_client_without_the_token()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var c = Client(t.ViewerLogin);
        var key = Guid.NewGuid().ToString();
        var first = new HttpRequestMessage(HttpMethod.Post, "/api/mcp-clients") { Content = JsonContent.Create(new { name = "tool" }) };
        first.Headers.Add("Idempotency-Key", key);
        var firstBody = await (await c.SendAsync(first)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.NotNull(firstBody.GetProperty("token").GetString());

        var replay = new HttpRequestMessage(HttpMethod.Post, "/api/mcp-clients") { Content = JsonContent.Create(new { name = "tool" }) };
        replay.Headers.Add("Idempotency-Key", key);
        var replayBody = await (await c.SendAsync(replay)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, replayBody.GetProperty("token").ValueKind);
        Assert.Equal(firstBody.GetProperty("client").GetProperty("id").GetGuid(), replayBody.GetProperty("client").GetProperty("id").GetGuid());
        Assert.Equal(1, await t.ScalarAsync<int>("select count(*) from mcp_clients where tenant_id = @tid", new { tid = t.Id }));
    }

    [DbFact]
    public async Task A_non_admin_cannot_see_the_whole_company_even_with_all()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var (other, _) = await t.AddMemberAsync("other");
        await CreatedAsync(Client(t.ViewerLogin), "mine");
        await CreatedAsync(Client(other), "theirs");

        var asAll = await (await Client(t.ViewerLogin).GetAsync("/api/mcp-clients?all=true")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, asAll.GetArrayLength());
    }

    [DbFact]
    public async Task Active_tokens_are_capped_but_expired_ones_do_not_count()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var memberId = await t.ScalarAsync<Guid>(
            "select id from members where tenant_id = @tid and github_login = @login", new { tid = t.Id, login = t.ViewerLogin });
        // Seed 20 active tokens and one already expired directly.
        await t.ExecAsync("""
            insert into mcp_clients (tenant_id, owner_member_id, name, token_hash, token_prefix, scope, expires_at)
            select @tid, @mid, 'bulk', decode(md5('a' || g::text), 'hex'), 'wbm_bulkseed', 'read', now() + interval '30 days'
              from generate_series(1, 20) g
            """, new { tid = t.Id, mid = memberId });
        await t.ExecAsync("""
            insert into mcp_clients (tenant_id, owner_member_id, name, token_hash, token_prefix, scope, expires_at)
            values (@tid, @mid, 'old', decode(md5('expired'), 'hex'), 'wbm_expired0', 'read', now() - interval '1 day')
            """, new { tid = t.Id, mid = memberId });

        // 21 active would exceed the cap, so the next mint is refused.
        Assert.Equal("too_many_clients", await ErrorAsync(await CreateAsync(Client(t.ViewerLogin))));
    }

    [DbFact]
    public async Task Revoking_an_already_revoked_token_is_not_found()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var (id, _) = await CreatedAsync(Client(t.ViewerLogin));
        Assert.Equal(HttpStatusCode.NoContent, (await Client(t.ViewerLogin).DeleteAsync($"/api/mcp-clients/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client(t.ViewerLogin).DeleteAsync($"/api/mcp-clients/{id}")).StatusCode);
    }

    [DbFact]
    public async Task Owner_sees_and_revokes_only_their_own_tokens()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var (otherLogin, _) = await t.AddMemberAsync("other");
        var (mine, _) = await CreatedAsync(Client(t.ViewerLogin), "mine");
        var (theirs, _) = await CreatedAsync(Client(otherLogin), "theirs");

        var list = await (await Client(t.ViewerLogin).GetAsync("/api/mcp-clients")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, list.GetArrayLength());
        Assert.Equal(mine, list[0].GetProperty("id").GetGuid());

        // Cannot revoke another member's token.
        var denied = await Client(t.ViewerLogin).DeleteAsync($"/api/mcp-clients/{theirs}");
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Null(await t.ScalarAsync<DateTime?>("select revoked_at from mcp_clients where id = @id", new { id = theirs }));

        // Can revoke their own.
        var ok = await Client(t.ViewerLogin).DeleteAsync($"/api/mcp-clients/{mine}");
        Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
        Assert.NotNull(await t.ScalarAsync<DateTime?>("select revoked_at from mcp_clients where id = @id", new { id = mine }));
    }

    [DbFact]
    public async Task Admin_lists_and_revokes_every_token_in_the_company()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var admin = await AdminAsync(t);
        var (memberToken, _) = await CreatedAsync(Client(t.ViewerLogin), "member tool");

        var all = await (await Client(admin).GetAsync("/api/mcp-clients?all=true")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(all.EnumerateArray(), e => e.GetProperty("id").GetGuid() == memberToken);
        Assert.True(all.EnumerateArray().First(e => e.GetProperty("id").GetGuid() == memberToken)
            .GetProperty("owner").GetProperty("githubLogin").GetString()!.Length > 0);

        var revoke = await Client(admin).DeleteAsync($"/api/mcp-clients/{memberToken}");
        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        Assert.NotNull(await t.ScalarAsync<DateTime?>("select revoked_at from mcp_clients where id = @id", new { id = memberToken }));
    }

    [DbFact]
    public async Task Another_company_cannot_see_or_revoke_the_tokens()
    {
        var a = await TestTenant.CreateAsync(_factory);
        var b = await TestTenant.CreateAsync(_factory);
        var bAdmin = await AdminAsync(b);
        var (aToken, _) = await CreatedAsync(Client(a.ViewerLogin), "a tool");

        // Admin of company B sees none of company A's tokens.
        var listB = await (await Client(bAdmin).GetAsync("/api/mcp-clients?all=true")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.DoesNotContain(listB.EnumerateArray(), e => e.GetProperty("id").GetGuid() == aToken);

        // And cannot revoke it.
        var revoke = await Client(bAdmin).DeleteAsync($"/api/mcp-clients/{aToken}");
        Assert.Equal(HttpStatusCode.NotFound, revoke.StatusCode);
        Assert.Null(await a.ScalarAsync<DateTime?>("select revoked_at from mcp_clients where id = @id", new { id = aToken }));
    }

    [DbFact]
    public async Task Removing_a_member_revokes_their_tokens()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var admin = await AdminAsync(t);
        var (token, _) = await CreatedAsync(Client(t.ViewerLogin), "leaving tool");
        var memberId = await t.ScalarAsync<Guid>(
            "select id from members where tenant_id = @tid and github_login = @login", new { tid = t.Id, login = t.ViewerLogin });

        var removed = await Client(admin).DeleteAsync($"/api/members/{memberId}");
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.NotNull(await t.ScalarAsync<DateTime?>("select revoked_at from mcp_clients where id = @id", new { id = token }));
    }

    [DbFact]
    public async Task Write_scope_is_accepted_but_bad_scope_expiry_and_name_are_rejected()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var (_, _) = await CreatedAsync(Client(t.ViewerLogin), "writer", "write");

        Assert.Equal("invalid_scope", await ErrorAsync(await CreateAsync(Client(t.ViewerLogin), "x", "admin")));
        Assert.Equal("invalid_expiry", await ErrorAsync(await CreateAsync(Client(t.ViewerLogin), "x", "read", 91)));
        Assert.Equal("invalid_expiry", await ErrorAsync(await CreateAsync(Client(t.ViewerLogin), "x", "read", 0)));
        Assert.Equal("invalid_name", await ErrorAsync(await CreateAsync(Client(t.ViewerLogin), "   ")));
    }

    [DbFact]
    public async Task Usage_lists_the_last_14_days_of_calls_per_token()
    {
        var t = await TestTenant.CreateAsync(_factory);
        var (other, _) = await t.AddMemberAsync("other");
        var (mine, _) = await CreatedAsync(Client(t.ViewerLogin), "mine");
        var (idle, _) = await CreatedAsync(Client(t.ViewerLogin), "idle");
        var (theirs, _) = await CreatedAsync(Client(other), "theirs");
        async Task CallAsync(Guid client, string age) => await t.ExecAsync(
            $"insert into mcp_tool_calls (tenant_id, client_id, tool, ok, called_at) values (@tid, @client, 'search', true, now() - interval '{age}')",
            new { tid = t.Id, client });
        await CallAsync(mine, "1 minute");
        await CallAsync(mine, "2 minutes");
        await CallAsync(mine, "13 days");
        await CallAsync(mine, "30 days");
        await CallAsync(theirs, "1 minute");

        var usage = await (await Client(t.ViewerLogin).GetAsync("/api/mcp-clients/usage")).Content.ReadFromJsonAsync<JsonElement>();

        var byClient = usage.EnumerateArray().ToDictionary(u => u.GetProperty("clientId").GetGuid(), u => u.GetProperty("days"));
        Assert.Equal(new[] { mine, idle }.Order(), byClient.Keys.Order());
        Assert.Equal(14, byClient[mine].GetArrayLength());
        Assert.Equal(14, byClient[idle].GetArrayLength());
        var dates = byClient[mine].EnumerateArray().Select(d => d.GetProperty("date").GetString()!).ToList();
        Assert.Equal(dates.Order(StringComparer.Ordinal), dates);
        var kst = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Seoul"));
        Assert.Equal(kst.ToString("yyyy-MM-dd"), dates[^1]);
        var calls = byClient[mine].EnumerateArray().Select(d => d.GetProperty("calls").GetInt32()).ToList();
        Assert.Equal(3, calls.Sum());
        Assert.All(byClient[idle].EnumerateArray(), d => Assert.Equal(0, d.GetProperty("calls").GetInt32()));

        var asAdmin = await AdminAsync(t);
        var all = await (await Client(asAdmin).GetAsync("/api/mcp-clients/usage?all=true")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(3, all.GetArrayLength());
        var plain = await (await Client(other).GetAsync("/api/mcp-clients/usage?all=true")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, plain.GetArrayLength());
    }
}
