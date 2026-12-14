export const SESSION_CHANGE_CHANNEL = "argus-session-change";
export const SESSION_CHANGE_EVENT = "argus:session-change";
export const SESSION_CHANGE_SIGNAL = {
  invalidated: "session-invalidated",
  established: "session-established",
} as const;

export type SessionChangeSignal =
  (typeof SESSION_CHANGE_SIGNAL)[keyof typeof SESSION_CHANGE_SIGNAL];

export function isSessionChangeSignal(value: unknown): value is SessionChangeSignal {
  return value === SESSION_CHANGE_SIGNAL.invalidated || value === SESSION_CHANGE_SIGNAL.established;
}

export function announceSessionChange(signal: SessionChangeSignal): void {
  if (typeof window === "undefined") return;

  if (typeof BroadcastChannel === "function") {
    try {
      const channel = new BroadcastChannel(SESSION_CHANGE_CHANNEL);
      channel.postMessage(signal);
      channel.close();
      return;
    } catch {
      // A browser that cannot open the channel still invalidates this page.
    }
  }

  window.dispatchEvent(new CustomEvent(SESSION_CHANGE_EVENT, { detail: signal }));
}
