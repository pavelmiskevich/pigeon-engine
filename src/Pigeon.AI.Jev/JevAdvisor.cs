using System.Text.Json;

namespace Pigeon.AI.Jev;

/// <summary>Транспорт задаёт хост. Для контрактных тестов он читает сохранённый ответ.</summary>
public sealed class JevAdvisor(Func<string, CancellationToken, Task<JsonElement>> send) : IDecisionAdvisor
{
    public const string Model = "typesafe/jev-1.14";
    public string Name => "Jev";
    public AdvisorLocality Locality => AdvisorLocality.Remote;

    public async Task<AdvisorResult> AdviseAsync(DecisionRequest request, CancellationToken cancellationToken)
    {
        var options = request.Options.ToArray();
        if (options.Length is < 2 or > 256 || options.Any(o => !ValidKey(o.Key) || !double.IsFinite(o.Utility) || o.Utility < 0) ||
            options.Select(o => o.Key).Distinct(StringComparer.Ordinal).Count() != options.Length)
        {
            return new AdvisorResult(request.ContextVersion, AdvisorReason.Invalid);
        }

        var best = options.Max(o => o.Utility);
        var payload = JsonSerializer.Serialize(new
        {
            model = Model,
            state = new
            {
                pigeon = new { mood = request.Mood.ToString(), needs = request.Needs },
                instinct = options.ToDictionary(o => o.Key, o => best > 0 ? o.Utility / best : 0),
            },
            questions = new
            {
                intent = new
                {
                    type = "choice",
                    instructions = "Choose the next action for this pigeon.",
                    criteria = options.ToDictionary(o => o.Key, o => o.Intent.ToString()),
                },
            },
        });

        var response = await send(payload, cancellationToken).ConfigureAwait(false);
        return Parse(response, request.ContextVersion, options.Select(o => o.Key).ToArray());
    }

    private static bool ValidKey(string key) =>
        key is { Length: > 0 and <= 64 } && key.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    public static AdvisorResult Parse(JsonElement response, long version, IReadOnlyList<string> keys)
    {
        var invalid = new AdvisorResult(version, AdvisorReason.Invalid);
        if (response.ValueKind != JsonValueKind.Object || response.TryGetProperty("error", out _) ||
            !response.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.String ||
            model.GetString() is not { } snapshot || !Advice.ValidModel(snapshot) || snapshot == "Simulated" ||
            !response.TryGetProperty("answers", out var answers) || answers.ValueKind != JsonValueKind.Object ||
            !answers.TryGetProperty("intent", out var intent) || intent.ValueKind != JsonValueKind.Object ||
            !intent.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || !type.ValueEquals("choice") ||
            !intent.TryGetProperty("choice", out var choice) || choice.ValueKind != JsonValueKind.String ||
            !intent.TryGetProperty("confidence", out var confidence) || !Probability(confidence, out var certainty) ||
            !intent.TryGetProperty("probabilities", out var probabilities) || probabilities.ValueKind != JsonValueKind.Object)
        {
            return invalid;
        }

        var byKey = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var item in probabilities.EnumerateObject())
        {
            if (!Probability(item.Value, out var p) || !byKey.TryAdd(item.Name, p))
            {
                return invalid;
            }
        }

        var index = Array.IndexOf(keys.ToArray(), choice.GetString());
        if (index < 0 || keys.Count != byKey.Count || keys.Distinct(StringComparer.Ordinal).Count() != keys.Count ||
            keys.Any(k => !byKey.ContainsKey(k)) || Math.Abs(byKey.Values.Sum() - 1) > 0.000001)
        {
            return invalid;
        }

        return new AdvisorResult(version, AdvisorReason.Chose, index, certainty, keys.Select(k => byKey[k]).ToArray(), snapshot);
    }

    private static bool Probability(JsonElement value, out double result)
    {
        result = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out result) && result is >= 0 and <= 1;
    }
}
