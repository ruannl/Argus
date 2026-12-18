/** Visible account label for filters and chips; institution distinguishes same-named accounts. */
export function accountFilterLabel(account: {
  display_name: string;
  institution: string | null;
}): string {
  return account.institution
    ? `${account.display_name} — ${account.institution}`
    : account.display_name;
}
