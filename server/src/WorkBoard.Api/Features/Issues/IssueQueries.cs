using WorkBoard.Api.Features.Projects;
using WorkBoard.Api.Infrastructure.Data;

namespace WorkBoard.Api.Features.Issues;

public sealed record IssueFilter(
    Guid? ProjectId,
    IReadOnlyList<string>? People,
    int DoneWithinDays,
    IReadOnlyList<string>? Statuses = null,
    bool Stale = false,
    Guid? SprintId = null,
    bool AllClosed = false,
    bool DoneThisWeek = false,
    IReadOnlyList<string>? Labels = null,
    Guid? RepositoryId = null);

public sealed record BacklogFilter(Guid? ProjectId, string? Person, IReadOnlyList<string>? Statuses, int Page, int PageSize);

public static class IssueQueries
{
    // Unfinished issues that belong to no sprint.
    private const string BacklogWhere = """
        i.state = 'open' and st.status not in ('done', 'cancelled') and bf.sprint_id is null
        and (@statuses::text[] is null or st.status = any(@statuses::text[]))
        and (@projectId::uuid is null or exists (
               select 1 from project_repositories pr
                where pr.repository_id = i.repository_id and pr.project_id = @projectId::uuid))
        and (@assignee::text is null or exists (
               select 1 from issue_assignees ia
                where ia.issue_id = i.id and (
                      exists (select 1 from github_users gu
                               where gu.tenant_id = ia.tenant_id and gu.github_user_id = ia.github_user_id
                                 and lower(gu.login) = lower(@assignee::text))
                   or exists (select 1 from members am
                               where am.tenant_id = ia.tenant_id and am.github_user_id = ia.github_user_id
                                 and lower(am.github_login) = lower(@assignee::text)))))
        """;

    public static async Task<Sprints.BacklogPage> BacklogAsync(TenantSession s, BacklogFilter filter)
    {
        var param = new
        {
            filter.ProjectId,
            assignee = filter.Person,
            statuses = filter.Statuses?.ToArray(),
            limit = filter.PageSize,
            offset = (filter.Page - 1) * filter.PageSize,
        };
        var total = await s.QuerySingleOrDefaultAsync<int>($"""
            select count(*)::int
              from issues i
              join issue_status st on st.issue_id = i.id
              left join board_fields bf on bf.issue_id = i.id
             where {BacklogWhere}
            """, param);
        var items = await FetchAsync(s, BacklogWhere, param, "limit @limit offset @offset");
        return new Sprints.BacklogPage(items, total, filter.Page, filter.PageSize);
    }

    public static async Task<List<BoardIssue>> ListAsync(TenantSession s, IssueFilter filter)
    {
        var issues = await FetchAsync(s, $$"""
            (i.state = 'open' or @allClosed or @doneThisWeek or i.closed_at >= now() - make_interval(days => @doneWithinDays))
            and (not @doneThisWeek or (st.status = 'done' and i.closed_at >= {{Overview.OverviewQueries.WeekStartSql}}))
            and (@statuses::text[] is null or st.status = any(@statuses::text[]))
            and (not @stale or (i.state = 'open'
                   and i.github_updated_at < now() - make_interval(days => @staleDays)))
            and (@sprintId::uuid is null or bf.sprint_id = @sprintId::uuid)
            and (@projectId::uuid is null or exists (
                   select 1 from project_repositories pr
                    where pr.repository_id = i.repository_id and pr.project_id = @projectId::uuid))
            and (@assignees::text[] is null or exists (
                   select 1 from issue_assignees ia
                    where ia.issue_id = i.id and (
                          exists (select 1 from github_users gu
                                   where gu.tenant_id = ia.tenant_id and gu.github_user_id = ia.github_user_id
                                     and lower(gu.login) = any(@assignees::text[]))
                       or exists (select 1 from members am
                                   where am.tenant_id = ia.tenant_id and am.github_user_id = ia.github_user_id
                                     and lower(am.github_login) = any(@assignees::text[])))))
            and (@labels::text[] is null or exists (
                   select 1 from issue_labels il
                     join labels l on l.id = il.label_id
                    where il.issue_id = i.id and l.name = any(@labels::text[])))
            and (@repositoryId::uuid is null or i.repository_id = @repositoryId::uuid)
            """, new
        {
            filter.ProjectId,
            assignees = filter.People?.Select(p => p.ToLowerInvariant()).ToArray(),
            filter.DoneWithinDays,
            allClosed = filter.AllClosed,
            doneThisWeek = filter.DoneThisWeek,
            statuses = filter.Statuses?.ToArray(),
            stale = filter.Stale,
            staleDays = Overview.OverviewQueries.StaleDays,
            filter.SprintId,
            labels = filter.Labels?.ToArray(),
            filter.RepositoryId,
        });
        return issues;
    }

    public static async Task<BoardIssue?> GetAsync(TenantSession s, Guid id) =>
        (await FetchAsync(s, "i.id = @id", new { id })).SingleOrDefault();

    private static async Task<List<BoardIssue>> FetchAsync(TenantSession s, string where, object param, string tail = "")
    {
        var rows = await s.QueryAsync<IssueRow>($"""
            select i.id, i.repository_id, r.name as repository_name, i.number, i.title, i.issue_type, i.state,
                   st.status, st.category,
                   (select count(*) from issue_pull_requests ipr
                      join pull_requests p on p.id = ipr.pull_request_id
                     where ipr.issue_id = i.id and p.state = 'open')::int as open_pull_request_count,
                   (select count(*) from comments c where c.issue_id = i.id)::int as comment_count,
                   i.parent_issue_id, bf.sprint_id, sp.name as sprint_name, bf.size, bf.priority,
                   i.github_updated_at as updated_at, bf.updated_at as board_updated_at, i.closed_at, i.html_url,
                   i.milestone_id, ms.title as milestone_title, ms.due_on as milestone_due_on,
                   cf.from_sprint_id as carried_from_id, cf.from_sprint_name as carried_from_name
              from issues i
              join repositories r on r.id = i.repository_id
              join issue_status st on st.issue_id = i.id
              left join board_fields bf on bf.issue_id = i.id
              left join sprints sp on sp.id = bf.sprint_id
              left join milestones ms on ms.id = i.milestone_id
              left join lateral (
                    -- The latest carry-over, not undone, that brought the issue into the sprint it is in now,
                    -- with no sprint move by hand since (moving away and back again clears it).
                    select co.from_sprint_id, fs.name as from_sprint_name
                      from sprint_carry_over_issues ci
                      join sprint_carry_overs co on co.id = ci.carry_over_id
                      join sprints fs on fs.id = co.from_sprint_id
                     where ci.tenant_id = i.tenant_id and ci.issue_id = i.id
                       and co.to_sprint_id = bf.sprint_id and co.undone_at is null
                       and not exists (
                             select 1 from issue_events e
                              where e.tenant_id = i.tenant_id and e.issue_id = i.id
                                and e.kind in ('sprint_added', 'sprint_removed')
                                and (case when co.event_seq is null then e.at > co.created_at else e.seq > co.event_seq end))
                     order by co.event_seq desc nulls last, co.created_at desc
                     limit 1) cf on true
             where {where}
             order by i.github_updated_at desc, i.id
             {tail}
            """, param);
        if (rows.Count == 0)
            return [];

        var ids = rows.Select(r => r.Id).ToArray();
        var assignees = (await s.QueryAsync<AssigneeRow>("""
            select ia.issue_id, ia.github_user_id,
                   coalesce(m.github_login, gu.login) as github_login,
                   coalesce(m.display_name, gu.name) as display_name,
                   coalesce(m.avatar_url, gu.avatar_url) as avatar_url
              from issue_assignees ia
              left join members m on m.github_user_id = ia.github_user_id
              left join github_users gu on gu.tenant_id = ia.tenant_id and gu.github_user_id = ia.github_user_id
             where ia.issue_id = any(@ids)
             order by ia.github_user_id
            """, new { ids })).ToLookup(a => a.IssueId);
        var projects = (await s.QueryAsync<IssueProjectRow>("""
            select i.id as issue_id, pr.project_id
              from issues i
              join project_repositories pr on pr.repository_id = i.repository_id
             where i.id = any(@ids)
             order by pr.project_id
            """, new { ids })).ToLookup(p => p.IssueId, p => p.ProjectId);

        var labels = (await s.QueryAsync<LabelRow>("""
            select il.issue_id, l.id, l.name, l.color
              from issue_labels il
              join labels l on l.id = il.label_id
             where il.issue_id = any(@ids)
             order by l.name, l.id
            """, new { ids })).ToLookup(l => l.IssueId);

        return rows.Select(r => new BoardIssue(
            r.Id,
            new RepositoryRef(r.RepositoryId, r.RepositoryName),
            projects[r.Id].ToList(),
            r.Number,
            r.Title,
            r.IssueType,
            r.State,
            r.Status,
            r.Category,
            assignees[r.Id]
                .Select(a => new AssigneeDto(a.GithubUserId, a.GithubLogin ?? "unknown", a.DisplayName, a.AvatarUrl))
                .ToList(),
            r.OpenPullRequestCount,
            r.CommentCount,
            r.ParentIssueId,
            r.SprintId is { } sprintId ? new SprintRef(sprintId, r.SprintName ?? "") : null,
            r.Size,
            r.Priority,
            r.UpdatedAt,
            r.BoardUpdatedAt,
            r.ClosedAt,
            r.HtmlUrl,
            labels[r.Id].Select(l => new LabelDto(l.Id, l.Name, l.Color)).ToList(),
            r.MilestoneId is { } milestoneId ? new MilestoneRef(milestoneId, r.MilestoneTitle ?? "", r.MilestoneDueOn) : null,
            r.CarriedFromId is { } carriedFromId ? new SprintRef(carriedFromId, r.CarriedFromName ?? "") : null)).ToList();
    }

    private sealed class IssueRow
    {
        public Guid Id { get; set; }
        public Guid RepositoryId { get; set; }
        public string RepositoryName { get; set; } = "";
        public int Number { get; set; }
        public string Title { get; set; } = "";
        public string? IssueType { get; set; }
        public string State { get; set; } = "";
        public string Status { get; set; } = "";
        public string Category { get; set; } = "";
        public int OpenPullRequestCount { get; set; }
        public int CommentCount { get; set; }
        public Guid? ParentIssueId { get; set; }
        public Guid? SprintId { get; set; }
        public string? SprintName { get; set; }
        public string? Size { get; set; }
        public string? Priority { get; set; }
        public DateTime UpdatedAt { get; set; }
        public DateTime? BoardUpdatedAt { get; set; }
        public DateTime? ClosedAt { get; set; }
        public string? HtmlUrl { get; set; }
        public Guid? MilestoneId { get; set; }
        public string? MilestoneTitle { get; set; }
        public DateTime? MilestoneDueOn { get; set; }
        public Guid? CarriedFromId { get; set; }
        public string? CarriedFromName { get; set; }
    }

    private sealed class LabelRow
    {
        public Guid IssueId { get; set; }
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public string? Color { get; set; }
    }

    private sealed class AssigneeRow
    {
        public Guid IssueId { get; set; }
        public long GithubUserId { get; set; }
        public string? GithubLogin { get; set; }
        public string? DisplayName { get; set; }
        public string? AvatarUrl { get; set; }
    }

    private sealed class IssueProjectRow
    {
        public Guid IssueId { get; set; }
        public Guid ProjectId { get; set; }
    }
}
