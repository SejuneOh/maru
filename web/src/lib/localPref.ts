"use client";

import { useCallback, useEffect, useState } from "react";

/**
 * A small view preference kept in this browser's localStorage. The prerendered page and the first client
 * render use `fallback`; the stored value is read after mount. Values outside `allowed` fall back.
 * Blocked storage leaves the preference working for the session only.
 */
export function useLocalPref<T extends string>(key: string, fallback: T, allowed: readonly T[]): [T, (v: T) => void] {
  const [value, setValue] = useState<T>(fallback);
  useEffect(() => {
    let stored: string | null = null;
    try {
      stored = localStorage.getItem(key);
    } catch {
      /* storage unavailable */
    }
    if (stored !== null && (allowed as readonly string[]).includes(stored)) setValue(stored as T);
    // `allowed` is a constant list at every call site; re-reading on its identity would loop.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key]);
  const set = useCallback(
    (v: T) => {
      setValue(v);
      try {
        localStorage.setItem(key, v);
      } catch {
        /* storage unavailable */
      }
    },
    [key],
  );
  return [value, set];
}
