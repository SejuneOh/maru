using WorkBoard.Api.Infrastructure.Data;

namespace WorkBoard.Api.Features.Overview;

public sealed record BriefingChanges(int Closed, int Reopened, int StatusChanges, int Comments, int PullRequestsMerged);

public sealed record BriefingTotals(int ReviewWaiting, int Stale, int Unassigned);

public sealed record Briefing(
    DateTime Since, DateTime GeneratedAt,
    IReadOnlyList<ReviewWaitingItem> ReviewWaiting,
    IReadOnlyList<StaleItem> NewlyStale,
    IReadOnlyList<OverviewIssueRef> Unassigned,
    BriefingChanges Changes,
    BriefingTotals Totals);

// What changed since a point in time, on the same repositories and attention groups as the overview.
public static class BriefingQueries
{
    public static async Task<Briefing> BuildAsync(TenantSession s, DateTime since, int limit)
    {
        var review = await OverviewQueries.ReviewRowsAsync(s);
        var unassignedAll = await OverviewQueries.UnassignedRowsAsync(s);
        var staleAll = await OverviewQueries.StaleRowsAsync(s);

        // An issue counts once, in the first group it belongs to (the overview's order, without urgent).
        var seen = new HashSet<Guid>();
        var reviewRows = review.Where(r => seen.Add(r.IssueId)).ToList();
        var unassignedRows = unassignedAll.Where(r => seen.Add(r.IssueId)).ToList();
        var staleRows = staleAll.Where(r => seen.Add(r.IssueId)).ToList();

        // An issue turned stale when its last update reached the stale age, so it is new if that moment is after since.
        var staleAge = TimeSpan.FromDays(OverviewQueries.StaleDays);
        var newlyStale = staleRows.Where(r => r.UpdatedAt + staleAge >= since).Take(limit).ToList();
        var newlyUnassigned = unassignedRows.Where(r => r.CreatedAt >= since).Take(limit).ToList();

        var shown = reviewRows.Take(limit).Select(r => r.IssueId)
            .Concat(newlyStale.Select(r => r.IssueId))
            .Concat(newlyUnassigned.Select(r => r.IssueId))
            .ToArray();
        var refs = await OverviewQueries.LoadRefsAsync(s, shown);

        var changes = await s.QuerySingleOrDefaultAsync<ChangesRow>("""
            select (select count(*) from issue_events e
                      join issues i on i.id = e.issue_id
                      join repositories r on r.id = i.repository_id and r.sync_enabled and not r.archived
                     where e.kind = 'closed' and e.at >= @since)::int as closed,
                   (select count(*) from issue_events e
                      join issues i on i.id = e.issue_id
                      join repositories r on r.id = i.repository_id and r.sync_enabled and not r.archived
                     where e.kind = 'reopened' and e.at >= @since)::int as reopened,
                   (select count(*) from issue_events e
                      join issues i on i.id = e.issue_id
                      join repositories r on r.id = i.repository_id and r.sync_enabled and not r.archived
                     where e.kind in ('status_set', 'status_cleared') and e.at >= @since)::int as status_changes,
                   (select count(*) from comments c
                      join issues i on i.id = c.issue_id
                      join repositories r on r.id = i.repository_id and r.sync_enabled and not r.archived
                     where c.github_created_at >= @since)::int as comments,
                   (select count(*) from pull_requests p
                      join repositories r on r.id = p.repository_id and r.sync_enabled and not r.archived
                     where p.state = 'merged' and p.github_updated_at >= @since)::int as pull_requests_merged
            """, new { since });

        return new Briefing(
            since, DateTime.UtcNow,
            reviewRows.Take(limit).Where(r => refs.ContainsKey(r.IssueId))
                .Select(r => new ReviewWaitingItem(
                    refs[r.IssueId], new ReviewPullRequest(r.PrNumber, r.PrTitle, r.AuthorLogin, r.WaitingSince)))
                .ToList(),
            newlyStale.Where(r => refs.ContainsKey(r.IssueId)).Select(r => new StaleItem(refs[r.IssueId], r.IdleDays)).ToList(),
            newlyUnassigned.Where(r => refs.ContainsKey(r.IssueId)).Select(r => refs[r.IssueId]).ToList(),
            new BriefingChanges(changes!.Closed, changes.Reopened, changes.StatusChanges, changes.Comments, changes.PullRequestsMerged),
            new BriefingTotals(reviewRows.Count, staleRows.Count, unassignedRows.Count));
    }

    private sealed class ChangesRow
    {
        public int Closed { get; set; }
        public int Reopened { get; set; }
        public int StatusChanges { get; set; }
        public int Comments { get; set; }
        public int PullRequestsMerged { get; set; }
    }
}
