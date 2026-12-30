using System.Globalization;
using System.Text.Json;
using argus.Server.Reporting;
using Microsoft.Extensions.Primitives;

namespace argus.Server.Budgets;

public sealed record CategoryPatchRequest(string DisplayName, string Kind, bool ConfirmKindChange);

/// <summary>
/// Strict parsers for the budget and extended category bodies. They enforce the
/// actual-read byte cap, exact members, JSON types, duplicate-free objects and
/// canonical ids/amounts/revisions before any store call.
/// </summary>
public static class BudgetJson
{
    public static async Task<(byte[]? Body, bool TooLarge)> ReadBoundedBodyAsync(HttpRequest request,
                                                                                  CancellationToken cancellationToken)
    {
        if (request.ContentLength is > BudgetLimits.BodyBytes)
        {
            return (null, true);
        }

        using var output = new MemoryStream();
        byte[] buffer = new byte[8 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (output.Length + read > BudgetLimits.BodyBytes)
            {
                return (null, true);
            }

            output.Write(buffer, 0, read);
        }

        return (output.ToArray(), false);
    }

    public static bool TryParseQuery(ReadOnlySpan<byte> body,
                                     out BudgetQueryRequest? request,
                                     out string? error)
    {
        request = new BudgetQueryRequest(null, 1);
        error = BudgetErrorCodes.InvalidRequest;
        if (body.IsEmpty)
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(body.ToArray());
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !TryReadProperties(document.RootElement, out List<JsonProperty> rootProperties))
            {
                return false;
            }

            bool periodSeen = false;
            JsonElement? periodElement = null;
            int coveragePage = 1;
            foreach (JsonProperty property in rootProperties)
            {
                switch (property.Name)
                {
                    case "period":
                        if (periodSeen)
                        {
                            return false;
                        }
                        periodSeen = true;
                        if (property.Value.ValueKind != JsonValueKind.Object)
                        {
                            return false;
                        }
                        periodElement = property.Value;
                        break;
                    case "coverage_page":
                        if (property.Value.ValueKind != JsonValueKind.Number ||
                            !property.Value.TryGetInt32(out coveragePage) ||
                            coveragePage is < 1 or > 100000)
                        {
                            return false;
                        }
                        break;
                    default:
                        return false;
                }
            }

            ReportPeriodRequest? period = null;
            if (periodElement is not null && !TryParseBudgetPeriod(periodElement.Value, out period))
            {
                return false;
            }

            request = new BudgetQueryRequest(period, coveragePage);
            error = null;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryParseBudgetPeriod(JsonElement element, out ReportPeriodRequest? period)
    {
        period = null;
        if (element.ValueKind != JsonValueKind.Object ||
            !TryReadProperties(element, out List<JsonProperty> properties))
        {
            return false;
        }

        string? mode = null;
        var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty property in properties)
        {
            members[property.Name] = property.Value;
        }

        if (!members.TryGetValue("mode", out JsonElement modeElement) ||
            modeElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        mode = modeElement.GetString();

        if (string.Equals(mode, "salary_cycle", StringComparison.Ordinal))
        {
            if (!OnlyMembers(members, "mode", "cycle_start_id"))
            {
                return false;
            }

            Guid? cycleStartId = null;
            if (members.TryGetValue("cycle_start_id", out JsonElement cycleElement))
            {
                if (cycleElement.ValueKind == JsonValueKind.String &&
                    TryCanonicalGuid(cycleElement.GetString(), out Guid id))
                {
                    cycleStartId = id;
                }
                else
                {
                    return false;
                }
            }

            period = new ReportPeriodRequest("salary_cycle", null, null, null, null, cycleStartId);
            return true;
        }

        if (string.Equals(mode, "calendar", StringComparison.Ordinal))
        {
            if (!OnlyMembers(members, "mode", "preset", "month") ||
                !members.TryGetValue("preset", out JsonElement presetElement) ||
                presetElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            string? preset = presetElement.GetString();
            string? month = null;
            if (members.TryGetValue("month", out JsonElement monthElement))
            {
                if (monthElement.ValueKind != JsonValueKind.String)
                {
                    return false;
                }
                month = monthElement.GetString();
            }

            switch (preset)
            {
                case "month_to_date":
                case "previous_month":
                case "last_three_months":
                case "last_six_months":
                case "last_twelve_months":
                    if (month is not null)
                    {
                        return false;
                    }
                    break;
                case "month":
                    if (month is null || !IsCalendarMonth(month))
                    {
                        return false;
                    }
                    break;
                default:
                    return false;
            }

            period = new ReportPeriodRequest("calendar", preset, month, null, null, null);
            return true;
        }

        if (string.Equals(mode, "custom", StringComparison.Ordinal))
        {
            if (!OnlyMembers(members, "mode", "start_date", "end_date") ||
                !members.TryGetValue("start_date", out JsonElement startElement) ||
                !members.TryGetValue("end_date", out JsonElement endElement) ||
                startElement.ValueKind != JsonValueKind.String ||
                endElement.ValueKind != JsonValueKind.String ||
                !IsIsoDate(startElement.GetString(), out DateOnly start) ||
                !IsIsoDate(endElement.GetString(), out DateOnly end) ||
                start > end)
            {
                return false;
            }

            period = new ReportPeriodRequest("custom", null, null, startElement.GetString(), endElement.GetString(), null);
            return true;
        }

        return false;
    }

    private static bool OnlyMembers(Dictionary<string, JsonElement> members, params string[] allowed)
    {
        foreach (string name in members.Keys)
        {
            if (!allowed.Contains(name, StringComparer.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsIsoDate(string? value, out DateOnly date)
    {
        date = default;
        return value is { Length: 10 } &&
               DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static bool IsCalendarMonth(string value) =>
        value.Length == 7 &&
        DateOnly.TryParseExact(value + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    public static bool TryParsePatch(ReadOnlySpan<byte> body,
                                     out BudgetPatchRequest? request,
                                     out string? error)
    {
        request = null;
        error = BudgetErrorCodes.InvalidRequest;
        if (body.IsEmpty)
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(body.ToArray());
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !TryReadProperties(document.RootElement, out List<JsonProperty> rootProperties))
            {
                return false;
            }

            JsonElement? revisionElement = null;
            JsonElement? changesElement = null;
            foreach (JsonProperty property in rootProperties)
            {
                switch (property.Name)
                {
                    case "expected_revision":
                        if (revisionElement is not null || property.Value.ValueKind != JsonValueKind.String)
                        {
                            return false;
                        }
                        revisionElement = property.Value;
                        break;
                    case "changes":
                        if (changesElement is not null || property.Value.ValueKind != JsonValueKind.Array)
                        {
                            return false;
                        }
                        changesElement = property.Value;
                        break;
                    default:
                        return false;
                }
            }

            if (revisionElement is null ||
                changesElement is null ||
                !BudgetRevisions.TryParseExpected(revisionElement.Value.GetString(), out long expectedRevision))
            {
                return false;
            }

            var changes = new List<BudgetChange>();
            var categoryIds = new HashSet<Guid>();
            foreach (JsonElement item in changesElement.Value.EnumerateArray())
            {
                if (changes.Count >= BudgetLimits.MaxChanges ||
                    item.ValueKind != JsonValueKind.Object ||
                    !TryReadProperties(item, out List<JsonProperty> itemProperties))
                {
                    return false;
                }

                JsonElement? categoryElement = null;
                JsonElement? amountElement = null;
                foreach (JsonProperty property in itemProperties)
                {
                    switch (property.Name)
                    {
                        case "category_id":
                            if (categoryElement is not null || property.Value.ValueKind != JsonValueKind.String)
                            {
                                return false;
                            }
                            categoryElement = property.Value;
                            break;
                        case "planned_amount":
                            if (amountElement is not null ||
                                property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                            {
                                return false;
                            }
                            amountElement = property.Value;
                            break;
                        default:
                            return false;
                    }
                }

                if (categoryElement is null ||
                    amountElement is null ||
                    !TryCanonicalGuid(categoryElement.Value.GetString(), out Guid categoryId) ||
                    !categoryIds.Add(categoryId))
                {
                    return false;
                }

                if (amountElement.Value.ValueKind == JsonValueKind.Null)
                {
                    changes.Add(new BudgetChange(categoryId, null));
                }
                else if (amountElement.Value.ValueKind == JsonValueKind.String &&
                         BudgetMoney.TryParse(amountElement.Value.GetString(), out decimal amount))
                {
                    changes.Add(new BudgetChange(categoryId, amount));
                }
                else
                {
                    return false;
                }
            }

            if (changes.Count == 0)
            {
                return false;
            }

            request = new BudgetPatchRequest(expectedRevision, changes);
            error = null;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool TryParseCategoryPatch(ReadOnlySpan<byte> body,
                                             out CategoryPatchRequest? request,
                                             out string? error)
    {
        request = null;
        error = BudgetErrorCodes.InvalidRequest;
        if (body.IsEmpty)
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(body.ToArray());
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !TryReadProperties(document.RootElement, out List<JsonProperty> rootProperties))
            {
                return false;
            }

            string? displayName = null;
            string? kind = null;
            bool confirmKindChange = false;
            foreach (JsonProperty property in rootProperties)
            {
                switch (property.Name)
                {
                    case "display_name":
                        if (displayName is not null || property.Value.ValueKind != JsonValueKind.String)
                        {
                            return false;
                        }
                        displayName = property.Value.GetString();
                        break;
                    case "kind":
                        if (kind is not null || property.Value.ValueKind != JsonValueKind.String)
                        {
                            return false;
                        }
                        kind = property.Value.GetString();
                        break;
                    case "confirm_kind_change":
                        if (property.Value.ValueKind == JsonValueKind.True)
                        {
                            confirmKindChange = true;
                        }
                        else if (property.Value.ValueKind is not (JsonValueKind.False or JsonValueKind.Null))
                        {
                            return false;
                        }
                        break;
                    default:
                        return false;
                }
            }

            if (displayName is null || kind is null)
            {
                return false;
            }

            request = new CategoryPatchRequest(displayName, kind, confirmKindChange);
            error = null;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool TryParseImpactHeader(StringValues values,
                                            Guid categoryId,
                                            out BudgetImpactRequest request,
                                            out string? error)
    {
        request = BudgetImpactRequest.Absent;
        error = null;
        if (values.Count == 0)
        {
            return true;
        }

        if (values.Count != 1 || values[0] is not { } header || header.Length is < 1 or > 64)
        {
            error = BudgetErrorCodes.InvalidRequest;
            return false;
        }

        int colon = header.IndexOf(':');
        if (colon <= 0 || colon != header.LastIndexOf(':'))
        {
            error = BudgetErrorCodes.InvalidRequest;
            return false;
        }

        string idText = header[..colon];
        string revisionText = header[(colon + 1)..];
        if (!TryCanonicalGuid(idText, out Guid headerCategoryId) || headerCategoryId != categoryId)
        {
            error = BudgetErrorCodes.InvalidRequest;
            return false;
        }

        long? revision = null;
        if (!string.Equals(revisionText, "none", StringComparison.Ordinal))
        {
            if (!BudgetRevisions.TryParsePositive(revisionText, out long positiveRevision))
            {
                error = BudgetErrorCodes.InvalidRequest;
                return false;
            }
            revision = positiveRevision;
        }

        request = new BudgetImpactRequest(true, new BudgetImpactConfirmation(headerCategoryId, revision));
        return true;
    }

    public static string Confirmation(Guid categoryId, long? revision) =>
        string.Concat(categoryId.ToString("D"), ":", revision is null ? "none" : BudgetRevisions.Format(revision.Value));

    private static bool TryReadProperties(JsonElement element, out List<JsonProperty> properties)
    {
        properties = [];
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!seen.Add(property.Name))
            {
                return false;
            }
            properties.Add(property);
        }

        return true;
    }

    private static bool TryCanonicalGuid(string? text, out Guid id)
    {
        id = Guid.Empty;
        if (string.IsNullOrEmpty(text) ||
            !Guid.TryParse(text, out id) ||
            id == Guid.Empty)
        {
            return false;
        }

        return string.Equals(text, id.ToString("D"), StringComparison.Ordinal);
    }
}
