import {
  parseReportingState,
  reportingSearchParams,
  type ReportingState,
} from "@/lib/reporting-state";

export function periodValue({ mode, preset, month, start, end, cycleStartId }: ReportingState) {
  const params = reportingSearchParams({
    view: "overview",
    mode,
    preset,
    month,
    start,
    end,
    cycleStartId,
  });
  params.set("mode", mode);
  return params.toString();
}

export function savedPeriod(value: string | undefined, starts: { id: string }[] | null) {
  if (!value || value.length > 128) return null;
  const { state, error } = parseReportingState(Object.fromEntries(new URLSearchParams(value)));
  // Only canonical, period-only values may influence a report.
  if (error || periodValue(state) !== value) return null;
  const { mode, preset, month, start, end, cycleStartId } = state;
  if (
    mode === "salary_cycle" &&
    starts &&
    (!starts.length || (cycleStartId && !starts.some((item) => item.id === cycleStartId)))
  )
    return null;
  return { mode, preset, month, start, end, cycleStartId };
}
