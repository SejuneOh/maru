import { FILTER_STATUSES, isStale } from "./labels";
import type { BoardIssue, Status } from "./types";

/** Board filters carried in the URL so the overview can link straight into a filtered board. */
export type BoardFilters = {
  statuses: Status[];
  stale: boolean;
  /** Multi-select: any of these assignee logins. */
  people: string[];
  sprint: string | null;
  project: string | null;
  /** Multi-select: any of these label names. */
  labels: string[];
  repository: string | null;
  /** `doneSince=week`: only issues closed since Monday 00:00 Asia/Seoul. */
  doneThisWeek: boolean;
};

export const NO_FILTERS: BoardFilters = {
  statuses: [],
  stale: false,
  people: [],
  sprint: null,
  project: null,
  labels: [],
  repository: null,
  doneThisWeek: false,
};

type Params = { get(name: string): string | null };

export const FILTER_KEYS = ["status", "stale", "person", "sprint", "project", "label", "repository", "doneSince"] as const;
export type FilterKey = (typeof FILTER_KEYS)[number];

const csv = (value: string | null): string[] =>
  (value ?? "")
    .split(",")
    .map((s) => s.trim())
    .filter(Boolean);

export function readFilters(params: Params): BoardFilters {
  const statuses = csv(params.get("status"));
  const stale = params.get("stale");
  return {
    statuses: FILTER_STATUSES.filter((s) => statuses.includes(s)),
    stale: stale === "1" || stale === "true",
    people: csv(params.get("person")),
    sprint: params.get("sprint") || null,
    project: params.get("project") || null,
    labels: csv(params.get("label")),
    repository: params.get("repository") || null,
    doneThisWeek: params.get("doneSince") === "week",
  };
}

/** Board lanes from `?group=`. Not a filter: it never narrows the issues, and presets keep it. */
export type BoardGroup = "none" | "person" | "project";
export const BOARD_GROUPS: readonly BoardGroup[] = ["none", "person", "project"];
export const GROUP_KEY = "group";

export function readGroup(params: Params): BoardGroup {
  const g = params.get(GROUP_KEY);
  return g === "person" || g === "project" ? g : "none";
}

export function hasFilters(f: BoardFilters): boolean {
  return (
    f.statuses.length > 0 ||
    f.stale ||
    f.people.length > 0 ||
    f.sprint !== null ||
    f.project !== null ||
    f.labels.length > 0 ||
    f.repository !== null ||
    f.doneThisWeek
  );
}

/** Query string for `GET /api/issues`, including `extra` pairs such as `projectId` or `scope`. */
export function issuesQuery(f: BoardFilters, extra: Record<string, string> = {}): string {
  const q = new URLSearchParams(extra);
  if (f.statuses.length) q.set("status", f.statuses.join(","));
  if (f.stale) q.set("stale", "true");
  if (f.people.length) q.set("person", f.people.join(","));
  if (f.sprint) q.set("sprint", f.sprint);
  if (f.project) q.set("projectId", f.project);
  if (f.labels.length) q.set("label", f.labels.join(","));
  if (f.repository) q.set("repository", f.repository);
  if (f.doneThisWeek) q.set("doneSince", "week");
  const s = q.toString();
  return s ? `/api/issues?${s}` : "/api/issues";
}

/**
 * Filters the loaded set on the client. Every axis here is applied client-side, so the board can keep one
 * stable fetch and change filters without a round trip. The week boundary itself is left to the server,
 * which knows the Asia/Seoul Monday; `doneThisWeek` here only re-checks that the issue is closed.
 */
export function applyFilters(issues: BoardIssue[], f: BoardFilters): BoardIssue[] {
  return issues.filter(
    (i) =>
      (f.statuses.length === 0 || f.statuses.includes(i.status)) &&
      (!f.stale || isStale(i)) &&
      (f.people.length === 0 || i.assignees.some((a) => f.people.some((p) => p.toLowerCase() === a.githubLogin.toLowerCase()))) &&
      (!f.sprint || i.sprint?.id === f.sprint) &&
      (f.labels.length === 0 || i.labels.some((l) => f.labels.includes(l.name))) &&
      (!f.repository || i.repository.id === f.repository) &&
      (!f.project || i.projectIds.includes(f.project)) &&
      (!f.doneThisWeek || i.state === "closed"),
  );
}
