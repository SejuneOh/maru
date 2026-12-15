using System.Text.Json;
using WorkBoard.Api.Features.Tenants;
using WorkBoard.Api.Infrastructure.Data;
using WorkBoard.Api.Infrastructure.Identity;
using WorkBoard.Api.Infrastructure.Writes;

namespace WorkBoard.Api.Features.Me;

/// <summary>Null fields are left as they are.</summary>
public sealed record UpdateSettingsRequest(bool? MeetingsEnabled, bool? MilestonesEnabled, bool? PeopleEnabled);

// Screen toggles. Turning one off deletes no data and leaves the read APIs as they are. Milestones and people are only
// hidden in the web app; meeting notes also refuse writes (MeetingNoteWrites.MeetingsDisabled) and leave search and MCP.
public static class SettingsEndpoints
{
    private const int MaxBodyBytes = 4 * 1024;

    // Advanced fields are off and screen toggles on when a tenant has no settings row, matching the column defaults.
    public static async Task<TenantSettingsDto> ReadAsync(TenantSession s)
    {
        var row = await s.QuerySingleOrDefaultAsync<SettingsRow>("""
            select sprints_enabled, size_enabled, priority_enabled, meetings_enabled, milestones_enabled, people_enabled
              from tenant_settings
            """);
        return row is null
            ? new TenantSettingsDto(false, false, false, true, true, true)
            : new TenantSettingsDto(row.SprintsEnabled, row.SizeEnabled, row.PriorityEnabled,
                row.MeetingsEnabled, row.MilestonesEnabled, row.PeopleEnabled);
    }

    public static void MapSettings(this RouteGroupBuilder api) =>
        api.MapPatch("/settings", async (HttpContext http, ICurrentUser user, TenantDb db, IAuditLog audit, CancellationToken ct) =>
        {
            if (user.Identity.Member.Role != "admin")
                return ApiErrors.AdminOnlyResult();
            var bytes = await RequestBodies.ReadAsync(http, MaxBodyBytes, ct);
            if (bytes is null || !http.Request.HasJsonContentType())
                return ApiErrors.BadRequest();
            UpdateSettingsRequest? request;
            try
            {
                request = JsonSerializer.Deserialize<UpdateSettingsRequest>(bytes, JsonSerializerOptions.Web);
            }
            catch (JsonException)
            {
                return ApiErrors.BadRequest();
            }
            if (request is null || request is { MeetingsEnabled: null, MilestonesEnabled: null, PeopleEnabled: null })
                return ApiErrors.BadRequest();

            var key = http.Request.Headers[Idempotency.HeaderName].ToString();
            var hash = Idempotency.HashRequest(
                user.Identity.Member.Id, http.Request.Method, http.Request.Path + http.Request.QueryString, bytes);
            return await db.WriteAsync(s => Idempotency.RunAsync(s, user, key, hash, async () =>
            {
                var before = await ReadAsync(s);
                await s.ExecuteAsync("""
                    insert into tenant_settings (tenant_id, meetings_enabled, milestones_enabled, people_enabled)
                    values (@tid, coalesce(@meetings, true), coalesce(@milestones, true), coalesce(@people, true))
                    on conflict (tenant_id) do update set
                      meetings_enabled   = coalesce(@meetings, tenant_settings.meetings_enabled),
                      milestones_enabled = coalesce(@milestones, tenant_settings.milestones_enabled),
                      people_enabled     = coalesce(@people, tenant_settings.people_enabled)
                    """, new
                {
                    tid = user.Identity.TenantId,
                    meetings = request.MeetingsEnabled,
                    milestones = request.MilestonesEnabled,
                    people = request.PeopleEnabled,
                });
                var after = await ReadAsync(s);
                await audit.WriteAsync(s, "tenant_settings.update", "tenant_settings", user.Identity.TenantId, before, after);
                return new WriteResult(StatusCodes.Status200OK, after);
            }), ct);
        });

    private sealed class SettingsRow
    {
        public bool SprintsEnabled { get; set; }
        public bool SizeEnabled { get; set; }
        public bool PriorityEnabled { get; set; }
        public bool MeetingsEnabled { get; set; }
        public bool MilestonesEnabled { get; set; }
        public bool PeopleEnabled { get; set; }
    }
}
