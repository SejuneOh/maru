using Microsoft.AspNetCore.Mvc.Testing;
using WorkBoard.Api.Tests.Fakes;

namespace WorkBoard.Api.Tests;

public class ArchivedRepositoryTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private static Task ArchiveAsync(TestTenant t, Guid repo) =>
        t.ExecAsync("update repositories set archived = true where id = @repo", new { repo });

    [DbFact]
    public async Task Overview_and_issue_list_leave_out_an_archived_repository()
    {
        await using var t = await TestTenant.CreateAsync(factory);
        var live = await t.AddRepoAsync("live");
        var old = await t.AddRepoAsync("old");
        var liveIssue = await t.AddIssueAsync(live, title: "live-issue");
        var oldIssue = await t.AddIssueAsync(old, title: "old-issue");
        var oldStale = await t.AddIssueAsync(old, idle: TimeSpan.FromDays(60), title: "old-stale");
        var oldReview = await t.AddIssueAsync(old, title: "old-review");
        await t.AddPullRequestAsync(old, oldReview, review: true);
        await t.AddProjectAsync("p", live, old);
        await ArchiveAsync(t, old);

        var overview = await t.OverviewAsync();
        var list = await t.GetAsync("/api/issues");
        var search = await t.GetAsync("/api/search?q=old-issue");

        var text = overview.GetRawText();
        Assert.Contains(liveIssue.ToString(), text);
        foreach (var id in new[] { oldIssue, oldStale, oldReview })
        {
            Assert.DoesNotContain(id.ToString(), text);
            Assert.DoesNotContain(id.ToString(), list.GetRawText());
        }
        Assert.Equal(1, overview.GetProperty("counts").GetProperty("open").GetInt32());
        Assert.DoesNotContain(old.ToString(), search.GetRawText());
        Assert.Equal(1, list.GetArrayLength());

        var repos = overview.GetProperty("projects")[0].GetProperty("project").GetProperty("repositories");
        Assert.Equal(["live"], repos.EnumerateArray().Select(r => r.GetString()).ToArray());
        var repositories = await t.GetAsync("/api/repositories");
        Assert.Equal(["live"], repositories.EnumerateArray().Select(r => r.GetProperty("name").GetString()).ToArray());
    }

    [DbFact]
    public async Task Overview_counts_cover_the_same_repositories_as_the_attention_lists()
    {
        await using var t = await TestTenant.CreateAsync(factory);
        var live = await t.AddRepoAsync("live");
        var old = await t.AddRepoAsync("old");
        var off = await t.AddRepoAsync("off");
        await t.AddIssueAsync(live, idle: TimeSpan.FromDays(10), assignee: 0);
        await t.AddIssueAsync(old, idle: TimeSpan.FromDays(20), assignee: 0);
        await t.AddIssueAsync(off, idle: TimeSpan.FromDays(30), assignee: 0);
        await ArchiveAsync(t, old);
        await t.ExecAsync("update repositories set sync_enabled = false where id = @off", new { off });

        var overview = await t.OverviewAsync();

        var counts = overview.GetProperty("counts");
        Assert.Equal(1, counts.GetProperty("open").GetInt32());
        Assert.Equal(1, counts.GetProperty("stale").GetInt32());
        Assert.Equal(counts.GetProperty("stale").GetInt32(),
            overview.GetProperty("attention").GetProperty("totals").GetProperty("stale").GetInt32());
    }
}
