"use client";

import Link from "next/link";
import { useRouter, useSearchParams } from "next/navigation";
import { WeeklyDone } from "@/components/Charts";
import { BoardSkeleton, Empty, ErrorBox, Loading } from "@/components/Feedback";
import { FilterChips } from "@/components/FilterChips";
import { Schedule } from "@/components/Schedule";
import { ProjectManager } from "@/components/ProjectManager";
import { StatusColumns } from "@/components/StatusColumns";
import { PageHeader, ProgressBar, SectionHead, progressLine } from "@/components/ui";
import { useApi } from "@/lib/api";
import { useSettings } from "@/lib/me";
import { useEditedIssues } from "@/lib/boardEdits";
import { NO_FILTERS, applyFilters, hasFilters, issuesQuery, readFilters } from "@/lib/filters";
import { useFormat, useT } from "@/lib/i18n";
import { STATUS_ORDER, isCanceled, percent } from "@/lib/labels";
import type { BoardIssue, DoneByWeek, MeetingNoteSummary, Member, Project, StatusCounts } from "@/lib/types";

function countByStatus(issues: BoardIssue[]): StatusCounts {
  const c: StatusCounts = { todo: 0, inProgress: 0, inReview: 0, done: 0 };
  for (const i of issues) {
    if (isCanceled(i)) continue;
    if (i.status === "todo") c.todo++;
    else if (i.status === "in_progress") c.inProgress++;
    else if (i.status === "in_review") c.inReview++;
    else c.done++;
  }
  return c;
}

export default function ProjectsBoardPage() {
  const settings = useSettings();
  const router = useRouter();
  const t = useT();
  const pt = t.projects;
  const fmt = useFormat();
  const params = useSearchParams();
  const selectedId = params.get("project");
  const filters = readFilters(params);
  const projects = useApi<Project[]>("/api/projects");
  // Progress counts every issue of a project, not only the last 14 days of done work.
  const all = useApi<BoardIssue[]>(issuesQuery(NO_FILTERS, { scope: "all" }));
  const allIssues = useEditedIssues(all.data);
  const onSchedule =
    params.get("view") === "schedule" &&
    selectedId !== null &&
    (projects.data === undefined || projects.data === null || projects.data.some((p) => p.id === selectedId));
  const board = useApi<BoardIssue[]>(
    !onSchedule && (selectedId || hasFilters(filters)) ? issuesQuery(filters, selectedId ? { projectId: selectedId } : {}) : null,
  );
  const boardEdited = useEditedIssues(board.data);
  const notes = useApi<MeetingNoteSummary[]>("/api/meeting-notes");
  const weekly = useApi<DoneByWeek>("/api/projects/done-by-week");
  const members = useApi<Member[]>(filters.people.length ? "/api/members" : null);

  const error = projects.error ?? all.error ?? notes.error;
  const header = (
    <PageHeader meta={t.board.meta} title={pt.title}>
      {pt.lead}
    </PageHeader>
  );
  if (error)
    return (
      <div className="flex flex-col gap-4">
        {header}
        <ErrorBox error={error} />
      </div>
    );
  if (!projects.data || !allIssues || !notes.data)
    return (
      <div className="flex flex-col gap-4">
        {header}
        <Loading />
      </div>
    );

  const selected = projects.data.find((p) => p.id === selectedId) ?? null;
  const select = (id: string | null) => {
    const next = new URLSearchParams(params.toString());
    if (id) next.set("project", id);
    else next.delete("project");
    next.delete("issue");
    if (!id) next.delete("view");
    const qs = next.toString();
    router.push(qs ? `/projects?${qs}` : "/projects", { scroll: false });
  };
  const scheduleView = selected !== null && params.get("view") === "schedule";
  const viewHref = (schedule: boolean) => {
    const next = new URLSearchParams(params.toString());
    if (schedule) next.set("view", "schedule");
    else next.delete("view");
    next.delete("issue");
    return `/projects?${next.toString()}`;
  };
  const sprintName = (id: string) => allIssues.find((i) => i.sprint?.id === id)?.sprint?.name;
  const memberName = (login: string) => {
    const m = members.data?.find((x) => x.githubLogin === login);
    return m ? fmt.person(m) : login;
  };

  const stats = projects.data.map((p) => {
    const counts = countByStatus(allIssues.filter((i) => i.projectIds.includes(p.id)));
    const total = counts.todo + counts.inProgress + counts.inReview + counts.done;
    return { project: p, counts, total, pct: percent(counts.done, total) };
  });
  const leading = [...stats].filter((s) => s.total > 0).sort((a, b) => b.pct - a.pct)[0];
  const showBoard = selected !== null || hasFilters(filters);
  const boardIssues = boardEdited
    ? applyFilters(boardEdited, filters).filter((i) => !selected || i.projectIds.includes(selected.id))
    : null;

  return (
    <div className="flex flex-col gap-4">
      <PageHeader meta={t.board.meta} title={pt.title}>
        {stats.length === 0
          ? pt.none
          : leading
            ? pt.leading(stats.length, leading.project.name, leading.pct)
            : pt.noIssues(stats.length)}
      </PageHeader>

      <ProjectManager projects={projects.data} onChanged={projects.reload} />

      {stats.length > 0 && (
        <div className="reveal mt-2 grid grid-cols-1 gap-4 [animation-delay:30ms] md:grid-cols-2 xl:grid-cols-3">
          {stats.map(({ project: p, counts, total, pct }) => {
            const recentNotes = notes.data!.filter((n) => n.project?.id === p.id).slice(0, 2);
            const isSelected = p.id === selected?.id;
            return (
              // The whole card selects by mouse; the name button carries keyboard access and the pressed state, so the
              // repository links can sit in the card without nesting inside a button.
              <div
                key={p.id}
                onClick={() => select(isSelected ? null : p.id)}
                className={`flex cursor-pointer flex-col rounded-card bg-surface px-5 py-4 text-left transition-shadow duration-[120ms] ease-tool ${
                  isSelected ? "shadow-[0_0_0_2px_var(--wb-ink)]" : "shadow-elev-1 hover:shadow-[0_0_0_1px_var(--wb-rule-strong)]"
                }`}
              >
                <div className="mb-3 flex min-w-0 items-center gap-2">
                  <span aria-hidden className="h-2.5 w-2.5 shrink-0 rounded-mark" style={{ background: p.color ?? "var(--wb-muted)" }} />
                  <h2 className="shrink-0 text-ui font-semibold">
                    <button
                      type="button"
                      aria-pressed={isSelected}
                      onClick={(e) => {
                        e.stopPropagation();
                        select(isSelected ? null : p.id);
                      }}
                      className="cursor-pointer text-left"
                    >
                      {p.name}
                    </button>
                  </h2>
                  <span className="truncate text-meta text-muted">
                    {p.repositories.length === 0
                      ? t.common.noRepos
                      : p.repositories.map((r, i) => (
                          <span key={r.id}>
                            {i > 0 && " · "}
                            <Link
                              href={`/projects/repo?repo=${r.id}`}
                              onClick={(e) => e.stopPropagation()}
                              className="link font-mono text-muted hover:text-ink"
                            >
                              {r.name}
                            </Link>
                          </span>
                        ))}
                  </span>
                  <span className="ml-auto shrink-0 font-mono text-small font-medium">{pct}%</span>
                </div>
                <ProgressBar counts={counts} />
                <p className="mt-2.5 text-small text-muted">
                  {total > 0 ? progressLine(counts, t) : ""}
                  {total > 0 && pt.breakdown(counts.inProgress, counts.inReview, counts.todo)}
                </p>
                {weekly.data ? (
                  <WeeklyDone
                    weeks={weekly.data.weeks}
                    done={weekly.data.projects.find((w) => w.projectId === p.id)?.done ?? weekly.data.weeks.map(() => 0)}
                  />
                ) : weekly.error ? (
                  <p className="mt-3 border-t border-rule pt-2.5 text-small text-muted">{pt.weeklyError}</p>
                ) : null}
                {settings.meetingsEnabled && recentNotes.length > 0 && (
                  <ul className="mt-3 border-t border-rule pt-2.5 text-small text-muted">
                    {recentNotes.map((n) => (
                      <li key={n.id} className="truncate">
                        {pt.meeting(n.title, fmt.date(n.heldAt))}
                      </li>
                    ))}
                  </ul>
                )}
              </div>
            );
          })}
        </div>
      )}

      {showBoard && (
        <section className="mt-4 flex flex-col gap-4">
          <SectionHead
            hint={selected ? pt.project : pt.filter}
            title={selected ? selected.name : t.board.matching}
            action={
              selected && settings.meetingsEnabled && (
                <Link href={`/notes?project=${selected.id}`} className="link text-ink-soft">
                  {pt.notesLink}
                </Link>
              )
            }
          />
          {selected && (
            <nav aria-label={pt.views} className="flex gap-5 border-b border-rule">
              {[false, true].map((schedule) => (
                <Link
                  key={String(schedule)}
                  href={viewHref(schedule)}
                  scroll={false}
                  aria-current={schedule === scheduleView ? "page" : undefined}
                  className={`shrink-0 pb-2.5 pt-1 text-ui ${
                    schedule === scheduleView ? "font-semibold text-ink shadow-[inset_0_-2px_0_var(--wb-ink)]" : "font-medium text-muted hover:text-ink"
                  }`}
                >
                  {schedule ? pt.viewSchedule : pt.viewBoard}
                </Link>
              ))}
            </nav>
          )}
          {scheduleView ? (
            <Schedule projectId={selected!.id} />
          ) : (
            <>
              <FilterChips filters={filters} sprintName={sprintName} personName={memberName} />
              {board.error ? (
                <ErrorBox error={board.error} />
              ) : !boardIssues ? (
                <BoardSkeleton />
              ) : boardIssues.length === 0 ? (
                <Empty>{t.board.noMatch}</Empty>
              ) : (
                <StatusColumns scope="projects" issues={boardIssues} statuses={filters.statuses.length ? filters.statuses : STATUS_ORDER} />
              )}
            </>
          )}
        </section>
      )}
    </div>
  );
}
