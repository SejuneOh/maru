using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using WorkBoard.Api.Tests.Fakes;

namespace WorkBoard.Api.Tests;

public class SettingsTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private async Task<(HttpStatusCode Status, JsonElement Body)> PatchAsync(string login, string json)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Patch, "/api/settings");
        request.Headers.Add("X-Dev-User", login);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text));
    }

    private static async Task<(TestTenant Tenant, string Admin)> SetupAsync(WebApplicationFactory<Program> factory)
    {
        var t = await TestTenant.CreateAsync(factory);
        var (admin, _) = await t.AddMemberAsync("boss");
        await t.ExecAsync("update members set role = 'admin' where tenant_id = @tid and github_login = @login",
            new { tid = t.Id, login = admin });
        return (t, admin);
    }

    [DbFact]
    public async Task Screen_toggles_are_on_by_default()
    {
        var (t, _) = await SetupAsync(factory);
        await using var _ = t;

        var settings = (await t.GetAsync("/api/me")).GetProperty("settings");

        Assert.True(settings.GetProperty("meetingsEnabled").GetBoolean());
        Assert.True(settings.GetProperty("milestonesEnabled").GetBoolean());
        Assert.True(settings.GetProperty("peopleEnabled").GetBoolean());
    }

    [DbFact]
    public async Task Admin_turns_a_toggle_off_and_on_leaving_the_others_and_the_data()
    {
        var (t, admin) = await SetupAsync(factory);
        await using var _ = t;
        await t.AddNoteAsync("weekly");

        var (off, body) = await PatchAsync(admin, """{"meetingsEnabled":false}""");

        Assert.Equal(HttpStatusCode.OK, off);
        Assert.False(body.GetProperty("meetingsEnabled").GetBoolean());
        Assert.True(body.GetProperty("milestonesEnabled").GetBoolean());
        Assert.True(body.GetProperty("peopleEnabled").GetBoolean());
        Assert.True(body.GetProperty("sprintsEnabled").GetBoolean());
        var me = (await t.GetAsync("/api/me")).GetProperty("settings");
        Assert.False(me.GetProperty("meetingsEnabled").GetBoolean());
        Assert.Equal(1, await t.ScalarAsync<long>("select count(*) from meeting_notes where tenant_id = @tid", new { tid = t.Id }));
        Assert.Equal(1, (await t.GetAsync("/api/meeting-notes")).GetArrayLength());
        Assert.Equal(1, await t.ScalarAsync<long>(
            "select count(*) from audit_log where tenant_id = @tid and action = 'tenant_settings.update'", new { tid = t.Id }));

        var (on, again) = await PatchAsync(admin, """{"meetingsEnabled":true,"peopleEnabled":false}""");

        Assert.Equal(HttpStatusCode.OK, on);
        Assert.True(again.GetProperty("meetingsEnabled").GetBoolean());
        Assert.False(again.GetProperty("peopleEnabled").GetBoolean());
    }

    [DbFact]
    public async Task Only_admins_change_settings_and_an_empty_change_is_rejected()
    {
        var (t, admin) = await SetupAsync(factory);
        await using var _ = t;

        var (member, _) = await PatchAsync(t.ViewerLogin, """{"peopleEnabled":false}""");
        var (empty, _) = await PatchAsync(admin, "{}");
        var (wrongType, _) = await PatchAsync(admin, """{"peopleEnabled":"no"}""");

        Assert.Equal(HttpStatusCode.Forbidden, member);
        Assert.Equal(HttpStatusCode.BadRequest, empty);
        Assert.Equal(HttpStatusCode.BadRequest, wrongType);
        Assert.True((await t.GetAsync("/api/me")).GetProperty("settings").GetProperty("peopleEnabled").GetBoolean());
    }
}
