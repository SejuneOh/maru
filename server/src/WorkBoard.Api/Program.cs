using Dapper;
using WorkBoard.Api.Features.Connections;
using WorkBoard.Api.Features.Dev;
using WorkBoard.Api.Features.Health;
using WorkBoard.Api.Features.Issues;
using WorkBoard.Api.Features.Me;
using WorkBoard.Api.Features.MeetingNotes;
using WorkBoard.Api.Features.Milestones;
using WorkBoard.Api.Features.Overview;
using WorkBoard.Api.Features.Mcp;
using WorkBoard.Api.Features.McpClients;
using WorkBoard.Api.Features.Members;
using WorkBoard.Api.Features.Projects;
using WorkBoard.Api.Features.Repositories;
using WorkBoard.Api.Features.Search;
using WorkBoard.Api.Features.Sprints;
using WorkBoard.Api.Features.Sync;
using WorkBoard.Api.Features.Tenants;
using WorkBoard.Api.Features.Webhooks;
using WorkBoard.Api.Infrastructure.Data;
using WorkBoard.Api.Infrastructure.Data.Migrations;
using WorkBoard.Api.Infrastructure.GitHub;
using WorkBoard.Api.Infrastructure.Hardening;
using WorkBoard.Api.Infrastructure.Identity;
using WorkBoard.Api.Infrastructure.Maintenance;
using WorkBoard.Api.Infrastructure.Sync;

DefaultTypeMap.MatchNamesWithUnderscores = true;

var builder = WebApplication.CreateBuilder(args);

// Local-only values such as the Supabase service role key. The file is git-ignored.
if (builder.Environment.IsDevelopment())
    builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

// First hosted service, so a bad configuration stops the host before any worker starts.
builder.Services.AddHostedService<StartupGuardService>();
builder.Services.AddWorkBoardData(builder.Configuration);
builder.Services.AddWorkBoardAuth(builder.Configuration);
builder.Services.AddGitHubApp(builder.Configuration);
builder.Services.AddWorkBoardSync(builder.Configuration);
builder.Services.AddWorkBoardMaintenance(builder.Configuration);
var webOrigins = builder.Configuration.GetSection(WebOptions.Section).Get<WebOptions>()?.Origins ?? WebOptions.DefaultAllowedOrigins;
builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy
    .WithOrigins(webOrigins)
    .AllowAnyHeader()
    .AllowAnyMethod()));

var app = builder.Build();

// `dotnet run -- migrate` applies migrations and exits; Development also migrates (and seeds a new DB) at startup.
var migrateOnly = args.Contains("migrate");
if (migrateOnly || app.Environment.IsDevelopment())
{
    try
    {
        await MigrationRunner.RunAsync(app.Configuration, seedFreshDatabase: app.Environment.IsDevelopment(),
            app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Migrations"),
            production: !app.Environment.IsDevelopment());
    }
    catch (MigrationException e)
    {
        app.Logger.LogCritical("{Message}", e.Message);
        return 1;
    }
    if (migrateOnly)
        return 0;
}

app.UseCors();
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (IdentityUnavailableException e) when (!context.Response.HasStarted)
    {
        app.Logger.LogWarning(e, "Identity provider unavailable");
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new ErrorBody("identity_unavailable"));
    }
});

var open = app.MapGroup("/api");
open.MapHealth();
if (app.Environment.IsDevelopment())
    open.MapDevUsers();
open.MapTenants();
open.MapJoin();
open.MapWebhooks();

var authed = app.MapGroup("/api").AddEndpointFilter<CurrentMemberFilter>();
authed.MapMe();
authed.MapSettings();
authed.MapMembers();
authed.MapInvitations();
authed.MapMcpClients();
authed.MapConnections();
authed.MapProjects();
authed.MapIssues();
authed.MapNewIssue();
authed.MapSprints();
authed.MapBacklog();
authed.MapMilestones();
authed.MapOverview();
authed.MapRepositories();
authed.MapMeetingNotes();
authed.MapActionItemIssues();
authed.MapSearch();
authed.MapSync();

// Outside /api and its CurrentMemberFilter: the MCP endpoint authenticates with its own wbm_ token, never X-Dev-User.
app.MapMcp();

app.Run();
return 0;

public partial class Program;
