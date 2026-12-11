/**
 * Visual status indicator for the Settings management rows. The icon is the
 * only visible status text, so it always carries an accessible name.
 */
export default function StatusIcon({ active }: { active: boolean }) {
  return (
    <span
      aria-label={active ? "Active" : "Inactive"}
      className={`inline-flex items-center justify-center ${
        active ? "text-status-active" : "text-status-inactive"
      }`}
      role="img"
    >
      <svg
        aria-hidden="true"
        className="h-5 w-5"
        fill="none"
        stroke="currentColor"
        strokeLinecap="round"
        strokeLinejoin="round"
        strokeWidth="1.8"
        viewBox="0 0 24 24"
      >
        <circle cx="12" cy="12" r="9" />
        {active ? (
          <path d="m8.4 12.3 2.4 2.4 4.8-5" />
        ) : (
          <path d="m9.2 9.2 5.6 5.6m0-5.6-5.6 5.6" />
        )}
      </svg>
    </span>
  );
}
