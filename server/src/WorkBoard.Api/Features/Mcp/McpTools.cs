using System.Text.Json;
using System.Text.Json.Serialization;
using WorkBoard.Api.Features.Issues;
using WorkBoard.Api.Features.MeetingNotes;
using WorkBoard.Api.Features.Overview;
using WorkBoard.Api.Features.Search;
using WorkBoard.Api.Features.Sprints;
using WorkBoard.Api.Infrastructure.Data;
using WorkBoard.Api.Infrastructure.GitHub;

namespace WorkBoard.Api.Features.Mcp;

internal sealed record McpTool(string Name, string Description, object InputSchema)
{
    [JsonIgnore]
    public required Func<TenantSession, JsonElement, GitHubAppOptions, Task<object?>> RunAsync { get; init; }
}

// Read tools exposed over MCP. Descriptions are static strings and never carry board content, so external text
// cannot reach the model through a tool description.
internal static class McpTools
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 200;
    private const int BriefingLimit = 10;
    private const int MaxBriefingLimit = 50;
    private const int MaxBriefingDays = 90;
    private const int DefaultAiNotes = 5;
    private const int MaxAiNotes = 20;
    private const int AiNoteChars = 500;

    public static readonly McpTool[] All =
    [
        new("list_issues",
            "List board issues, newest activity first. Optional filters: status (comma list of todo,in_progress,in_review,done,cancelled), person (a GitHub login), label, repository (a repository name, owner/name or UUID), project (a project name or UUID), stale (true for issues with no recent activity), doneWithinDays, limit.",
            Schema(new
            {
                status = Str("Comma list of statuses: todo, in_progress, in_review, done, cancelled."),
                person = Str("A GitHub login to filter assignees by."),
                label = Str("A label name to filter by."),
                repository = Str("Only issues of this repository: its name, owner/name or UUID (see list_repositories)."),
                project = Str("Only issues of this project: its name or UUID."),
                stale = Bool("Only issues with no recent activity."),
                doneWithinDays = Int("How many days back a done issue still counts (default 14)."),
                limit = Int("Maximum issues to return (1-200, default 50)."),
            }))
        {
            RunAsync = async (s, a, _) =>
            {
                var person = Get.Str(a, "person");
                var label = Get.Str(a, "label");
                var doneWithinDays = Get.Int(a, "doneWithinDays") ?? 14;
                if (doneWithinDays is < 0 or > 365)
                    throw new ToolException("doneWithinDays must be between 0 and 365");
                var repositoryId = await ResolveRepositoryAsync(s, Get.Str(a, "repository"));
                var projectId = await ResolveProjectAsync(s, Get.Str(a, "project"));
                var filter = new IssueFilter(
                    ProjectId: projectId,
                    People: person is null ? null : [person],
                    DoneWithinDays: doneWithinDays,
                    Statuses: Split(Get.Str(a, "status")),
                    Stale: Get.Bool(a, "stale"),
                    Labels: label is null ? null : [label],
                    RepositoryId: repositoryId);
                return await Limited(IssueQueries.ListAsync(s, filter), Get.Int(a, "limit"));
            },
        },
        new("get_issue",
            "Full detail of one issue by its UUID: fields, assignees, linked PRs, sub-issues, comments, meetings and the newest AI notes (aiNotes, shortened; aiNoteCount is the total).",
            Schema(new
            {
                id = Str("The issue UUID (from list_issues)."),
                aiNotes = Int("How many of the newest AI notes to include, 0-20 (default 5). Each note text is cut at 500 characters (bodyTruncated)."),
            }))
        {
            RunAsync = async (s, a, gh) =>
            {
                var id = Get.Guid(a, "id") ?? throw new ToolException("id (a UUID) is required");
                var notes = Get.Int(a, "aiNotes") ?? DefaultAiNotes;
                if (notes is < 0 or > MaxAiNotes)
                    throw new ToolException($"aiNotes must be between 0 and {MaxAiNotes}");
                var detail = await IssueDetailQueries.GetAsync(s, id, gh) ?? throw new ToolException("issue not found");
                return detail with { AiNotes = detail.AiNotes.Take(notes).Select(ShortenNote).ToList() };
            },
        },
        new("search",
            "Search issues, comments and meeting notes by text (minimum 2 characters). Meeting notes are left out when they are off for the company.",
            Schema(new { query = Str("The text to search for (at least 2 characters).") }))
        {
            RunAsync = async (s, a, _) =>
            {
                var q = (Get.Str(a, "query") ?? "").Trim();
                if (q.Length < SearchEndpoints.MinSearchLength)
                    throw new ToolException("query must be at least 2 characters");
                return await SearchEndpoints.SearchAsync(s, q);
            },
        },
        new("get_overview",
            "The company's board overview: counts, what needs attention, people workload, projects and the current sprint.",
            Schema(new { }))
        {
            RunAsync = async (s, _, _) => await OverviewQueries.BuildAsync(s),
        },
        new("get_briefing",
            "What to look at now, in one call: pull requests waiting for review, issues that became stale since a point in time, open issues without an assignee created since then, counts of what changed since then (closed, reopened, status changes, comments, merged pull requests) and totals. Optional: since (ISO 8601 time, default 24 hours ago, at most 90 days back), limit (items per group, 1-50, default 10).",
            Schema(new
            {
                since = Str("Start of the period, ISO 8601 (for example 2026-01-31T09:00:00Z). Default: 24 hours ago."),
                limit = Int("Maximum items per group (1-50, default 10)."),
            }))
        {
            RunAsync = async (s, a, _) =>
            {
                var now = DateTime.UtcNow;
                var since = now - TimeSpan.FromHours(24);
                if (Get.Str(a, "since") is { } raw)
                {
                    if (!DateTimeOffset.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
                        throw new ToolException("since must be an ISO 8601 time, for example 2026-01-31T09:00:00Z");
                    since = parsed.UtcDateTime;
                }
                if (since > now)
                    throw new ToolException("since must not be in the future");
                if (since < now - TimeSpan.FromDays(MaxBriefingDays))
                    throw new ToolException($"since must be within the last {MaxBriefingDays} days");
                return await BriefingQueries.BuildAsync(s, since, Math.Clamp(Get.Int(a, "limit") ?? BriefingLimit, 1, MaxBriefingLimit));
            },
        },
        new("list_sprints",
            "Sprints grouped as active, planned and recently closed. Empty when sprints are off for the company.",
            Schema(new { }))
        {
            RunAsync = async (s, _, _) => await SprintQueries.ListAsync(s),
        },
        new("list_meeting_notes",
            "Meeting notes, newest first, with their project and how many action items each has. Optional projectId filter. An error when meeting notes are off for the company.",
            Schema(new { projectId = Str("Only notes of this project UUID.") }))
        {
            RunAsync = async (s, a, _) =>
            {
                if (!await MeetingNotesEndpoints.EnabledAsync(s))
                    throw new ToolException("meeting notes are turned off for this company");
                var projectId = Get.Guid(a, "projectId");
                return await s.QueryAsync<NoteSummary>("""
                    select n.id, n.title, n.held_at as HeldAt, p.name as ProjectName,
                           (select count(*) from meeting_action_items ai where ai.note_id = n.id)::int as ActionItemCount
                      from meeting_notes n
                      left join projects p on p.id = n.project_id
                     where @projectId::uuid is null or n.project_id = @projectId::uuid
                     order by n.held_at desc, n.id
                     limit 100
                    """, new { projectId });
            },
        },
        new("list_repositories",
            "The company's synced GitHub repositories.",
            Schema(new { }))
        {
            RunAsync = async (s, _, _) =>
                await s.QueryAsync<RepoRow>("select id, name from repositories where sync_enabled and not archived order by name"),
        },
    ];

    public static readonly object[] List = All.Select(t => (object)new { name = t.Name, description = t.Description, inputSchema = t.InputSchema }).ToArray();

    public static McpTool? Find(string name) => Array.Find(All, t => t.Name == name);

    // A UUID, a name or (repositories) owner/name; a name matches case-insensitively among the repositories the board shows.
    private static async Task<Guid?> ResolveRepositoryAsync(TenantSession s, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        value = value.Trim();
        var rows = await s.QueryAsync<RepoRow>(
            """
            select id, name from repositories
             where sync_enabled and not archived
               and (id::text = lower(@value) or lower(name) = lower(@value) or lower(full_name) = lower(@value))
             order by name, id
            """, new { value });
        return rows.Count switch
        {
            0 => throw new ToolException($"repository not found: {value} (see list_repositories)"),
            1 => rows[0].Id,
            _ => throw new ToolException($"repository name is ambiguous: {value}; use owner/name or the UUID"),
        };
    }

    private static async Task<Guid?> ResolveProjectAsync(TenantSession s, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        value = value.Trim();
        var rows = await s.QueryAsync<RepoRow>(
            """
            select id, name from projects
             where id::text = lower(@value) or lower(name) = lower(@value)
             order by name, id
            """, new { value });
        return rows.Count switch
        {
            0 => throw new ToolException($"project not found: {value}"),
            1 => rows[0].Id,
            _ => throw new ToolException($"project name is ambiguous: {value}; use the UUID"),
        };
    }

    // The answer is capped in bytes, so an issue with many long AI notes must not crowd the rest out.
    private static AiNoteDto ShortenNote(AiNoteDto n)
    {
        if (n.Body.Length <= AiNoteChars)
            return n;
        var cut = AiNoteChars;
        if (char.IsHighSurrogate(n.Body[cut - 1]))
            cut--;
        return n with { Body = n.Body[..cut], BodyTruncated = true };
    }

    private static async Task<object?> Limited(Task<List<BoardIssue>> task, int? limit) =>
        (await task).Take(Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit)).ToList();

    private static IReadOnlyList<string>? Split(string? csv) =>
        string.IsNullOrWhiteSpace(csv)
            ? null
            : csv.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } parts
                ? parts
                : null;

    private static object Schema(object properties) => new { type = "object", properties, additionalProperties = false };
    private static object Str(string description) => new { type = "string", description };
    private static object Int(string description) => new { type = "integer", description };
    private static object Bool(string description) => new { type = "boolean", description };

    private sealed record NoteSummary(Guid Id, string Title, DateTime HeldAt, string? ProjectName, int ActionItemCount);
    private sealed record RepoRow(Guid Id, string Name);
}

internal static class Get
{
    public static string? Str(JsonElement a, string key) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static int? Int(JsonElement a, string key) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    public static bool Bool(JsonElement a, string key) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;

    public static Guid? Guid(JsonElement a, string key) =>
        Str(a, key) is { } s && System.Guid.TryParse(s, out var g) ? g : null;
}

internal static class JsonRpc
{
    public static IResult Ok(JsonElement? id, object result) =>
        Results.Json(new { jsonrpc = "2.0", id = Box(id), result }, JsonSerializerOptions.Web);

    public static IResult Error(JsonElement? id, int code, string message) =>
        Results.Json(new { jsonrpc = "2.0", id = Box(id), error = new { code, message } }, JsonSerializerOptions.Web);

    // A JsonElement serialises as its own value; a missing id becomes null.
    private static object? Box(JsonElement? id) => id;
}

internal static class ToolContent
{
    public static object Text(string text) => new { content = new[] { new { type = "text", text } }, isError = false };
    public static object Error(string message) => new { content = new[] { new { type = "text", text = message } }, isError = true };
}
