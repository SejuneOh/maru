using System.Text;
using System.Text.Json;
using WorkBoard.Api.Features.Issues;
using WorkBoard.Api.Infrastructure.Identity;
using WorkBoard.Api.Infrastructure.Writes;

namespace WorkBoard.Api.Features.Mcp;

// MCP write tools, visible and runnable only with a write-scope token. They reuse the same write services as the REST
// endpoints (so GitHub, the mirror, idempotency and the audit row all work the same), acting as the token's owner.
// Reversible-but-not-easily actions only: change a card's status/priority/size, add a comment, create an issue. No delete or close.
internal static class McpWriteTools
{
    public static readonly HashSet<string> Names = ["change_card", "add_comment", "create_issue", "add_note"];

    // MCP may move a card only among open statuses; done and cancelled close the issue on GitHub, which #82 keeps out.
    private static readonly string[] OpenStatuses = ["todo", "in_progress", "in_review"];

    public static readonly object[] List =
    [
        new
        {
            name = "change_card",
            description = "Change one issue card's board fields: status (todo, in_progress, in_review), priority (urgent, high, normal, low) and size (S, M, L). Give the issue UUID and at least one field. Closing an issue (done or cancelled) is not available to AI tools.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    id = new { type = "string", description = "The issue UUID." },
                    status = new { type = "string", description = "todo, in_progress or in_review." },
                    priority = new { type = "string", description = "urgent, high, normal or low." },
                    size = new { type = "string", description = "S, M or L." },
                },
                required = new[] { "id" },
            },
        },
        new
        {
            name = "add_comment",
            description = "Add a comment to an issue. It is posted to GitHub under the app with the token owner's name.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    issueId = new { type = "string", description = "The issue UUID." },
                    body = new { type = "string", description = "The comment text." },
                },
                required = new[] { "issueId", "body" },
            },
        },
        new
        {
            name = "create_issue",
            description = "Create a new issue in a repository. It is created on GitHub under the app with the token owner's name. Give the repository UUID and a title. Labels must already exist in the repository. The issue cannot be created as done or cancelled.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    repositoryId = new { type = "string", description = "The repository UUID (see list_repositories)." },
                    title = new { type = "string", description = "The issue title, at most 256 characters." },
                    body = new { type = "string", description = "The issue body (optional)." },
                    labels = new { type = "array", items = new { type = "string" }, description = "Existing label names (optional)." },
                    assigneeGithubUserIds = new { type = "array", items = new { type = "number" }, description = "GitHub user ids of board members (optional)." },
                    status = new { type = "string", description = "todo, in_progress or in_review (optional)." },
                    priority = new { type = "string", description = "urgent, high, normal or low (optional)." },
                    size = new { type = "string", description = "S, M or L (optional)." },
                },
                required = new[] { "repositoryId", "title" },
            },
        },
        new
        {
            name = "add_note",
            description = "Leave AI notes on issues. They are stored in Maru only (nothing is written to GitHub) and shown with the issue. Give notes: up to 20 entries, each {issueId, kind}. kind 'note' needs body (at most 4000 characters). kind 'classify' needs label (at most 64 characters, for example a type or area) and may have reason (at most 4000 characters). With dryRun true the entries are only validated and nothing is saved. Either every entry is saved or none.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    notes = new
                    {
                        type = "array",
                        maxItems = 20,
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                issueId = new { type = "string", description = "The issue UUID." },
                                kind = new { type = "string", description = "note or classify." },
                                body = new { type = "string", description = "The note text (kind note)." },
                                label = new { type = "string", description = "The classification (kind classify)." },
                                reason = new { type = "string", description = "Why (kind classify, optional)." },
                            },
                            required = new[] { "issueId", "kind" },
                        },
                    },
                    dryRun = new { type = "boolean", description = "Validate only; save nothing." },
                },
                required = new[] { "notes" },
            },
        },
    ];

    public static async Task<IdempotentResponse> RunAsync(
        string name, JsonElement args, IServiceProvider services, AuthedClient client, CancellationToken ct)
    {
        // Act as the token's owner for this request: the write services read identity from CurrentUser, and the audit
        // row records this MCP client id alongside the owner as member.
        var user = services.GetRequiredService<CurrentUser>();
        user.Set(new DevIdentity(client.Member, client.TenantId, client.TenantName), client.Id);

        return name switch
        {
            "change_card" => await ChangeCardAsync(args, services, client, ct),
            "add_comment" => await AddCommentAsync(args, services, client, ct),
            "create_issue" => await CreateIssueAsync(args, services, client, ct),
            "add_note" => await AddNoteAsync(args, services, client, ct),
            _ => throw new ToolException("unknown write tool"),
        };
    }

    private static async Task<IdempotentResponse> ChangeCardAsync(
        JsonElement args, IServiceProvider services, AuthedClient client, CancellationToken ct)
    {
        var issueId = Get.Guid(args, "id") ?? throw new ToolException("id (a UUID) is required");
        var status = Choice(args, "status", OpenStatuses);
        var priority = Choice(args, "priority", BoardPatch.Priorities);
        var size = Choice(args, "size", BoardPatch.Sizes);
        if (status is null && priority is null && size is null)
            throw new ToolException("give at least one of status, priority or size");

        var patch = new BoardPatch(status is not null, status, priority is not null, priority, size is not null, size, false, null);
        var (key, hash) = Idem(client, "change_card", args);
        return await services.GetRequiredService<BoardFieldWrites>().ChangeAsync(issueId, patch, key, hash, ct);
    }

    private static async Task<IdempotentResponse> AddCommentAsync(
        JsonElement args, IServiceProvider services, AuthedClient client, CancellationToken ct)
    {
        var issueId = Get.Guid(args, "issueId") ?? throw new ToolException("issueId (a UUID) is required");
        var body = Get.Str(args, "body")?.Trim();
        if (string.IsNullOrEmpty(body))
            throw new ToolException("body is required");
        if (body.Length > CommentWrites.BodyMaxLength)
            throw new ToolException($"body must be at most {CommentWrites.BodyMaxLength} characters");
        var (key, hash) = Idem(client, "add_comment", args);
        return await services.GetRequiredService<CommentWrites>().AddAsync(issueId, body, key, hash, ct);
    }

    private static async Task<IdempotentResponse> CreateIssueAsync(
        JsonElement args, IServiceProvider services, AuthedClient client, CancellationToken ct)
    {
        var request = new CreateIssueRequest(
            Get.Guid(args, "repositoryId"), Get.Str(args, "title"), Get.Str(args, "body"),
            Strings(args, "labels"), Numbers(args, "assigneeGithubUserIds"),
            Choice(args, "status", OpenStatuses), Choice(args, "priority", BoardPatch.Priorities), Choice(args, "size", BoardPatch.Sizes));
        if (NewIssueEndpoints.Validate(request) is not { } valid)
            throw new ToolException("repositoryId (a UUID) and title are required; check the title, body, label and assignee limits");
        var (title, labels, assigneeIds) = valid;

        var creation = services.GetRequiredService<IssueCreation>();
        var target = await services.GetRequiredService<IGitHubWriteTargets>().ResolveAsync(request.RepositoryId!.Value, ct)
            ?? throw new ToolException("repository not found");
        if (target.Archived)
            throw new ToolException(IssueCreation.RepositoryArchived);
        var assignees = await creation.ResolveAssigneesAsync(assigneeIds, ct)
            ?? throw new ToolException("assigneeGithubUserIds must all be active board members");
        var (stored, unknown) = await creation.ResolveLabelsAsync(target.RepositoryId, labels, ct);
        if (unknown.Count > 0)
            throw new ToolException($"unknown labels: {string.Join(", ", unknown)}");

        var (key, hash) = Idem(client, "create_issue", args);
        var body = string.IsNullOrWhiteSpace(request.Body) ? null : request.Body;
        return await creation.CreateAsync(
            new NewIssue(target, title, body, stored, assignees, request.Status, request.Priority, request.Size),
            key, hash, services.GetRequiredService<ILogger<IssueCreation>>(), ct);
    }

    private static async Task<IdempotentResponse> AddNoteAsync(
        JsonElement args, IServiceProvider services, AuthedClient client, CancellationToken ct)
    {
        var notes = AiNoteWrites.Parse(args);
        var writes = services.GetRequiredService<AiNoteWrites>();
        if (Get.Bool(args, "dryRun"))
            return await writes.DryRunAsync(notes, ct);
        var (key, hash) = Idem(client, "add_note", args);
        return await writes.AddAsync(notes, key, hash, ct);
    }

    private static string[]? Strings(JsonElement args, string key) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : throw new ToolException($"{key} must be strings")).ToArray()
            : null;

    private static long[]? Numbers(JsonElement args, string key) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var n) ? n : throw new ToolException($"{key} must be numbers")).ToArray()
            : null;

    // A value from a fixed set, or a ToolException when it is not. Absent is null (the field is left unchanged).
    private static string? Choice(JsonElement args, string key, string[] allowed)
    {
        var value = Get.Str(args, key);
        if (value is null)
            return null;
        if (!allowed.Contains(value))
            throw new ToolException($"{key} must be one of: {string.Join(", ", allowed)}");
        return value;
    }

    // The write services dedupe on an Idempotency-Key. A tool may pass its own; otherwise each call is a new one.
    // The hash binds the key to this owner, tool and arguments, matching how the REST endpoints bind it.
    private static (string Key, string Hash) Idem(AuthedClient client, string tool, JsonElement args)
    {
        var key = Get.Str(args, "idempotencyKey") ?? Guid.NewGuid().ToString("N");
        var body = args.ValueKind == JsonValueKind.Object ? args.GetRawText() : "{}";
        var hash = Idempotency.HashRequest(client.OwnerMemberId, "MCP", "/mcp/" + tool, Encoding.UTF8.GetBytes(body));
        return (key, hash);
    }
}
