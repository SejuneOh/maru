using WorkBoard.Api.Features.Members;
using WorkBoard.Api.Infrastructure.Data;
using WorkBoard.Api.Infrastructure.Identity;

namespace WorkBoard.Api.Features.Me;

public sealed record TenantInfo(Guid Id, string Name);

public sealed record TenantSettingsDto(
    bool SprintsEnabled, bool SizeEnabled, bool PriorityEnabled, bool MeetingsEnabled, bool MilestonesEnabled, bool PeopleEnabled);

public sealed record MeResponse(Member Member, TenantInfo Tenant, TenantSettingsDto Settings);

public static class MeEndpoints
{
    public static void MapMe(this RouteGroupBuilder api) =>
        api.MapGet("/me", async (ICurrentUser user, TenantDb db, CancellationToken ct) =>
        {
            var identity = user.Identity;
            var settings = await db.ReadAsync(SettingsEndpoints.ReadAsync, ct);
            return new MeResponse(identity.Member, new TenantInfo(identity.TenantId, identity.TenantName), settings);
        });
}
