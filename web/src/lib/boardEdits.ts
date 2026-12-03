"use client";

import { useSyncExternalStore } from "react";
import { ApiError, ISSUES_CHANGED_EVENT, changeBoard, newIdempotencyKey } from "./api";
import type { BoardChangeRequest, BoardIssue, Priority, Size, Status } from "./types";

/**
 * Card edits from the board, the panel and the `s` shortcut all go through here, so every screen shows the
 * same card in the same state. Every move shows at once and rolls back on failure, including the ones that
 * close or reopen on GitHub: the card moves and the GitHub write runs behind it.
 */

export type BoardChange = { status?: Status; priority?: Priority | null; size?: Size | null };

/** The in-flight write's kind, shown on the card: a plain save, or a GitHub close / reopen. */
export type EditPhase = "saving" | "closing" | "reopening";

type Pending = { change: BoardChange; phase: EditPhase };

export type EditFailure =
  | "conflict"
  | "field_disabled"
  | "repository_archived"
  | "github_write_not_granted"
  | "not_found"
  | "github_unavailable"
  | "timeout"
  | "request_in_progress"
  | "network"
  | "unknown";

/** `busy`: a change for this card is still on its way, so nothing was sent. */
export type EditResult = "sent" | "same" | "busy";

export type Notice =
  | { id: number; kind: "moved"; ref: string; to: Status; undo: (() => EditResult) | null; until: number }
  | { id: number; kind: "undone"; ref: string; to: Status }
  | { id: number; kind: "failed"; ref: string; failure: EditFailure; retry: (() => void) | null }
  | { id: number; kind: "message"; title: string; detail: string | null; failed: boolean; retry: (() => void) | null };

export const UNDO_MS = 10_000;

const pending = new Map<string, Pending>();
/** Server answers to our own writes, used until a refetch brings something at least as new. */
const confirmed = new Map<string, BoardIssue>();
/** The newest copy of each card any screen has shown; the `s` shortcut edits from it. */
const known = new Map<string, BoardIssue>();
let notice: Notice | null = null;
let noticeSeq = 0;
let version = 0;
const listeners = new Set<() => void>();

function bump() {
  version++;
  listeners.forEach((l) => l());
}

function subscribe(l: () => void) {
  listeners.add(l);
  return () => {
    listeners.delete(l);
  };
}

const getVersion = () => version;

function freshness(i: BoardIssue): number {
  return Math.max(Date.parse(i.updatedAt), i.boardUpdatedAt ? Date.parse(i.boardUpdatedAt) : 0);
}

export const isClosedStatus = (s: Status) => s === "done" || s === "cancelled";

function categoryOf(s: Status): BoardIssue["category"] {
  return s === "todo" ? "todo" : s === "in_progress" || s === "in_review" ? "in_progress" : "done";
}

/**
 * Our write answer wins only over an older server copy (a refetch that left before the write). A copy at
 * least as new already holds the write, plus anything that does not move the timestamps (sprint, linked
 * PRs, the PR-driven status), so it is shown instead. Answers are kept, never dropped here: lists that
 * refetch later still need them, and this runs during render.
 */
function merge<T extends BoardIssue>(issue: T): T {
  const mine = confirmed.get(issue.id);
  let out: T = issue;
  if (mine && freshness(mine) > freshness(issue)) out = { ...issue, ...mine };
  // Every pending change shows at once, GitHub closes/reopens included; the failure path clears pending so
  // the card falls back to the server copy.
  const p = pending.get(issue.id);
  if (p) {
    out = { ...out, ...p.change };
    if (p.change.status)
      out = { ...out, category: categoryOf(p.change.status), state: isClosedStatus(p.change.status) ? "closed" : "open" };
  }
  return out;
}

function remember(issues: BoardIssue[]) {
  for (const i of issues) known.set(i.id, i);
}

/** The list as it should be shown: our confirmed writes and the ones still on their way laid over it. */
export function useEditedIssues(issues: BoardIssue[] | null): BoardIssue[] | null {
  useSyncExternalStore(subscribe, getVersion, getVersion);
  if (!issues) return null;
  const out = issues.map(merge);
  remember(out);
  return out;
}

export function useEditedIssue<T extends BoardIssue>(issue: T | null): T | null {
  useSyncExternalStore(subscribe, getVersion, getVersion);
  if (!issue) return null;
  const out = merge(issue);
  known.set(out.id, out);
  return out;
}

export function useEditPhase(id: string): EditPhase | null {
  useSyncExternalStore(subscribe, getVersion, getVersion);
  return pending.get(id)?.phase ?? null;
}

export function useNotice(): Notice | null {
  useSyncExternalStore(subscribe, getVersion, getVersion);
  return notice;
}

export function dismissNotice(id: number) {
  if (notice?.id !== id) return;
  notice = null;
  bump();
}

export function knownIssue(id: string): BoardIssue | null {
  const i = known.get(id);
  return i ? merge(i) : null;
}

/** Ids this session has moved (in flight or confirmed), so a capped column can still show a card we just dropped. */
export function editedIds(): Set<string> {
  return new Set<string>([...pending.keys(), ...confirmed.keys()]);
}

type DistributiveOmit<T, K extends PropertyKey> = T extends unknown ? Omit<T, K> : never;

function show(n: DistributiveOmit<Notice, "id">) {
  notice = { ...n, id: ++noticeSeq };
  bump();
}

/** A result told in words (sprint planning), in the same single notice slot as card changes. */
export function showMessage(m: { title: string; detail?: string | null; failed?: boolean; retry?: (() => void) | null }) {
  show({ kind: "message", title: m.title, detail: m.detail ?? null, failed: m.failed ?? false, retry: m.retry ?? null });
}

type FailureInfo = {
  failure: EditFailure;
  /** GitHub may have acted, so the board is reloaded. */
  reload: boolean;
  /** How a retry is sent: under the same key (the first request may still finish), a new key, or not at all. */
  retry: "same" | "new" | null;
};

/**
 * A 504 or no answer leaves the key reserved, so a retry under it waits for the first request. A 502 is
 * stored under the key and would only be replayed, so its retry takes a new key; closing or reopening
 * twice does no harm.
 */
function failureOf(e: unknown): FailureInfo {
  if (!(e instanceof ApiError)) return { failure: "network", reload: true, retry: "same" };
  switch (e.code) {
    case "conflict":
      return { failure: e.code, reload: true, retry: null };
    case "field_disabled":
    case "repository_archived":
    case "github_write_not_granted":
    case "not_found":
      return { failure: e.code, reload: false, retry: null };
    case "github_unavailable":
      return e.status === 504
        ? { failure: "timeout", reload: true, retry: "same" }
        : { failure: "github_unavailable", reload: true, retry: "new" };
    case "request_in_progress":
      return { failure: "request_in_progress", reload: true, retry: "same" };
  }
  return e.status >= 500 ? { failure: "unknown", reload: true, retry: "new" } : { failure: "unknown", reload: false, retry: "new" };
}

function sameValue(issue: BoardIssue, change: BoardChange): boolean {
  return (
    (change.status === undefined || change.status === issue.status) &&
    (change.priority === undefined || change.priority === issue.priority) &&
    (change.size === undefined || change.size === issue.size)
  );
}

export function isEditing(id: string): boolean {
  return pending.has(id);
}

type Options = { undoOf?: Status };

/** Sends one change for `issue` (the copy on screen, so `boardUpdatedAt` is what the person saw). */
export function editIssue(issue: BoardIssue, change: BoardChange, opts: Options = {}): EditResult {
  if (pending.has(issue.id)) return "busy";
  if (sameValue(issue, change)) return "same";
  const status = change.status;
  const phase: EditPhase =
    status && isClosedStatus(status) ? "closing" : status && issue.state === "closed" ? "reopening" : "saving";
  const req: BoardChangeRequest = { ...change, expectedUpdatedAt: issue.boardUpdatedAt };
  send(issue, change, req, newIdempotencyKey(), phase, opts);
  return "sent";
}

function send(issue: BoardIssue, change: BoardChange, req: BoardChangeRequest, key: string, phase: EditPhase, opts: Options) {
  const ref = `${issue.repository.name} #${issue.number}`;
  pending.set(issue.id, { change, phase });
  if (notice?.kind === "failed" && notice.ref === ref) notice = null;
  bump();
  changeBoard(issue.id, req, key).then(
    (saved) => {
      pending.delete(issue.id);
      confirmed.set(issue.id, saved);
      known.set(issue.id, saved);
      if (opts.undoOf) show({ kind: "undone", ref, to: saved.status });
      else if (phase === "closing")
        show({
          kind: "moved",
          ref,
          to: saved.status,
          until: Date.now() + UNDO_MS,
          // The card may have been edited since (priority in the panel), so undo starts from its newest copy.
          undo: () => editIssue(knownIssue(saved.id) ?? saved, { status: issue.status }, { undoOf: saved.status }),
        });
      else bump();
      window.dispatchEvent(new Event(ISSUES_CHANGED_EVENT));
    },
    (e: unknown) => {
      pending.delete(issue.id);
      const { failure, reload, retry } = failureOf(e);
      show({
        kind: "failed",
        ref,
        failure,
        retry: retry
          ? () => {
              if (!pending.has(issue.id)) send(issue, change, req, retry === "same" ? key : newIdempotencyKey(), phase, opts);
            }
          : null,
      });
      if (reload) window.dispatchEvent(new Event(ISSUES_CHANGED_EVENT));
    },
  );
}
