using System.Text.Json.Nodes;

namespace Pigeon.JevProbe.Tests;

/// <summary>
/// Записанные ответы Decisions API из <c>tests/Fixtures/Jev</c> (ТЗ §17.4): проверки идут по
/// настоящим телам ответов, сети нет.
/// </summary>
internal static class JevFixtures
{
    /// <summary>Модель, чьи фикстуры берутся по умолчанию; ответы обоих снимков лежат рядом.</summary>
    public const string Model = "typesafe/jev-1.13";

    public static readonly string RepositoryRoot = FindRepositoryRoot();

    /// <summary>Все успешные фикстуры: модель, ситуация ключа <c>ok-&lt;ситуация&gt;.json</c> и тело ответа.</summary>
    public static IEnumerable<(string Model, string Situation, string Body)> SuccessfulResponses()
    {
        var root = Path.Combine(RepositoryRoot, "tests", "Fixtures", "Jev");
        foreach (var directory in Directory.EnumerateDirectories(root).OrderBy(d => d, StringComparer.Ordinal))
        {
            var model = Path.GetFileName(directory).Replace('_', '/');
            foreach (var file in Directory.EnumerateFiles(directory, "ok-*.json").OrderBy(f => f, StringComparer.Ordinal))
            {
                yield return (model, Path.GetFileNameWithoutExtension(file)[3..], ResponseBody(file));
            }
        }
    }

    /// <summary>Тело ответа успешной фикстуры архетипа <c>balanced</c> для указанной ситуации.</summary>
    public static string Response(string model, string situation)
    {
        var body = SuccessfulResponses()
            .FirstOrDefault(f => f.Model == model && f.Situation == situation).Body;
        return body ?? throw new InvalidOperationException($"Фикстура {model}/{situation} не найдена.");
    }

    /// <summary>Тот же ответ, но распределение вопроса <c>intent</c> заменено на указанное.</summary>
    public static string WithProbabilities(string body, IReadOnlyDictionary<string, double> probabilities)
    {
        var root = JsonNode.Parse(body)!.AsObject();
        var replacement = new JsonObject();
        foreach (var (key, value) in probabilities)
        {
            replacement[key] = value;
        }

        IntentOf(root)["probabilities"] = replacement;
        return root.ToJsonString();
    }

    /// <summary>Тот же ответ, но выбранный вариант заменён на указанный.</summary>
    public static string WithChoice(string body, string choice)
    {
        var root = JsonNode.Parse(body)!.AsObject();
        IntentOf(root)["choice"] = choice;
        return root.ToJsonString();
    }

    private static JsonObject IntentOf(JsonObject response) =>
        response["answers"]!.AsObject()["intent"]!.AsObject();

    private static string ResponseBody(string path)
    {
        var fixture = JsonNode.Parse(File.ReadAllText(path))?.AsObject()
            ?? throw new InvalidDataException($"Фикстура {path} не читается как JSON-объект.");
        return fixture["response"]?.AsObject().ToJsonString()
            ?? throw new InvalidDataException($"В фикстуре {path} нет тела response.");
    }

    private static string FindRepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PigeonEngine.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException($"Не найден PigeonEngine.slnx выше {AppContext.BaseDirectory}.");
    }
}
