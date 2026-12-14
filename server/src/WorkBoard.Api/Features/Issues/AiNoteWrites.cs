using System.Text.Json;
using WorkBoard.Api.Infrastructure.Data;
using WorkBoard.Api.Infrastructure.Identity;
using WorkBoard.Api.Infrastructure.Writes;

namespace WorkBoard.Api.Features.Issues;

public sealed record AiNoteInput(Guid IssueId, string Kind, string Body, string? Label);

public sealed record AiNoteResult(Guid? Id, Guid IssueId, string Kind, string Body, string? Label);

// 200 body of add_note. With dryRun nothing is stored: Saved is 0 and the notes have no id.
public sealed record AddNotesResult(bool DryRun, int Valid, int Saved, IReadOnlyList<AiNoteResult> Notes);

// Stores notes an AI tool leaves on issues. Maru only, so there is no GitHub call; all notes of one call are saved
// in one transaction or none are.
public sealed class AiNoteWrites(ICurrentUser user, TenantDb db, IAuditLog audit)
{
    public const int MaxPerCall = 20;
    public const int BodyMaxLength = 4000;
    public const int LabelMaxLength = 64;
    public static readonly string[] Kinds = ["note", "classify"];

    // Checks the shape of the arguments; a ToolException names the first bad entry.
    public static IReadOnlyList<AiNoteInput> Parse(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("notes", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new Mcp.ToolException("notes (an array of 1-20 entries) is required");
        var items = list.EnumerateArray().ToList();
        if (items.Count == 0)
            throw new Mcp.ToolException("notes must have at least one entry");
        if (items.Count > MaxPerCall)
            throw new Mcp.ToolException($"at most {MaxPerCall} notes per call, got {items.Count}");

        var result = new List<AiNoteInput>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var e = items[i];
            string Bad(string why) => $"notes[{i}]: {why}";
            if (e.ValueKind != JsonValueKind.Object)
                throw new Mcp.ToolException(Bad("must be an object"));
            var issueId = Mcp.Get.Guid(e, "issueId") ?? throw new Mcp.ToolException(Bad("issueId (a UUID) is required"));
            var kind = Mcp.Get.Str(e, "kind") ?? throw new Mcp.ToolException(Bad($"kind is required ({string.Join(" or ", Kinds)})"));
            if (!Kinds.Contains(kind))
                throw new Mcp.ToolException(Bad($"kind must be one of: {string.Join(", ", Kinds)}"));

            if (kind == "note")
            {
                var body = Mcp.Get.Str(e, "body")?.Trim();
                if (string.IsNullOrEmpty(body))
                    throw new Mcp.ToolException(Bad("body is required for a note"));
                if (body.Length > BodyMaxLength)
                    throw new Mcp.ToolException(Bad($"body must be at most {BodyMaxLength} characters"));
                result.Add(new AiNoteInput(issueId, kind, body, null));
            }
            else
            {
                var label = Mcp.Get.Str(e, "label")?.Trim();
                if (string.IsNullOrEmpty(label))
                    throw new Mcp.ToolException(Bad("label is required for a classification"));
                if (label.Length > LabelMaxLength)
                    throw new Mcp.ToolException(Bad($"label must be at most {LabelMaxLength} characters"));
                var reason = Mcp.Get.Str(e, "reason")?.Trim() ?? "";
                if (reason.Length > BodyMaxLength)
                    throw new Mcp.ToolException(Bad($"reason must be at most {BodyMaxLength} characters"));
                result.Add(new AiNoteInput(issueId, kind, reason, label));
            }
        }
        return result;
    }

    // Validation only: every issue must exist in this company and be visible on the board.
    public async Task<IdempotentResponse> DryRunAsync(IReadOnlyList<AiNoteInput> notes, CancellationToken ct)
    {
        await db.ReadAsync(async s =>
        {
            await CheckIssuesAsync(s, notes);
            return true;
        }, ct);
        return new IdempotentResponse(
            StatusCodes.Status200OK, JsonSerializer.Serialize(Result(true, notes, []), JsonSerializerOptions.Web), Replayed: false);
    }

    public Task<IdempotentResponse> AddAsync(IReadOnlyList<AiNoteInput> notes, string key, string requestHash, CancellationToken ct) =>
        db.WriteAsync(s => Idempotency.RunAsync(s, user, key, requestHash, async () =>
        {
            await CheckIssuesAsync(s, notes);
            var ids = new List<Guid>(notes.Count);
            foreach (var n in notes)
            {
                var id = await s.QuerySingleOrDefaultAsync<Guid>("""
                    insert into ai_notes (tenant_id, issue_id, kind, body, extra, mcp_client_id, member_id)
                    values (@tenantId, @issueId, @kind, @body, cast(@extra as jsonb), @clientId, @memberId)
                    returning id
                    """, new
                {
                    tenantId = user.Identity.TenantId, issueId = n.IssueId, kind = n.Kind, body = n.Body,
                    extra = n.Label is null ? null : JsonSerializer.Serialize(new { label = n.Label }),
                    clientId = user.McpClientId, memberId = user.Identity.Member.Id,
                });
                ids.Add(id);
                await audit.WriteAsync(s, "ai_note.create", "issue", n.IssueId, null, new { noteId = id, n.Kind, n.Label });
            }
            return new WriteResult(StatusCodes.Status200OK, Result(false, notes, ids));
        }), ct);

    private static async Task CheckIssuesAsync(TenantSession s, IReadOnlyList<AiNoteInput> notes)
    {
        var ids = notes.Select(n => n.IssueId).Distinct().ToArray();
        var found = await s.QueryAsync<Guid>("select issue_id from issue_status where issue_id = any(@ids)", new { ids });
        var missing = ids.Except(found).ToList();
        if (missing.Count > 0)
            throw new Mcp.ToolException($"issue not found: {string.Join(", ", missing)}");
    }

    private static AddNotesResult Result(bool dryRun, IReadOnlyList<AiNoteInput> notes, IReadOnlyList<Guid> ids) =>
        new(dryRun, notes.Count, ids.Count,
            notes.Select((n, i) => new AiNoteResult(i < ids.Count ? ids[i] : null, n.IssueId, n.Kind, n.Body, n.Label)).ToList());
}
