using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace argus.Server.Goals;

/// <summary>
/// Strict goal and ledger request parsing. Unknown and duplicate members,
/// wrong JSON types, numeric money/version values and invalid movement
/// combinations are rejected before any store call.
/// </summary>
public static partial class GoalRequestParser
{
    private const int MaxNoteLength = 200;

    [GeneratedRegex("[\\u0000-\\u001f\\u007f-\\u009f]", RegexOptions.CultureInvariant)]
    private static partial Regex ControlCharacters();

    public static bool TryParseCreate(string? body, out GoalCreateRequest? request)
    {
        request = null;
        if (!TryReadObject(body, out JsonDocument? document))
        {
            return false;
        }

        using (document)
        {
            if (!TryCollectMembers(document.RootElement,
                    required: ["id", "goal_kind", "name", "target_amount", "target_date"],
                    optional: ["opening"],
                    out Dictionary<string, JsonElement>? members))
            {
                return false;
            }

            if (!TryGuid(members["id"], out Guid id) ||
                !TryString(members["goal_kind"], out string? kind) ||
                !GoalKinds.IsValid(kind) ||
                !TryGoalName(members["name"], out string name) ||
                !TryTarget(members["target_amount"], out long targetCents) ||
                !TryOptionalDate(members["target_date"], out DateOnly? targetDate))
            {
                return false;
            }

            GoalOpening? opening = null;
            if (members.TryGetValue("opening", out JsonElement openingElement))
            {
                if (!TryOpening(openingElement, out opening) ||
                    (string.Equals(kind, GoalKinds.Reserve, StringComparison.Ordinal) && opening!.PaidCents != 0))
                {
                    return false;
                }
            }

            request = new GoalCreateRequest(id, kind!, name, targetCents, targetDate, opening);
            return true;
        }
    }

    public static bool TryParseUpdate(string? body, out GoalUpdateRequest? request)
    {
        request = null;
        if (!TryReadObject(body, out JsonDocument? document))
        {
            return false;
        }

        using (document)
        {
            if (!TryCollectMembers(document.RootElement,
                    required: ["name", "target_amount", "target_date", "expected_version"],
                    optional: [],
                    out Dictionary<string, JsonElement>? members) ||
                !TryGoalName(members["name"], out string name) ||
                !TryTarget(members["target_amount"], out long targetCents) ||
                !TryOptionalDate(members["target_date"], out DateOnly? targetDate) ||
                !TryRevision(members["expected_version"], out long expectedVersion))
            {
                return false;
            }

            request = new GoalUpdateRequest(name, targetCents, targetDate, expectedVersion);
            return true;
        }
    }

    public static bool TryParseLifecycle(string? body, out GoalLifecycleRequest? request)
    {
        request = null;
        if (!TryReadObject(body, out JsonDocument? document))
        {
            return false;
        }

        using (document)
        {
            if (!TryCollectMembers(document.RootElement, ["expected_version"], [], out Dictionary<string, JsonElement>? members) ||
                !TryRevision(members["expected_version"], out long expectedVersion))
            {
                return false;
            }

            request = new GoalLifecycleRequest(expectedVersion);
            return true;
        }
    }

    public static bool TryParseEntry(string? body, out GoalEntryCreateRequest? request)
    {
        request = null;
        if (!TryReadObject(body, out JsonDocument? document))
        {
            return false;
        }

        using (document)
        {
            if (!TryCollectMembers(document.RootElement,
                    required: ["id", "kind", "amount", "occurred_on", "expected_version"],
                    optional: ["source", "refund_retained", "note"],
                    out Dictionary<string, JsonElement>? members) ||
                !TryGuid(members["id"], out Guid id) ||
                !TryString(members["kind"], out string? kind) ||
                !GoalEntryKinds.IsValid(kind) ||
                kind == GoalEntryKinds.Reversal ||
                !TryMoney(members["amount"], out long amountCents) ||
                amountCents <= 0 ||
                !TryDate(members["occurred_on"], out DateOnly occurredOn) ||
                !TryRevision(members["expected_version"], out long expectedVersion) ||
                !TryNote(members, out string? note))
            {
                return false;
            }

            string? source = null;
            if (members.TryGetValue("source", out JsonElement sourceElement) && sourceElement.ValueKind != JsonValueKind.Null)
            {
                if (!TryString(sourceElement, out source) || !GoalEntrySources.IsValid(source))
                {
                    return false;
                }
            }

            bool? refundRetained = null;
            if (members.TryGetValue("refund_retained", out JsonElement retainedElement) &&
                retainedElement.ValueKind != JsonValueKind.Null)
            {
                if (retainedElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    return false;
                }
                refundRetained = retainedElement.GetBoolean();
            }

            if (string.Equals(kind, GoalEntryKinds.PaidCost, StringComparison.Ordinal))
            {
                if (source is null || refundRetained is not null)
                {
                    return false;
                }
            }
            else if (string.Equals(kind, GoalEntryKinds.Refund, StringComparison.Ordinal))
            {
                if (source is not null || refundRetained is null)
                {
                    return false;
                }
            }
            else if (source is not null || refundRetained is not null)
            {
                return false;
            }

            request = new GoalEntryCreateRequest(id, kind!, amountCents, source, refundRetained, occurredOn, note, expectedVersion);
            return true;
        }
    }

    public static bool TryParseReverse(string? body, out GoalReverseRequest? request)
    {
        request = null;
        if (!TryReadObject(body, out JsonDocument? document))
        {
            return false;
        }

        using (document)
        {
            if (!TryCollectMembers(document.RootElement,
                    required: ["id", "occurred_on", "expected_version"],
                    optional: ["note"],
                    out Dictionary<string, JsonElement>? members) ||
                !TryGuid(members["id"], out Guid id) ||
                !TryDate(members["occurred_on"], out DateOnly occurredOn) ||
                !TryRevision(members["expected_version"], out long expectedVersion) ||
                !TryNote(members, out string? note))
            {
                return false;
            }

            request = new GoalReverseRequest(id, occurredOn, note, expectedVersion);
            return true;
        }
    }

    private static bool TryReadObject(string? body, [NotNullWhen(true)] out JsonDocument? document)
    {
        document = null;
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                document.Dispose();
                document = null;
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryCollectMembers(JsonElement root,
                                          IReadOnlyList<string> required,
                                          IReadOnlyList<string> optional,
                                          out Dictionary<string, JsonElement> members)
    {
        members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var allowed = new HashSet<string>(required, StringComparer.Ordinal);
        allowed.UnionWith(optional);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (!allowed.Contains(property.Name) || !seen.Add(property.Name))
            {
                return false;
            }

            members[property.Name] = property.Value.Clone();
        }

        return required.All(members.ContainsKey);
    }

    private static bool TryOpening(JsonElement element, out GoalOpening? opening)
    {
        opening = null;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!seen.Add(property.Name) ||
                property.Name is not ("set_aside_amount" or "paid_amount" or "occurred_on"))
            {
                return false;
            }
            values[property.Name] = property.Value;
        }

        if (!values.TryGetValue("set_aside_amount", out JsonElement setAsideElement) ||
            !values.TryGetValue("paid_amount", out JsonElement paidElement) ||
            !values.TryGetValue("occurred_on", out JsonElement dateElement) ||
            !TryMoney(setAsideElement, out long setAsideCents) ||
            !TryMoney(paidElement, out long paidCents) ||
            !TryDate(dateElement, out DateOnly occurredOn))
        {
            return false;
        }

        opening = new GoalOpening(setAsideCents, paidCents, occurredOn);
        return true;
    }

    private static bool TryNote(Dictionary<string, JsonElement> members, out string? note)
    {
        note = null;
        if (!members.TryGetValue("note", out JsonElement element) || element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        string? raw = element.GetString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }
        if (ControlCharacters().IsMatch(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        if (trimmed.Length > MaxNoteLength)
        {
            return false;
        }

        note = trimmed;
        return true;
    }

    private static bool TryGuid(JsonElement element, out Guid value)
    {
        value = Guid.Empty;

        return element.ValueKind == JsonValueKind.String &&
               Guid.TryParse(element.GetString(), out value) &&
               value != Guid.Empty;
    }

    private static bool TryString(JsonElement element, out string? value)
    {
        value = element.ValueKind == JsonValueKind.String ? element.GetString() : null;

        return value is not null;
    }

    private static bool TryGoalName(JsonElement element, out string name)
    {
        name = string.Empty;
        string? raw = element.ValueKind == JsonValueKind.String ? element.GetString() : null;

        return GoalName.TryNormalize(raw, out name);
    }

    private static bool TryTarget(JsonElement element, out long cents)
    {
        cents = 0;

        return TryMoney(element, out cents) && cents > 0;
    }

    private static bool TryMoney(JsonElement element, out long cents)
    {
        cents = 0;
        string? raw = element.ValueKind == JsonValueKind.String ? element.GetString() : null;

        return GoalMoney.TryParse(raw, out cents);
    }

    private static bool TryDate(JsonElement element, out DateOnly date)
    {
        date = default;
        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        if (!GoalDates.TryParseOptional(element.GetString(), out DateOnly? parsed) || parsed is null)
        {
            return false;
        }

        date = parsed.Value;
        return true;
    }

    private static bool TryOptionalDate(JsonElement element, out DateOnly? date)
    {
        date = null;
        if (element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        return GoalDates.TryParseOptional(element.GetString(), out date);
    }

    private static bool TryRevision(JsonElement element, out long revision)
    {
        revision = 0;
        string? raw = element.ValueKind == JsonValueKind.String ? element.GetString() : null;

        return GoalRevision.TryParse(raw, out revision);
    }
}
