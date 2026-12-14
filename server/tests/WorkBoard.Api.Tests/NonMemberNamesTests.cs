using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using WorkBoard.Api.Tests.Fakes;

namespace WorkBoard.Api.Tests;

public class NonMemberNamesTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private static async Task<long> AddGithubUserAsync(TestTenant t, string login, string? name = null)
    {
        var id = TestTenant.NextId();
        await t.ExecAsync(
            "insert into github_users (tenant_id, github_user_id, login, name, avatar_url) values (@tid, @id, @login, @name, @avatar)",
            new { tid = t.Id, id, login, name, avatar = $"https://avatars.example/{login}" });
        return id;
    }

    [DbFact]
    public async Task Overview_shows_the_login_of_a_non_member_assignee()
    {
        await using var t = await TestTenant.CreateAsync(factory);
        var repo = await t.AddRepoAsync("r");
        var outsider = await AddGithubUserAsync(t, "outside-dev", "Outside Dev");
        await t.AddIssueAsync(repo, idle: TimeSpan.FromDays(10), assignee: outsider);

        var stale = (await t.OverviewAsync()).GetProperty("attention").GetProperty("stale");

        var assignee = stale[0].GetProperty("issue").GetProperty("assignees")[0];
        Assert.Equal("outside-dev", assignee.GetProperty("githubLogin").GetString());
        Assert.Equal("Outside Dev", assignee.GetProperty("displayName").GetString());
        Assert.Equal("https://avatars.example/outside-dev", assignee.GetProperty("avatarUrl").GetString());
    }

    [DbFact]
    public async Task A_member_keeps_the_member_values_over_the_cached_github_user()
    {
        await using var t = await TestTenant.CreateAsync(factory);
        var repo = await t.AddRepoAsync("r");
        var (login, userId) = await t.AddMemberAsync("mia");
        await t.ExecAsync(
            "update github_users set login = 'stale-login', name = 'Stale Name' where tenant_id = @tid and github_user_id = @id",
            new { tid = t.Id, id = userId });
        await t.AddIssueAsync(repo, idle: TimeSpan.FromDays(10), assignee: userId);

        var stale = (await t.OverviewAsync()).GetProperty("attention").GetProperty("stale");

        var assignee = stale[0].GetProperty("issue").GetProperty("assignees")[0];
        Assert.Equal(login, assignee.GetProperty("githubLogin").GetString());
        Assert.Equal("mia", assignee.GetProperty("displayName").GetString());
    }

    [DbFact]
    public async Task Overview_shows_the_login_of_a_non_member_pull_request_author_and_activity_actors()
    {
        await using var t = await TestTenant.CreateAsync(factory);
        var repo = await t.AddRepoAsync("r");
        var outsider = await AddGithubUserAsync(t, "outside-author", "Outside Author");
        var issue = await t.AddIssueAsync(repo);
        await t.AddPullRequestAsync(repo, issue, author: outsider);
        await t.ExecAsync("""
            insert into comments (tenant_id, issue_id, github_comment_id, author_github_id, body, github_created_at, github_updated_at)
            values (@tid, @issue, @cid, @author, 'hi', now() - interval '1 minute', now())
            """, new { tid = t.Id, issue, cid = TestTenant.NextId(), author = outsider });

        var overview = await t.OverviewAsync();

        var review = overview.GetProperty("attention").GetProperty("reviewWaiting")[0].GetProperty("pullRequest");
        Assert.Equal("outside-author", review.GetProperty("authorGithubLogin").GetString());
        var actors = overview.GetProperty("activity").EnumerateArray()
            .Select(a => a.GetProperty("actor"))
            .Where(a => a.ValueKind == JsonValueKind.Object)
            .ToList();
        Assert.Equal(2, actors.Count);
        Assert.All(actors, a =>
        {
            Assert.Equal("outside-author", a.GetProperty("githubLogin").GetString());
            Assert.Equal("Outside Author", a.GetProperty("displayName").GetString());
        });
    }

    [DbFact]
    public async Task Issue_list_shows_a_non_member_assignee_by_login()
    {
        await using var t = await TestTenant.CreateAsync(factory);
        var repo = await t.AddRepoAsync("r");
        var outsider = await AddGithubUserAsync(t, "outside-assignee", "Outside Assignee");
        await t.AddIssueAsync(repo, assignee: outsider);

        var list = await t.GetAsync("/api/issues");

        Assert.Equal("outside-assignee", list[0].GetProperty("assignees")[0].GetProperty("githubLogin").GetString());
    }

    [DbFact]
    public async Task Person_filter_matches_a_non_member_login_ignoring_case_on_the_board_and_the_backlog()
    {
        await using var t = await TestTenant.CreateAsync(factory);
        var repo = await t.AddRepoAsync("r");
        var outsider = await AddGithubUserAsync(t, "Outside-Filter");
        var (_, memberId) = await t.AddMemberAsync("mia");
        await t.AddIssueAsync(repo, title: "theirs", assignee: outsider);
        await t.AddIssueAsync(repo, title: "other", assignee: memberId);

        var board = await t.GetAsync("/api/issues?person=outside-filter,nobody");
        var backlog = await t.GetAsync("/api/backlog?person=OUTSIDE-FILTER");

        Assert.Equal(["theirs"], board.EnumerateArray().Select(i => i.GetProperty("title").GetString()).ToArray());
        Assert.Equal(["theirs"], backlog.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()).ToArray());
    }

    [DbFact]
    public async Task Person_filter_still_matches_a_member_who_left()
    {
        await using var t = await TestTenant.CreateAsync(factory);
        var repo = await t.AddRepoAsync("r");
        var (login, userId) = await t.AddMemberAsync("gone");
        await t.AddIssueAsync(repo, title: "theirs", assignee: userId);
        await t.ExecAsync("update members set left_at = now() where tenant_id = @tid and github_login = @login", new { tid = t.Id, login });

        var board = await t.GetAsync($"/api/issues?person={login}");

        Assert.Equal(["theirs"], board.EnumerateArray().Select(i => i.GetProperty("title").GetString()).ToArray());
    }

    [DbFact]
    public async Task Person_filter_matches_both_the_member_login_and_the_renamed_github_login()
    {
        await using var t = await TestTenant.CreateAsync(factory);
        var repo = await t.AddRepoAsync("r");
        var (oldLogin, userId) = await t.AddMemberAsync("renamed");
        await t.ExecAsync(
            "update github_users set login = 'brand-new-login' where tenant_id = @tid and github_user_id = @userId",
            new { tid = t.Id, userId });
        await t.AddIssueAsync(repo, title: "theirs", assignee: userId);

        var byOld = await t.GetAsync($"/api/issues?person={oldLogin}");
        var byNew = await t.GetAsync("/api/issues?person=brand-new-login");
        var backlogOld = await t.GetAsync($"/api/backlog?person={oldLogin}");

        Assert.Equal(["theirs"], byOld.EnumerateArray().Select(i => i.GetProperty("title").GetString()).ToArray());
        Assert.Equal(["theirs"], byNew.EnumerateArray().Select(i => i.GetProperty("title").GetString()).ToArray());
        Assert.Equal(["theirs"], backlogOld.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()).ToArray());
    }
}
