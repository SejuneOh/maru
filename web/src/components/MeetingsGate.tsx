"use client";

import Link from "next/link";
import { createContext, useCallback, useContext, useState } from "react";
import { Empty, ErrorBox, Loading } from "@/components/Feedback";
import { PageHeader } from "@/components/ui";
import { useT } from "@/lib/i18n";
import { useMe } from "@/lib/me";
import type { Me } from "@/lib/types";

const MeetingsOffContext = createContext<() => void>(() => {});

/** Call when a write answers 409 `meetings_disabled`: the gate then shows the off notice and reloads `/api/me`. */
export function useMeetingsOff(): () => void {
  return useContext(MeetingsOffContext);
}

/** Shows the meeting-note screens only while the company has them on, like the 주기 screen does for sprints. */
export function MeetingsGate({ children }: { children: React.ReactNode }) {
  const t = useT();
  const nt = t.notes;
  const me = useMe();
  /** The `/api/me` answer a write found stale; a newer answer decides again. */
  const [offFor, setOffFor] = useState<Me | null>(null);
  const { data, reload } = me;
  const turnedOff = useCallback(() => {
    setOffFor(data);
    reload();
  }, [data, reload]);

  if (!data)
    return (
      <div className="flex flex-col gap-4">
        <PageHeader meta={nt.meta} title={nt.title} />
        {me.error ? <ErrorBox error={me.error} /> : <Loading />}
      </div>
    );
  if (!data.settings.meetingsEnabled || offFor === data)
    return (
      <div className="flex max-w-[900px] flex-col gap-4">
        <PageHeader meta={nt.meta} title={nt.title} />
        <Empty>
          {nt.off}{" "}
          <Link href="/settings" className="link">
            {nt.toSettings}
          </Link>
        </Empty>
      </div>
    );
  return <MeetingsOffContext.Provider value={turnedOff}>{children}</MeetingsOffContext.Provider>;
}
