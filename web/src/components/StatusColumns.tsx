"use client";

import { useId, useState } from "react";
import { editedIds, useEditedIssues } from "@/lib/boardEdits";
import { useT } from "@/lib/i18n";
import { type ColumnSort, STATUS_DOT, STATUS_ORDER, groupByStatus, sortColumns } from "@/lib/labels";
import { useLocalPref } from "@/lib/localPref";
import type { BoardIssue, NewIssueStatus, Status } from "@/lib/types";
import { IssueCard } from "./IssueCard";
import { Count, Dot } from "./ui";
import { useDropTarget } from "./useBoardDrag";
import { useIssuePanel } from "./useIssuePanel";

const ADDABLE: Status[] = ["todo", "in_progress", "in_review"];

/** A tall column is capped; the rest open on demand so a crowded board stays scannable without losing anything. */
const COLUMN_LIMIT = 10;

const DONE_FOLD_KEY = "maru:boardDoneCollapsed";
const DONE_FOLD = ["0", "1"] as const;

/** Where a card can land in a column with no cards. During a drag it follows the column's `data-drop` (globals.css `.drop-empty`). */
function EmptyDrop() {
  const t = useT();
  return (
    <div className="drop-empty text-small">
      <span className="drop-empty-idle">{t.common.none}</span>
      <span className="drop-empty-active" aria-hidden>
        {t.board.dropHere}
      </span>
    </div>
  );
}

/** Done column head toggle: hides done cards, keeps the count. */
function DoneFoldToggle({ folded, onToggle, controls }: { folded: boolean; onToggle: () => void; controls: string }) {
  const t = useT();
  const label = folded ? t.board.expandDone : t.board.collapseDone;
  return (
    <button
      type="button"
      onClick={onToggle}
      aria-expanded={!folded}
      aria-controls={controls}
      aria-label={label}
      title={label}
      className="ml-auto grid h-7 w-7 shrink-0 cursor-pointer place-items-center rounded-control text-muted transition-colors duration-[120ms] ease-tool hover:bg-hover hover:text-ink"
    >
      <svg
        width="14"
        height="14"
        viewBox="0 0 16 16"
        fill="none"
        stroke="currentColor"
        strokeWidth="1.75"
        aria-hidden
        className={`transition-transform duration-200 ease-tool ${folded ? "-rotate-90" : ""}`}
      >
        <path d="M4 6l4 4 4-4" strokeLinecap="round" strokeLinejoin="round" />
      </svg>
    </button>
  );
}

function ColumnCards({ issues, showAssignee, scope }: { issues: BoardIssue[]; showAssignee: boolean; scope: string }) {
  const t = useT();
  const [expanded, setExpanded] = useState(false);
  // Keep a card we just moved visible even when a non-default sort would push it past the cap,
  // so dropping a card never makes it vanish behind "더보기".
  let shown = expanded ? issues : issues.slice(0, COLUMN_LIMIT);
  if (!expanded && issues.length > COLUMN_LIMIT) {
    const moved = editedIds();
    if (moved.size) {
      const seen = new Set(shown.map((i) => i.id));
      const extra = issues.slice(COLUMN_LIMIT).filter((i) => moved.has(i.id) && !seen.has(i.id));
      if (extra.length) shown = [...shown, ...extra];
    }
  }
  const hidden = issues.length - shown.length;
  return (
    <>
      {shown.map((issue) => (
        <IssueCard key={issue.id} issue={issue} showAssignee={showAssignee} dragScope={scope} />
      ))}
      {hidden > 0 && (
        <button
          type="button"
          onClick={() => setExpanded(true)}
          className="cursor-pointer rounded-control px-1 py-1.5 text-left text-small font-medium text-ink-soft transition-colors duration-[120ms] ease-tool hover:bg-hover hover:text-ink"
        >
          {t.board.more(hidden)}
        </button>
      )}
    </>
  );
}

/** `+` at the end of a column head: opens the new-issue form starting in that column's status. */
export function AddToColumn({ status, assignee }: { status: Status; assignee?: { githubUserId: number; name: string } }) {
  const t = useT();
  const { startNew } = useIssuePanel();
  if (!ADDABLE.includes(status)) return null;
  const label = assignee ? t.newIssue.addFor(t.status[status], assignee.name) : t.newIssue.addTo(t.status[status]);
  return (
    <button
      type="button"
      onClick={() => startNew({ status: status as NewIssueStatus, assignee: assignee?.githubUserId })}
      aria-label={label}
      title={label}
      className="ml-auto grid h-7 w-7 shrink-0 cursor-pointer place-items-center rounded-control text-muted transition-colors duration-[120ms] ease-tool hover:bg-hover hover:text-ink"
    >
      <svg width="14" height="14" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.75" aria-hidden>
        <path d="M8 3v10M3 8h10" strokeLinecap="round" />
      </svg>
    </button>
  );
}

type Props = {
  issues: BoardIssue[];
  showAssignee?: boolean;
  statuses?: Status[];
  /** Whose board this is: a new issue started from a column is assigned to them. */
  owner?: { githubUserId: number; name: string };
  /** Names this board for dragging; cards move only between its own columns. */
  scope: string;
  /** Card order inside every column. */
  sort?: ColumnSort;
};

/** A board column that takes dropped cards. `data-drop` drives the outline: `can` while a card may land, `over` under it. */
export function DropColumn({
  scope,
  status,
  className = "",
  children,
}: {
  scope: string;
  status: Status;
  className?: string;
  children: React.ReactNode;
}) {
  const t = useT();
  const { state, props } = useDropTarget(scope, status);
  return (
    <section
      aria-label={t.status[status]}
      data-drop={state ?? undefined}
      className={`drop-col flex min-w-0 flex-col gap-2 ${className}`}
      {...props}
    >
      {children}
    </section>
  );
}

/**
 * Column count for a board grid inside an `@container`, from the width the board actually has:
 * one column below 544px, two up to 1024px, then all of them (so no column gets narrower than ~240px).
 */
export function boardCols(count: number): string {
  if (count >= 4) return "@[34rem]:grid-cols-2 @[64rem]:grid-cols-4";
  if (count === 3) return "@[34rem]:grid-cols-2 @[48rem]:grid-cols-3";
  if (count === 2) return "@[34rem]:grid-cols-2";
  return "";
}

export function StatusColumns({ issues: raw, showAssignee = true, statuses = STATUS_ORDER, owner, scope, sort = "default" }: Props) {
  const t = useT();
  const issues = useEditedIssues(raw) ?? raw;
  const groups = sortColumns(groupByStatus(issues), sort);
  const foldCancelled = !statuses.includes("cancelled");
  const [doneFold, setDoneFold] = useLocalPref(DONE_FOLD_KEY, "0", DONE_FOLD);
  const doneFolded = doneFold === "1";
  const doneCardsId = useId();

  return (
    <div className="@container">
    <div className={`grid grid-cols-1 items-start gap-x-4 gap-y-6 ${boardCols(statuses.length)}`}>
      {statuses.map((status) => (
        <DropColumn key={status} scope={scope} status={status}>
          <h3 className="col-head flex min-h-7 items-center gap-2 px-1 pb-1 text-ui font-semibold text-ink">
            <Dot className={STATUS_DOT[status]} />
            {t.status[status]}
            <Count n={groups[status].length} />
            <AddToColumn status={status} assignee={owner} />
            {status === "done" && groups.done.length > 0 && (
              <DoneFoldToggle
                folded={doneFolded}
                onToggle={() => setDoneFold(doneFolded ? "0" : "1")}
                controls={doneCardsId}
              />
            )}
          </h3>
          <div className="flex flex-col gap-2" id={status === "done" ? doneCardsId : undefined}>
            {groups[status].length === 0 && <EmptyDrop />}
            {status === "done" && doneFolded && groups.done.length > 0 ? (
              <button
                type="button"
                onClick={() => setDoneFold("0")}
                aria-expanded={false}
                aria-controls={doneCardsId}
                className="cursor-pointer rounded-control px-1 py-1.5 text-left text-small text-muted transition-colors duration-[120ms] ease-tool hover:bg-hover hover:text-ink"
              >
                {t.board.doneFolded(groups.done.length)}
              </button>
            ) : (
              <ColumnCards issues={groups[status]} showAssignee={showAssignee} scope={scope} />
            )}
            {status === "done" && foldCancelled && (
              <CanceledGroup issues={groups.cancelled} showAssignee={showAssignee} dragScope={scope} />
            )}
          </div>
        </DropColumn>
      ))}
    </div>
    </div>
  );
}

/** Cancelled work folds under done, closed by default, instead of taking a fifth column; hidden when there is none. */
export function CanceledGroup({
  issues,
  showAssignee = true,
  dragScope,
}: {
  issues: BoardIssue[];
  showAssignee?: boolean;
  dragScope?: string;
}) {
  const t = useT();
  if (issues.length === 0) return null;
  return (
    <details className="group mt-1">
      <summary
        title={t.cancelledHint}
        className="flex cursor-pointer list-none items-center gap-2 rounded-control px-1 py-1.5 text-small text-muted hover:text-ink-soft"
      >
        <span aria-hidden className="transition-transform duration-200 ease-tool group-open:rotate-90">›</span>
        <Dot className={STATUS_DOT.cancelled} />
        {t.status.cancelled}
        <span className="font-mono">{issues.length}</span>
      </summary>
      <div className="mt-2 flex flex-col gap-2">
        {issues.map((issue) => (
          <IssueCard key={issue.id} issue={issue} showAssignee={showAssignee} dragScope={dragScope} />
        ))}
      </div>
    </details>
  );
}
