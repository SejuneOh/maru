"use client";

import { useId } from "react";
import type { BoardGroup } from "@/lib/filters";
import { useFormat, useI18n } from "@/lib/i18n";
import type { ColumnSort } from "@/lib/labels";
import type { Assignee, BoardIssue, Project, Status } from "@/lib/types";
import { StatusColumns } from "./StatusColumns";
import { Avatar, Count } from "./ui";

type Lane = {
  key: string;
  name: string;
  mark: React.ReactNode;
  issues: BoardIssue[];
  owner?: { githubUserId: number; name: string };
};

/** Placeholder mark for the lane of cards with no assignee or no project: a dashed outline, no colour. */
function EmptyMark({ round }: { round: boolean }) {
  return (
    <span
      aria-hidden
      className={`shrink-0 border border-dashed border-rule-strong ${round ? "h-6 w-6 rounded-full" : "h-2.5 w-2.5 rounded-mark"}`}
    />
  );
}

function personLanes(
  issues: BoardIssue[],
  only: string[],
  fmt: ReturnType<typeof useFormat>,
  collator: Intl.Collator,
  noPerson: string,
): Lane[] {
  const byId = new Map<number, { who: Assignee; issues: BoardIssue[] }>();
  const none: BoardIssue[] = [];
  for (const issue of issues) {
    if (issue.assignees.length === 0) none.push(issue);
    for (const who of issue.assignees) {
      // With a person filter on, a shared card would otherwise pull in lanes for people nobody asked about.
      if (only.length && !only.includes(who.githubLogin)) continue;
      const lane = byId.get(who.githubUserId);
      if (lane) lane.issues.push(issue);
      else byId.set(who.githubUserId, { who, issues: [issue] });
    }
  }
  const lanes: Lane[] = [...byId.values()]
    .map(({ who, issues: list }) => {
      const name = fmt.person(who);
      return {
        key: String(who.githubUserId),
        name,
        mark: <Avatar person={who} size="md" />,
        issues: list,
        owner: { githubUserId: who.githubUserId, name },
      };
    })
    .sort((a, b) => collator.compare(a.name, b.name));
  if (none.length) lanes.push({ key: "none", name: noPerson, mark: <EmptyMark round />, issues: none });
  return lanes;
}

function projectLanes(
  issues: BoardIssue[],
  projects: Project[],
  only: string | null,
  collator: Intl.Collator,
  noProject: string,
): Lane[] {
  const known = new Map(projects.map((p) => [p.id, p]));
  const byId = new Map<string, BoardIssue[]>();
  const none: BoardIssue[] = [];
  for (const issue of issues) {
    // A project id we do not know (deleted since the issue loaded) counts as no project.
    const ids = issue.projectIds.filter((id) => known.has(id) && (!only || id === only));
    if (ids.length === 0) none.push(issue);
    for (const id of ids) {
      const list = byId.get(id);
      if (list) list.push(issue);
      else byId.set(id, [issue]);
    }
  }
  const lanes: Lane[] = [...byId.entries()]
    .map(([id, list]) => {
      const p = known.get(id)!;
      return {
        key: id,
        name: p.name,
        mark: (
          <span aria-hidden className="h-2.5 w-2.5 shrink-0 rounded-mark" style={{ background: p.color ?? "var(--wb-muted)" }} />
        ),
        issues: list,
      };
    })
    .sort((a, b) => collator.compare(a.name, b.name));
  if (none.length) lanes.push({ key: "none", name: noProject, mark: <EmptyMark round={false} />, issues: none });
  return lanes;
}

function LaneSection({ lane, scope, statuses, sort, first }: { lane: Lane; scope: string; statuses: Status[]; sort: ColumnSort; first: boolean }) {
  const headId = useId();
  return (
    <section aria-labelledby={headId} className={`flex flex-col gap-3 ${first ? "" : "border-t border-rule pt-6"}`}>
      <h2 id={headId} className="flex min-h-8 min-w-0 items-center gap-2.5 px-1 text-heading font-semibold text-ink">
        {lane.mark}
        <span className="min-w-0 truncate">{lane.name}</span>
        <Count n={lane.issues.length} />
      </h2>
      <StatusColumns scope={scope} issues={lane.issues} statuses={statuses} sort={sort} owner={lane.owner} />
    </section>
  );
}

/**
 * The board split into stacked lanes, one per assignee or project, each with its own set of status columns.
 * A card with several assignees or projects shows in each of their lanes. Cards move only between the
 * columns of their own lane (scope `board:<group>:<key>`); moving between lanes is not supported.
 */
export function BoardLanes({
  group,
  issues,
  projects,
  people,
  project,
  statuses,
  sort,
}: {
  group: Exclude<BoardGroup, "none">;
  issues: BoardIssue[];
  projects: Project[];
  /** The person filter: lanes are limited to these logins when set. */
  people: string[];
  /** The project filter: only this project's lane when set. */
  project: string | null;
  statuses: Status[];
  sort: ColumnSort;
}) {
  const { t, lang } = useI18n();
  const fmt = useFormat();
  const g = t.board.group;
  const collator = new Intl.Collator(lang);
  const lanes =
    group === "person"
      ? personLanes(issues, people, fmt, collator, g.noPerson)
      : projectLanes(issues, projects, project, collator, g.noProject);

  return (
    <div className="flex flex-col gap-8">
      {lanes.map((lane, i) => (
        <LaneSection
          key={`${group}:${lane.key}`}
          lane={lane}
          scope={`board:${group}:${lane.key}`}
          statuses={statuses}
          sort={sort}
          first={i === 0}
        />
      ))}
    </div>
  );
}
