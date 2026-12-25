using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Pigeon.JevProbe;

/// <summary>
/// Единственный список приватности записанных ответов (ТЗ §17.4): имена ключей, которые принадлежат
/// аккаунту, и образцы значений, которые нельзя показывать. Пользуются им все трое — очистка перед
/// записью фикстуры, чистка текста в клиенте и страж фикстур в тестах, — поэтому правило не разъезжается.
/// </summary>
internal static partial class FixturePrivacy
{
    /// <summary>Значение вместо идентификатора генерации: контракт ответа остаётся на месте.</summary>
    public const string FixedGenerationId = "gen-dec-fixture";

    /// <summary>Замена для значения, похожего на ключ или идентификатор аккаунта.</summary>
    public const string RedactedValue = "***";

    /// <summary>Имя идентификатора генерации: его значение заменяется фиксированным на любой глубине.</summary>
    public const string GenerationIdKey = "id";

    /// <summary>
    /// Маркеры имён ключей аккаунта (#68: шаблоны вида <c>*user*</c>), ищутся вхождением в
    /// нормализованное имя (без регистра и разделителей): такой ключ вырезается целиком вместе со
    /// значением, на любой глубине дерева. Окончание здесь — только <see cref="AccountKeySuffixes"/>.
    /// </summary>
    public static readonly IReadOnlyList<string> AccountKeyMarkers =
    [
        "userid", "username", "account", "email", "requestid", "traceid",
        "apikey", "authorization", "secret", "password",
    ];

    /// <summary>
    /// Маркеры-окончания: вхождение угадало бы и поля контракта. <c>token</c> лишь как суффикс —
    /// иначе вырезались бы счётчики <c>input_tokens</c> и <c>output_tokens</c>, а <c>account_number</c>
    /// или <c>api_key_hash</c> без суффиксной половины ловит верхний список.
    /// </summary>
    public static readonly IReadOnlyList<string> AccountKeySuffixes = ["token"];

    /// <summary>
    /// Образцы значений: ищутся в любом тексте ответа, независимо от имени ключа — провайдеры зовут
    /// одно и то же по-разному. Сами значения в сообщениях не показываются, только имя правила.
    /// </summary>
    public static readonly IReadOnlyList<ValueRule> ValueRules =
    [
        new("ключ API", ApiKey()),
        new("id аккаунта", AccountIdentifier()),
        new("Bearer-токен", BearerToken()),
        new("почта", Email()),
        new("UUID", Uuid()),
    ];

    /// <summary>Правило приватности значения: как его назвать в сообщении и чем найти.</summary>
    public sealed record ValueRule(string Name, Regex Pattern);

    /// <summary>Вычищает из текста ключ аккаунта и все значения из списка.</summary>
    public static string Redact(string text, string? apiKey = null)
    {
        // Bearer-заголовок — первым: замена ключа раньше оставит «Bearer ***», и шапка переживёт чистку.
        text = BearerToken().Replace(text, RedactedValue);

        if (!string.IsNullOrEmpty(apiKey))
        {
            text = text.Replace(apiKey, RedactedValue, StringComparison.Ordinal);
        }

        foreach (var rule in ValueRules)
        {
            text = rule.Pattern.Replace(text, RedactedValue);
        }

        return text;
    }

    /// <summary>
    /// Вычищает дерево ответа перед записью: ключи аккаунта на любой глубине удаляются, идентификаторы
    /// генерации заменяются фиксированным, остальные строки проходят тот же список значений.
    /// </summary>
    public static void Scrub(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(pair => pair.Key).ToArray())
                {
                    if (IsAccountKey(key))
                    {
                        obj.Remove(key);
                    }
                    else if (string.Equals(key, GenerationIdKey, StringComparison.OrdinalIgnoreCase))
                    {
                        obj[key] = JsonValue.Create(FixedGenerationId);
                    }
                }

                foreach (var key in obj.Select(pair => pair.Key).ToArray())
                {
                    ScrubChild(obj[key], replacement => obj[key] = replacement);
                }

                break;

            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    var index = i;
                    ScrubChild(array[index], replacement => array[index] = replacement);
                }

                break;
        }
    }

    /// <summary>
    /// Находит в дереве то, чего в записанном ответе быть не должно: ключ аккаунта, нефиксированный
    /// идентификатор генерации или значение из списка. Возвращает путь в ответе и имя правила;
    /// само значение — нет.
    /// </summary>
    public static string? FindAccountData(JsonNode? node) => Find(node, "$");

    /// <summary>
    /// Имя ключа принадлежит аккаунту, если после нормализации содержит маркер или кончается
    /// маркером-окончанием.
    /// </summary>
    public static bool IsAccountKey(string key)
    {
        var normalized = Normalize(key);
        return AccountKeyMarkers.Any(marker => normalized.Contains(marker, StringComparison.Ordinal))
            || AccountKeySuffixes.Any(marker => normalized.EndsWith(marker, StringComparison.Ordinal));
    }

    private static void ScrubChild(JsonNode? child, Action<JsonNode?> replace)
    {
        if (child is JsonValue text && text.GetValueKind() == JsonValueKind.String)
        {
            replace(JsonValue.Create(Redact(text.GetValue<string>())));
        }
        else
        {
            Scrub(child);
        }
    }

    private static string? Find(JsonNode? node, string path)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var pair in obj)
                {
                    if (IsAccountKey(pair.Key))
                    {
                        return $"{path}.{pair.Key}: ключ аккаунта";
                    }

                    if (string.Equals(pair.Key, GenerationIdKey, StringComparison.OrdinalIgnoreCase)
                        && (pair.Value is not JsonValue idValue
                            || idValue.GetValueKind() != JsonValueKind.String
                            || idValue.GetValue<string>() != FixedGenerationId))
                    {
                        return $"{path}.{pair.Key}: идентификатор генерации не заменён фиксированным";
                    }

                    if (Find(pair.Value, $"{path}.{pair.Key}") is { } nested)
                    {
                        return nested;
                    }
                }

                return null;

            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (Find(array[i], $"{path}[{i}]") is { } item)
                    {
                        return item;
                    }
                }

                return null;

            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                var text = value.GetValue<string>();
                return ValueRules.FirstOrDefault(rule => rule.Pattern.IsMatch(text)) is { } hit
                    ? $"{path}: значение похоже на {hit.Name}"
                    : null;

            default:
                return null;
        }
    }

    /// <summary>Имя ключа без регистра и разделителей: <c>user_id</c> и <c>userId</c> сравниваются одинаково.</summary>
    private static string Normalize(string key) => string.Concat(key.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant));

    [GeneratedRegex(@"sk-or-[A-Za-z0-9-]{16,}")]
    private static partial Regex ApiKey();

    [GeneratedRegex(@"\buser_[A-Za-z0-9]{20,}\b")]
    private static partial Regex AccountIdentifier();

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9._\-]{10,}")]
    private static partial Regex BearerToken();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b")]
    private static partial Regex Email();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")]
    private static partial Regex Uuid();
}
