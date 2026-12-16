"use client";

import { endSessionAction } from "@/lib/server/account-actions";
import { announceSessionChange, SESSION_CHANGE_SIGNAL } from "@/lib/session-change-signal";

export default function SessionLogoutForm({ buttonClassName }: { buttonClassName: string }) {
  return (
    <form
      action={endSessionAction}
      onSubmit={() => announceSessionChange(SESSION_CHANGE_SIGNAL.invalidated)}
    >
      <button className={buttonClassName} type="submit">
        Log out
      </button>
    </form>
  );
}
