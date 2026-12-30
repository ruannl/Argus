namespace argus.Server.OperationalHealth;

/// <summary>Closed registry for the separately built frontend's private wire protocol.</summary>
internal static class OperationalHealthOperations
{
    public const int WireVersion = 1;

    private static readonly HashSet<string> _calls = new(StringComparer.Ordinal)
    {
        "account.current", "account.login", "account.logout", "account.register", "account.verify",
        "account.resend_verification", "account.request_password_reset", "account.reset_password",
        "accounts.list", "accounts.create", "accounts.update", "accounts.archive", "accounts.restore",
        "aliases.list", "aliases.create", "aliases.update", "aliases.delete",
        "suggestion_exclusions.list", "suggestion_exclusions.create", "suggestion_exclusions.update", "suggestion_exclusions.delete",
        "budgets.current", "budgets.update", "budgets.query", "budgets.category_impact",
        "categories.list", "categories.create", "categories.update", "categories.archive", "categories.restore", "categories.delete",
        "category_groups.list", "category_groups.create", "category_groups.rename", "category_groups.delete", "category_groups.set_membership", "category_groups.apply_suggested",
        "goals.list", "goals.current", "goals.create", "goals.update", "goals.archive", "goals.restore",
        "goals.list_entries", "goals.append_entry", "goals.reverse_entry",
        "imports.inspect", "imports.prepare", "imports.list_reviews", "imports.get_review", "imports.query_review", "imports.review_ownership",
        "imports.update_review", "imports.refresh_review", "imports.commit", "imports.abandon", "imports.list_history",
        "imports.current", "imports.hide", "imports.restore", "imports.delete",
        "merchant_tags.list", "merchant_tags.create", "merchant_tags.update", "merchant_tags.archive", "merchant_tags.restore", "merchant_tags.delete",
        "reports.query", "salary_cycles.list", "salary_cycles.preview", "salary_cycles.confirm", "salary_cycles.remove",
        "transactions.query", "transactions.health", "transactions.current", "transactions.update", "transactions.prepare_operation", "transactions.operation_status",
        "transactions.apply_operation", "transactions.abandon_operation",
    };

    private static readonly HashSet<string> _operations = new(StringComparer.Ordinal)
    {
        "action.account.login", "action.account.logout", "action.account.register", "action.account.verify",
        "action.account.resend_verification", "action.account.request_password_reset", "action.account.reset_password",
        "action.accounts.create", "action.accounts.rename", "action.accounts.set_institution", "action.accounts.archive", "action.accounts.restore",
        "action.aliases.create", "action.aliases.update", "action.aliases.delete",
        "action.suggestion_exclusions.create", "action.suggestion_exclusions.update", "action.suggestion_exclusions.delete",
        "action.budgets.read", "action.budgets.save",
        "action.categories.create", "action.categories.update", "action.categories.archive", "action.categories.restore", "action.categories.delete",
        "action.categories.budget_impact",
        "action.category_groups.reload", "action.category_groups.create", "action.category_groups.rename", "action.category_groups.delete",
        "action.category_groups.set_membership", "action.category_groups.apply_suggested",
        "action.goals.create", "action.goals.update", "action.goals.append_entry", "action.goals.reverse_entry", "action.goals.archive",
        "action.goals.restore", "action.goals.load", "action.goals.load_entries",
        "action.imports.update_review", "action.imports.query_review", "action.imports.refresh_review", "action.imports.commit", "action.imports.abandon",
        "action.imports.set_visibility", "action.imports.delete",
        "action.merchant_tags.create", "action.merchant_tags.update", "action.merchant_tags.archive", "action.merchant_tags.restore", "action.merchant_tags.delete",
        "action.reports.load", "action.salary_cycles.load", "action.salary_cycles.preview", "action.salary_cycles.confirm", "action.salary_cycles.remove",
        "action.transactions.query", "action.transactions.load", "action.transactions.load_operation", "action.transactions.save",
        "action.transactions.prepare", "action.transactions.apply", "action.transactions.abandon",
        "page.admin.data", "page.budgets.data", "page.goals.data", "page.goal.data", "page.home.data", "page.category.data",
        "page.merchant_tag.data", "page.untagged.data", "page.salary_cycles.data", "page.comparison.data",
        "page.imports.data", "page.statement.data", "page.import_review.data", "page.settings.data",
        "page.transactions.data", "page.transaction.data", "page.login.data", "page.reset.data", "page.verify.data",
        "route.auth.get", "route.auth.post", "route.imports.upload",
    };

    private static readonly HashSet<string> _frameworkRoutes = new(StringComparer.Ordinal)
    {
        "admin", "budgets", "goals", "goal", "home", "category", "merchant_tag", "untagged", "salary_cycles", "comparison",
        "imports", "statement", "import_review", "upload", "settings", "transactions", "transaction", "login", "reset", "verify", "auth",
    };

    internal static bool FrontendAccepts(string? boundary, string operation) =>
        boundary switch
        {
            OperationalHealthNames.BoundaryFrontendOperation => _operations.Contains(operation),
            OperationalHealthNames.BoundaryFrontendCall => _calls.Contains(operation),
            OperationalHealthNames.BoundaryHttpProbe => operation == "health.http",
            OperationalHealthNames.BoundaryFrontendDiagnostic => IsFrameworkDiagnostic(operation),
            _ => false,
        };

    private static bool IsFrameworkDiagnostic(string operation)
    {
        string[] parts = operation.Split('.', 3);

        return parts.Length == 3 && parts[0] == "framework" &&
            parts[1] is "render" or "route" or "action" or "proxy" && _frameworkRoutes.Contains(parts[2]);
    }

    internal static bool FrontendCategoryFits(string? boundary, string? outcome, string? category) =>
        (boundary, outcome, category) switch
        {
            (OperationalHealthNames.BoundaryFrontendDiagnostic, OperationalHealthNames.OutcomeSystemFailure, "runtime") => true,
            (OperationalHealthNames.BoundaryHttpProbe, OperationalHealthNames.OutcomeSuccess, null) => true,
            (OperationalHealthNames.BoundaryHttpProbe, OperationalHealthNames.OutcomeSystemFailure, "probe_failed") => true,
            (OperationalHealthNames.BoundaryFrontendOperation or OperationalHealthNames.BoundaryFrontendCall,
                OperationalHealthNames.OutcomeSuccess or OperationalHealthNames.OutcomeCancelled or OperationalHealthNames.OutcomeUnknownCompletion, null) => true,
            (OperationalHealthNames.BoundaryFrontendOperation or OperationalHealthNames.BoundaryFrontendCall,
                OperationalHealthNames.OutcomeExpectedRefusal, "access" or "validation" or "lifecycle" or "rate_limit") => true,
            (OperationalHealthNames.BoundaryFrontendOperation, OperationalHealthNames.OutcomeSystemFailure,
                "runtime" or "upstream" or "transport" or "invalid_response") => true,
            (OperationalHealthNames.BoundaryFrontendCall, OperationalHealthNames.OutcomeSystemFailure, "transport" or "runtime" or "invalid_response" or "upstream") => true,
            _ => false,
        };
}
