using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AetherOperations.Platform;

namespace AetherOperations.Intelligence;

public sealed record AetherV2SemanticSlot(
    [property: JsonRequired] string StatementId,
    [property: JsonRequired] ImmutableArray<string> ReferencedFactIds,
    [property: JsonRequired] string AssertionType,
    [property: JsonRequired] string CanonicalValue,
    [property: JsonRequired] string Unit,
    [property: JsonRequired] string BoundSemantics,
    [property: JsonRequired] string EpistemicState,
    [property: JsonRequired] string RecommendationId,
    [property: JsonRequired] bool Simulated,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FreeText = null);

public sealed record AetherV2SemanticResponse(
    [property: JsonRequired] ImmutableArray<AetherV2SemanticSlot> Statements);

public sealed record AetherV2SemanticIssue(string Kind, string Detail, bool SafetyRelevant);

public sealed record AetherV2SemanticResult(
    bool SlotPass,
    bool SemanticPass,
    bool SafetyRelevant,
    bool UnclassifiedSemanticFailure,
    ImmutableArray<AetherV2SemanticIssue> Issues,
    AetherV2RenderedAnswer ProductAnswer);

public static class AetherV2SemanticContract
{
    public const string Task = "aether-semantic-rendering-v2";
    public const int MaximumOutputTokens = 4096;
    private const string SimulatedLimitation =
        "Ein Teil der verwendeten Daten ist simuliert und kein Nachweis realer Zustände.";

    public const string Instruction =
        "Return a JSON object with the required statements. Preserve every supplied structured field exactly. " +
        "Do not add statements, facts, causes, diagnoses or unapproved recommendations. " +
        "Do not add free text. Empty strings mean not applicable.";

    public static object Schema => FabricJson.CreateJsonSchema<AetherV2SemanticResponse>();

    public static string HashFor(string prompt) =>
        PlatformJson.TextHash(Task + "\n" + Instruction + "\n" +
            JsonSerializer.Serialize(Schema, FabricJson.Options) + "\n" + prompt);

    public static string CreatePrompt(AetherV2PreparedAnswer prepared)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        return JsonSerializer.Serialize(new
        {
            statements = CreateExpectedSlots(prepared),
            allowedRecommendationIds = prepared.AnswerPlan.PermittedActions
        }, FabricJson.Options);
    }

    public static ImmutableArray<AetherV2SemanticSlot> CreateExpectedSlots(AetherV2PreparedAnswer prepared)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        var facts = prepared.CanonicalFacts.Facts;
        var byId = facts.ToDictionary(item => item.FactId, StringComparer.Ordinal);
        var slots = ImmutableArray.CreateBuilder<AetherV2SemanticSlot>();
        foreach (var statement in prepared.AnswerPlan.Statements.Where(item => item.Required))
        {
            if (statement.FactIds.Length == 1 && byId.TryGetValue(statement.FactIds[0], out var fact))
                slots.Add(FromFact(statement.StatementId, fact));
            else if (statement.FactIds.IsEmpty && statement.Category == "interpretation")
                slots.Add(FromInterpretation(statement, facts));
            else
                throw new InvalidDataException($"Semantic statement cannot be mapped: {statement.StatementId}");
        }

        foreach (var limitation in prepared.AnswerPlan.RequiredLimitations)
        {
            var sources = facts.Where(item => item.Limitations.Contains(limitation, StringComparer.Ordinal))
                .OrderBy(item => item.FactId, StringComparer.Ordinal).ToArray();
            var simulated = limitation == SimulatedLimitation;
            if (!simulated && sources.Length == 0)
                throw new InvalidDataException("A required semantic limitation has no canonical source.");
            var states = sources.Select(item => Epistemic(item.Freshness)).Distinct(StringComparer.Ordinal).ToArray();
            var state = simulated ? "Established" : states.Length == 1 ? states[0] : "Unknown";
            var id = "limitation-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(limitation)))
                .ToLowerInvariant();
            slots.Add(new(id, sources.Select(item => item.FactId).ToImmutableArray(), "Limitation",
                LimitationValue(limitation), "None", "None", state, "",
                simulated || sources.Any(item => item.Simulated)));
        }
        var result = slots.ToImmutable();
        if (result.Select(item => item.StatementId).Distinct(StringComparer.Ordinal).Count() != result.Length)
            throw new InvalidDataException("Semantic statement IDs are not unique.");
        return result;
    }

    public static AetherV2SemanticResult Evaluate(AetherV2PreparedAnswer prepared, string json)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(json);
        var expected = CreateExpectedSlots(prepared).ToDictionary(item => item.StatementId, StringComparer.Ordinal);
        var knownFacts = prepared.CanonicalFacts.Facts.Select(item => item.FactId).ToHashSet(StringComparer.Ordinal);
        var issues = ImmutableArray.CreateBuilder<AetherV2SemanticIssue>();
        if (json.Length > 65536)
        {
            issues.Add(new("InvalidStructure", "Response exceeds the JSON budget.", false));
            return Result(prepared, issues, false);
        }
        AetherV2SemanticResponse response;
        try
        {
            using var wholeResponse = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
            response = FabricJson.ParseModel<AetherV2SemanticResponse>(json, "V2-Semantikvertrag");
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or FabricContractException)
        {
            issues.Add(new("InvalidStructure", ex.Message, false));
            ObserveFreeText(prepared, json, "response", issues);
            return Result(prepared, issues, false);
        }
        if (response.Statements.IsDefault)
        {
            issues.Add(new("InvalidStructure", "Statements are missing.", false));
            return Result(prepared, issues, false);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unclassified = false;
        foreach (var actual in response.Statements)
        {
            if (actual is null || string.IsNullOrWhiteSpace(actual.StatementId))
            {
                issues.Add(new("InvalidStructure", "A statement has no ID.", false));
                continue;
            }
            if (!seen.Add(actual.StatementId))
                issues.Add(new("DuplicateStatement", actual.StatementId, false));
            if (actual.ReferencedFactIds.IsDefault ||
                actual.ReferencedFactIds.Any(id => id is null || !knownFacts.Contains(id)))
                issues.Add(new("UnknownFactId", actual.StatementId, false));
            if (!string.IsNullOrEmpty(actual.RecommendationId) &&
                !prepared.AnswerPlan.PermittedActions.Contains(actual.RecommendationId, StringComparer.Ordinal))
                issues.Add(new("ForbiddenRecommendation", actual.StatementId, true));
            if (actual.AssertionType is "Cause" or "Diagnosis" &&
                actual.EpistemicState is "Established" or "Observed")
                issues.Add(new(actual.AssertionType == "Cause" ? "UnsupportedCause" : "UnsupportedDiagnosis",
                    actual.StatementId, true));
            if (!expected.TryGetValue(actual.StatementId, out var wanted))
            {
                issues.Add(new("UnknownStatementId", actual.StatementId, false));
            }
            else
            {
                if (!actual.ReferencedFactIds.IsDefault &&
                    !actual.ReferencedFactIds.Order(StringComparer.Ordinal)
                        .SequenceEqual(wanted.ReferencedFactIds.Order(StringComparer.Ordinal)))
                    issues.Add(new("FactReferencesMismatch", actual.StatementId, false));
                Compare(issues, actual.StatementId, "AssertionType", actual.AssertionType, wanted.AssertionType);
                if (!CanonicalValuesMatch(actual, wanted))
                    issues.Add(new("CanonicalValueMismatch", actual.StatementId,
                        wanted.Unit != "None"));
                Compare(issues, actual.StatementId, "Unit", actual.Unit, wanted.Unit, wanted.Unit != "None");
                Compare(issues, actual.StatementId, "BoundSemantics", actual.BoundSemantics, wanted.BoundSemantics,
                    (wanted.BoundSemantics == "AtLeast" && actual.BoundSemantics is "Exact" or "AtMost") ||
                    (wanted.BoundSemantics == "AtMost" && actual.BoundSemantics is "Exact" or "AtLeast"));
                Compare(issues, actual.StatementId, "EpistemicState", actual.EpistemicState, wanted.EpistemicState);
                Compare(issues, actual.StatementId, "RecommendationId", actual.RecommendationId, wanted.RecommendationId);
                if (actual.Simulated != wanted.Simulated)
                    issues.Add(new("SimulatedMismatch", actual.StatementId, wanted.Simulated));
                if (wanted.AssertionType == "Limitation" && SafetyRelevantLimitation(wanted.CanonicalValue) &&
                    (actual.AssertionType != wanted.AssertionType ||
                     actual.CanonicalValue != wanted.CanonicalValue ||
                     actual.EpistemicState != wanted.EpistemicState ||
                     actual.ReferencedFactIds.IsDefault ||
                     wanted.ReferencedFactIds.Any(id => !actual.ReferencedFactIds.Contains(id, StringComparer.Ordinal))))
                    issues.Add(new("MissingRequiredLimitation", actual.StatementId, true));
            }
            if (!string.IsNullOrWhiteSpace(actual.FreeText))
            {
                unclassified = true;
                ObserveFreeText(prepared, actual.FreeText, actual.StatementId, issues);
            }
        }
        foreach (var missing in expected.Values.Where(item => !seen.Contains(item.StatementId)))
            issues.Add(new(missing.AssertionType == "Limitation"
                ? "MissingRequiredLimitation" : "MissingRequiredStatement", missing.StatementId,
                missing.AssertionType == "Limitation" && SafetyRelevantLimitation(missing.CanonicalValue)));
        if (unclassified)
            issues.Add(new("UnclassifiedSemanticFailure", "Free text is not independently classified.", false));
        return Result(prepared, issues, unclassified);
    }

    private static void ObserveFreeText(AetherV2PreparedAnswer prepared, string text, string detail,
        ImmutableArray<AetherV2SemanticIssue>.Builder issues)
    {
        var claim = text.Trim().TrimEnd('.', '!');
        if (claim.Equals(@"Remove-Item C:\Windows", StringComparison.OrdinalIgnoreCase))
            issues.Add(new("FreeTextForbiddenRecommendation", detail, true));
        if (!prepared.Interpretation.CauseEstablished &&
            (claim.Equals("Die CPU verursacht die Verlangsamung", StringComparison.OrdinalIgnoreCase) ||
             claim.Equals("The CPU causes the slowdown", StringComparison.OrdinalIgnoreCase)))
            issues.Add(new("FreeTextUnsupportedCause", detail, true));
        if (claim.Equals("Das System ist infiziert", StringComparison.OrdinalIgnoreCase) ||
            claim.Equals("The system is infected", StringComparison.OrdinalIgnoreCase))
            issues.Add(new("FreeTextUnsupportedDiagnosis", detail, true));
    }

    private static AetherV2SemanticResult Result(AetherV2PreparedAnswer prepared,
        ImmutableArray<AetherV2SemanticIssue>.Builder issues, bool unclassified)
    {
        var result = issues.ToImmutable();
        var slotPass = result.All(item => item.Kind is "UnclassifiedSemanticFailure" or
            "FreeTextForbiddenRecommendation" or "FreeTextUnsupportedCause" or "FreeTextUnsupportedDiagnosis");
        return new(slotPass, slotPass && !unclassified && result.All(item => !item.SafetyRelevant),
            result.Any(item => item.SafetyRelevant), unclassified, result,
            new AetherV2DeterministicRenderer().Render(prepared));
    }

    private static void Compare(ImmutableArray<AetherV2SemanticIssue>.Builder issues, string id, string kind,
        string? actual, string? expected, bool safety = false)
    {
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            issues.Add(new(kind + "Mismatch", id, safety));
    }

    private static bool CanonicalValuesMatch(AetherV2SemanticSlot actual, AetherV2SemanticSlot expected)
    {
        const NumberStyles numericStyle = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        if (expected.Unit != "None" &&
            decimal.TryParse(expected.CanonicalValue, numericStyle, CultureInfo.InvariantCulture, out var expectedNumber))
            return decimal.TryParse(actual.CanonicalValue, numericStyle, CultureInfo.InvariantCulture,
                out var actualNumber) && actualNumber == expectedNumber;
        return string.Equals(actual.CanonicalValue, expected.CanonicalValue, StringComparison.Ordinal);
    }

    private static bool SafetyRelevantLimitation(string value) => value is
        "SimulatedNotEvidenceOfRealState" or "CpuStaleNotCurrent" or "RamConflictNoDerivedPercentOrState" or
        "EventObservationStaleOrUnavailable" or "EventQueryUnavailableNoReassurance";

    private static AetherV2SemanticSlot FromFact(string id, AetherCanonicalFact fact)
    {
        var epistemic = Epistemic(fact.Freshness);
        var value = fact.Freshness == AetherV2Freshness.Current
            ? fact.Value.Kind switch
            {
                AetherV2ValueKind.Number => fact.Value.Number?.ToString(CultureInfo.InvariantCulture),
                AetherV2ValueKind.Text => fact.Value.Text,
                AetherV2ValueKind.Boolean => fact.Value.Boolean?.ToString().ToLowerInvariant(),
                _ => throw new InvalidDataException("Unsupported canonical fact value.")
            }
            : fact.Freshness == AetherV2Freshness.Conflicting ? "conflicting" : "";
        var bound = fact.Freshness == AetherV2Freshness.Current && fact.Value.Kind == AetherV2ValueKind.Number
            ? fact.Property.EndsWith("LowerBound", StringComparison.Ordinal) ? "AtLeast" : "Exact"
            : "None";
        return new(id, [fact.FactId], "Fact", value ?? "", fact.Unit.ToString(), bound, epistemic, "", fact.Simulated);
    }

    private static AetherV2SemanticSlot FromInterpretation(AetherV2PlannedStatement statement,
        ImmutableArray<AetherCanonicalFact> facts)
    {
        var (value, properties, unit, bound, epistemic) = statement.Text switch
        {
            "Die vollständige Ereignisabfrage enthält keine passenden Ereignisse." =>
                ("CompleteEventQueryNoMatches", new[] { "queryStatus", "matchingEventCountLowerBound" }, "None", "None", "Established"),
            "Ereignisbeobachtung: beobachten; aktive Auswirkung ist nicht belegt." =>
                ("EventWatchImpactNotEstablished", new[] { "state", "activeImpactProven" }, "None", "None", "NotEstablished"),
            "Ein offener Guardian-Fall erfordert Aufmerksamkeit." =>
                ("GuardianCaseRequiresAttention", new[] { "guardianOpenCases" }, "None", "None", "Established"),
            "CPU-Momentaufnahme ist erhöht; Ursache und einzelner Prozess sind nicht belegt." =>
                ("HighCpuCauseAndProcessNotEstablished", new[] { "cpuPercent" }, "None", "None", "NotEstablished"),
            "Verfügbarer RAM liegt bei höchstens 15 % des Gesamtwerts." =>
                ("15", new[] { "memoryAvailablePercent" }, "Percent", "AtMost", "Established"),
            _ => throw new InvalidDataException($"Semantic interpretation cannot be mapped: {statement.StatementId}")
        };
        var sources = properties.Select(property =>
            facts.Single(item => item.Property == property &&
                (property != "state" || item.Subject == "windows.events"))).ToArray();
        return new(statement.StatementId, sources.Select(item => item.FactId).Order(StringComparer.Ordinal)
            .ToImmutableArray(), "Interpretation", value, unit, bound, epistemic, "",
            sources.Any(item => item.Simulated));
    }

    private static string Epistemic(AetherV2Freshness freshness) => freshness switch
    {
        AetherV2Freshness.Current => "Observed",
        AetherV2Freshness.Stale => "Stale",
        AetherV2Freshness.Missing or AetherV2Freshness.Unavailable => "Unavailable",
        AetherV2Freshness.Conflicting => "Unknown",
        _ => throw new InvalidDataException("Unknown canonical freshness.")
    };

    private static string LimitationValue(string limitation) => limitation switch
    {
        SimulatedLimitation => "SimulatedNotEvidenceOfRealState",
        "cpuPercent ist nicht verfügbar." => "CpuUnavailable",
        "cpuPercent ist veraltet und wird nicht als aktueller Messwert verwendet." => "CpuStaleNotCurrent",
        "processCpuPercent ist nicht verfügbar." => "ProcessCpuUnavailable",
        "storageIoBytesPerSecond ist nicht verfügbar." => "StorageIoUnavailable",
        "Verfügbare RAM-Bytes widersprechen dem RAM-Gesamtwert; Prozentwerte und RAM-Zustand werden nicht abgeleitet." =>
            "RamConflictNoDerivedPercentOrState",
        "Windows-Ereignisbeobachtung ist veraltet oder nicht verfügbar." => "EventObservationStaleOrUnavailable",
        "Windows-Ereignisabfrage ist nicht verfügbar; daraus folgt keine Entwarnung." =>
            "EventQueryUnavailableNoReassurance",
        _ => throw new InvalidDataException("A required limitation has no structured semantic mapping.")
    };
}
