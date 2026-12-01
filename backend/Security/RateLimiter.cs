namespace argus.Server.Security;

/// <summary>
/// In-process sliding-window rate limiting with the contract bucket numbers.
/// This is deliberately per-process and in-memory; that residual limit is
/// documented behaviour, not an oversight.
/// </summary>
public sealed class RateLimiter
{
    private static readonly TimeSpan _window = TimeSpan.FromMinutes(15);
    private const int SweepThreshold = 1024;

    private readonly object _gate = new();
    private readonly Dictionary<string, Queue<DateTime>> _buckets = new(StringComparer.Ordinal);

    public bool CheckIp(string ip) => Check($"ip:{ip}", 120);

    /// <summary>
    /// Finance workspace traffic has its own bucket so ordinary navigation does
    /// not consume the login/auth brute-force budget. The limit leaves room for
    /// manually reviewing a large statement, where one row can take several
    /// requests (skip, override, tag changes, or a group decision), while still
    /// bounding scripted abuse.
    /// </summary>
    public bool CheckFinanceIp(string ip) => Check($"finance_ip:{ip}", 1000);

    /// <summary>Transaction bulk preparation is twenty requests per customer per window.</summary>
    public bool CheckTransactionPreparation(Guid customerId) =>
        Check($"transaction_prepare:{customerId:N}", 20);

    /// <summary>Report reads are 120 requests per customer per window.</summary>
    public bool CheckReportRead(Guid customerId) =>
        Check($"report_read:{customerId:N}", 120);

    /// <summary>Budget comparison reads have their own 120-per-customer bucket.</summary>
    public bool CheckBudgetRead(Guid customerId) =>
        Check($"budget_read:{customerId:N}", 120);

    /// <summary>Salary previews and mutations are 30 requests per customer per window.</summary>
    public bool CheckSalaryMutation(Guid customerId) =>
        Check($"salary_mutation:{customerId:N}", 30);

    /// <summary>
    /// Inspect/prepare is sixty requests per customer per window. Parser
    /// concurrency and the file/row/page bounds remain the expensive-operation
    /// controls; this bucket only bounds repeated uploads by one customer.
    /// </summary>
    public bool CheckImportCustomer(Guid customerId) =>
        Check($"import_customer:{customerId:N}", 60);

    public bool CheckEmail(string canonicalEmail) =>
        Check($"email:{canonicalEmail}", 5) && Check("email_global", 60);

    public bool CheckLogin(string loginKey) =>
        Check($"login:{loginKey}", 10) && Check("login_global", 60);

    public bool CheckResetRequest(string resetKey) =>
        Check($"reset_request:{resetKey}", 5) && Check("reset_request_global", 60);

    public bool CheckVerifyToken(string tokenHash) => Check($"verify_token:{tokenHash}", 10);

    public bool CheckResetConsume(string tokenHash) => Check($"reset_consume:{tokenHash}", 10);

    private bool Check(string bucket, int limit)
    {
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            if (_buckets.Count > SweepThreshold)
            {
                Sweep(now);
            }

            if (!_buckets.TryGetValue(bucket, out var timestamps))
            {
                timestamps = new Queue<DateTime>();
                _buckets[bucket] = timestamps;
            }

            while (timestamps.Count > 0 && now - timestamps.Peek() > _window)
            {
                timestamps.Dequeue();
            }

            if (timestamps.Count >= limit)
            {
                return false;
            }

            timestamps.Enqueue(now);
            return true;
        }
    }

    /// <summary>Test-only reset so one test's abuse budget does not leak into another.</summary>
    internal void ResetForTests()
    {
        lock (_gate)
        {
            _buckets.Clear();
        }
    }

    private void Sweep(DateTime now)
    {
        var stale = _buckets.Where(entry => entry.Value.Count == 0 || now - entry.Value.Peek() > _window).Select(entry => entry.Key).ToList();
        foreach (string? key in stale)
        {
            _buckets.Remove(key);
        }
    }
}
