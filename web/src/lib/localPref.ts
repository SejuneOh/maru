"use client";

import { useCallback, useEffect, useLayoutEffect, useState } from "react";

// Read the stored value before the browser paints, so a component that mounts after its data (e.g. the
// board columns) never flashes the fallback first. Falls back to useEffect on the server render.
const useIsoLayoutEffect = typeof window === "undefined" ? useEffect : useLayoutEffect;

/**
 * A small view preference kept in this browser's localStorage. The prerendered page and the first client
 * render use `fallback`; the stored value is read before the first paint. Values outside `allowed` fall back.
 * Blocked storage leaves the preference working for the session only.
 */
export function useLocalPref<T extends string>(key: string, fallback: T, allowed: readonly T[]): [T, (v: T) => void] {
  const [value, setValue] = useState<T>(fallback);
  useIsoLayoutEffect(() => {
    let stored: string | null = null;
    try {
      stored = localStorage.getItem(key);
    } catch {
      /* storage unavailable */
    }
    if (stored !== null && (allowed as readonly string[]).includes(stored)) setValue(stored as T);
    // `allowed` is a constant list at every call site, so only `key` drives a re-read.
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
