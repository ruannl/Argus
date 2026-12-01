using argus.Server.Reporting;

namespace argus.Server.Budgets;

public sealed record BudgetQueryRequest(ReportPeriodRequest? Period, int CoveragePage);

public sealed record BudgetReportResponse(string Status,
                                          BudgetSnapshot Plan,
                                          string AsOf,
                                          string Today,
                                          string TimeZone,
                                          string? RejectionReason,
                                          BudgetComparisonResponse? Comparison);

public sealed record BudgetComparisonResponse(BudgetPeriodResponse Period,
                                              string Scope,
                                              ReportCoverageResponse Coverage,
                                              string ImportedRowCount,
                                              string VisibleRowCount,
                                              string IncludedRowCount,
                                              BudgetPlannedRowResponse[] PlannedRows,
                                              BudgetPlannedTotalResponse PlannedTotal,
                                              BudgetUnplannedRowResponse[] UnplannedExpenseRows,
                                              BudgetUnplannedTotalResponse UnplannedExpenseTotal,
                                              BudgetUncategorisedResponse Uncategorised);

public sealed record BudgetPeriodResponse(string Mode,
                                          string? Preset,
                                          string MatchedPeriodLabel,
                                          string StartDate,
                                          string EndDate,
                                          bool IsPartial,
                                          bool IsOpenSalaryCycle,
                                          bool IsFuture,
                                          bool ExtendsBeyondToday,
                                          Guid? CycleStartId);

public sealed record BudgetFlowResponse(string Count,
                                         string MoneyOut,
                                         string MoneyIn,
                                         string NetSpending);

public sealed record BudgetPlannedRowResponse(Guid CategoryId,
                                              string PlannedAmount,
                                              BudgetFlowResponse Actual,
                                              BudgetFlowResponse Suggestions,
                                              string Difference,
                                              ReportFilterDescriptor ActualFilter,
                                              ReportFilterDescriptor SuggestionFilter);

public sealed record BudgetPlannedTotalResponse(string PlannedAmount,
                                                BudgetFlowResponse Actual,
                                                string Difference);

public sealed record BudgetUnplannedRowResponse(Guid CategoryId,
                                                BudgetFlowResponse Actual,
                                                BudgetFlowResponse Suggestions,
                                                ReportFilterDescriptor ActualFilter,
                                                ReportFilterDescriptor SuggestionFilter);

public sealed record BudgetUnplannedTotalResponse(BudgetFlowResponse Actual,
                                                  BudgetFlowResponse Suggestions);

public sealed record BudgetUncategorisedResponse(BudgetFlowResponse Recorded,
                                                 ReportFilterDescriptor? Filter);
