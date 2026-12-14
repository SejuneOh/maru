using WorkBoard.Api.Features.Projects;

namespace WorkBoard.Api.Features.Issues;

public sealed record AssigneeDto(long GithubUserId, string GithubLogin, string? DisplayName, string? AvatarUrl);

public sealed record SprintRef(Guid Id, string Name);

public sealed record LabelDto(Guid Id, string Name, string? Color);

/** A label for the board filter, deduplicated by name across repositories. */
public sealed record LabelName(string Name, string? Color);

public sealed record MilestoneRef(Guid Id, string Title, DateTime? DueOn);

public record BoardIssue(
    Guid Id,
    RepositoryRef Repository,
    IReadOnlyList<Guid> ProjectIds,
    int Number,
    string Title,
    string? IssueType,
    string State,
    string Status,
    string Category,
    IReadOnlyList<AssigneeDto> Assignees,
    int OpenPullRequestCount,
    int CommentCount,
    Guid? ParentIssueId,
    SprintRef? Sprint,
    string? Size,
    string? Priority,
    DateTime UpdatedAt,
    DateTime? BoardUpdatedAt,
    DateTime? ClosedAt,
    string? HtmlUrl,
    IReadOnlyList<LabelDto> Labels,
    MilestoneRef? Milestone,
    SprintRef? CarriedFrom);

public sealed record ParentRef(Guid Id, int Number, string Title);

public sealed record ChildIssue(Guid Id, string RepositoryName, int Number, string Title, string Status);

public sealed record PullRequestDto(Guid Id, int Number, string Title, string State, bool Draft, bool ReviewRequested, string? HtmlUrl);

public sealed record CommentAuthor(string? GithubLogin, string? DisplayName);

public sealed record CommentDto(Guid Id, CommentAuthor Author, string Body, DateTime CreatedAt);

public sealed record AiNoteDto(
    Guid Id, string Kind, string Body, string? Label, string? ClientName, CommentAuthor? CreatedBy, DateTime CreatedAt,
    bool BodyTruncated = false);

public sealed record LinkedMeetingNote(Guid Id, string Title, DateTime HeldAt);

public sealed record BoardChangeBy(string? GithubLogin, string? DisplayName);

/// <param name="Via">"board" for a change on the board, "ai_tool" when an AI tool (MCP) made it for <paramref name="By"/>.</param>
/// <param name="ClientName">The AI tool's name; null for board changes or when the token is gone.</param>
public sealed record BoardChange(DateTime At, BoardChangeBy By, string Via, string? ClientName);

public record IssueDetail : BoardIssue
{
    public IssueDetail(BoardIssue issue) : base(issue)
    {
    }

    public string? Body { get; init; }
    public ParentRef? Parent { get; init; }
    public IReadOnlyList<ChildIssue> Children { get; init; } = [];
    public IReadOnlyList<PullRequestDto> PullRequests { get; init; } = [];
    public IReadOnlyList<CommentDto> Comments { get; init; } = [];
    public IReadOnlyList<LinkedMeetingNote> MeetingNotes { get; init; } = [];
    public IReadOnlyList<AiNoteDto> AiNotes { get; init; } = [];
    public int AiNoteCount { get; init; }
    public BoardChange? LastBoardChange { get; init; }
}
