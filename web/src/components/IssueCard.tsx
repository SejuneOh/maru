"use client";

import { useEditPhase } from "@/lib/boardEdits";
import { useFormat, useT } from "@/lib/i18n";
import { STALE_DAYS, daysSince, isCanceled, isStale, safeHttpUrl } from "@/lib/labels";
import { useSettings } from "@/lib/me";
import type { BoardIssue } from "@/lib/types";
import { Avatar, Flag, GitHubLink, LabelChips, MilestoneTag, StatusBadge } from "./ui";
import { cardDragProps, useCanDrag, useDragging } from "./useBoardDrag";
import { ISSUE_ATTR, ROW_ATTR } from "./useShortcuts";
import { useIssuePanel } from "./useIssuePanel";

type Props = {
  issue: BoardIssue;
  showAssignee?: boolean;
  /** Board columns already name the status, so the status line is off unless asked for. */
  showStatus?: boolean;
  /** Set on board columns: the card can be dragged to another column of the same scope. */
  dragScope?: string;
};

export function IssueCard({ issue, showAssignee = true, showStatus = false, dragScope }: Props) {
  const { open } = useIssuePanel();
  const settings = useSettings();
  const t = useT();
  const fmt = useFormat();
  const stale = isStale(issue);
  const canceled = isCanceled(issue);
  const done = issue.status === "done" || canceled;
  const urgent = settings.priorityEnabled && issue.priority === "urgent" && !done;
  const high = settings.priorityEnabled && issue.priority === "high" && !done;
  const unassigned = issue.state === "open" && issue.assignees.length === 0;
  const fade = stale ? "opacity-55" : "";
  const ref = `${issue.repository.name} #${issue.number}`;
  const githubUrl = safeHttpUrl(issue.htmlUrl);
  const hasMeta = issue.labels.length > 0 || issue.milestone !== null;
  const phase = useEditPhase(issue.id);
  const canDrag = useCanDrag() && dragScope !== undefined;
  // Match the scope too: a card shared across swimlanes must dim only in the lane it is dragged from.
  const dragging = useDragging();
  const lifted = dragging?.id === issue.id && dragging.scope === dragScope;
  const drag = cardDragProps(issue.id, dragScope ?? "", issue.status, canDrag);

  // The GitHub link sits beside the card button, not inside it, so the card stays one click target.
  return (
    <div className={`relative ${lifted ? "card-lifted" : ""}`} {...drag}>
    <button
      type="button"
      {...{ [ROW_ATTR]: "", [ISSUE_ATTR]: issue.id }}
      aria-busy={phase ? true : undefined}
      onClick={() => open(issue.id)}
      className={`group block w-full cursor-pointer overflow-hidden rounded-item px-4 py-3.5 text-left transition-shadow duration-[120ms] ease-tool hover:shadow-[0_0_0_1px_var(--wb-rule-strong),0_4px_12px_-6px_rgb(16_19_23/0.16)] ${
        done ? "shadow-[0_0_0_1px_var(--wb-ring)]" : "bg-surface shadow-elev-1"
      } ${urgent && issue.status === "todo" ? "gutter" : ""}`}
    >
      <div className={`flex min-h-[22px] items-center gap-2 text-meta text-muted ${githubUrl ? "pr-7" : ""} ${fade}`}>
        <span className="truncate">
          <span className="font-mono">{ref}</span>
          {issue.issueType && ` · ${fmt.issueType(issue.issueType)}`}
        </span>
        <span className="ml-auto shrink-0">
          {urgent && <Flag fill>{t.priority.urgent}</Flag>}
          {high && <span className="text-meta text-ink-soft">{t.priority.high}</span>}
        </span>
      </div>
      <p
        className={`mt-1.5 line-clamp-2 text-ui font-medium ${done ? "text-muted" : "text-ink"} ${canceled ? "line-through" : ""} ${fade}`}
      >
        {issue.title}
      </p>
      {hasMeta && (
        <div className={`mt-2 flex min-w-0 flex-wrap items-center gap-x-2 gap-y-1 ${done ? "opacity-70" : ""} ${fade}`}>
          <LabelChips labels={issue.labels} />
          {issue.milestone && <MilestoneTag title={issue.milestone.title} />}
        </div>
      )}
      {showStatus && (
        <div className={`mt-1.5 ${fade}`}>
          <StatusBadge status={issue.status} />
        </div>
      )}
      <div className="mt-2 flex items-center justify-between gap-2 text-meta text-muted">
        <span
          className={`flex min-w-0 flex-1 items-center gap-1.5 ${unassigned ? "" : fade}`}
          title={!unassigned && issue.assignees.length > 0 ? issue.assignees.map(fmt.person).join(", ") : undefined}
        >
          {showAssignee &&
            (unassigned ? (
              <span className="inline-flex items-center gap-1.5 text-accent">
                <span aria-hidden className="inline-block h-4 w-4 rounded-full border border-dashed border-accent" />
                {t.common.unassigned}
              </span>
            ) : issue.assignees.length > 0 ? (
              <>
                <span className="inline-flex shrink-0 items-center [&>*+*]:-ml-1">
                  {issue.assignees.slice(0, 3).map((a) => (
                    <Avatar key={a.githubUserId} person={a} size="xs" ring />
                  ))}
                </span>
                <span className="truncate">
                  {fmt.person(issue.assignees[0])}
                  {issue.assignees.length > 1 && t.overview.attention.others(issue.assignees.length - 1)}
                </span>
              </>
            ) : null)}
        </span>
        <span className="flex shrink-0 items-center gap-2">
          {!phase && issue.openPullRequestCount > 0 && (
            <span className={fade} title={t.common.openPrTitle}>
              PR {issue.openPullRequestCount}
            </span>
          )}
          {!phase && issue.commentCount > 0 && <span className={fade}>{t.common.comments(issue.commentCount)}</span>}
          {phase ? (
            <span role="status" className="inline-flex items-center gap-1.5 text-ink-soft">
              <span aria-hidden className="busy-dot" />
              {t.edit[phase]}…
            </span>
          ) : stale ? (
            <span className="tag" title={t.common.staleHint(STALE_DAYS)}>
              {t.common.stalledFor(daysSince(issue.updatedAt))}
            </span>
          ) : (
            <span title={t.common.staleHint(STALE_DAYS)}>{fmt.relativeDays(issue.updatedAt)}</span>
          )}
        </span>
      </div>
    </button>
    {githubUrl && (
      <GitHubLink
        href={githubUrl}
        label={t.github.openRef(ref)}
        className="absolute right-2.5 top-2.5 grid h-7 w-7 place-items-center rounded-control text-muted transition-colors duration-[120ms] ease-tool hover:bg-hover hover:text-ink"
      />
    )}
    </div>
  );
}
