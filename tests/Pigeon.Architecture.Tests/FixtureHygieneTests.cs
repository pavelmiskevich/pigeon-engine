using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Pigeon.JevProbe;

namespace Pigeon.Architecture.Tests;

/// <summary>
/// Записанные ответы внешних API (ТЗ §17.4) лежат в публичном репозитории: в них не должно быть
/// ни ключей, ни идентификаторов аккаунта. Ответ OpenRouter с ошибкой содержит <c>user_id</c>
/// владельца ключа, поэтому фикстуры после перезаписи проверяются здесь.
/// </summary>
public sealed partial class FixtureHygieneTests : IDisposable
{
    /// <summary>Идентификатор владельца ключа: в ошибке авторизации он лежит не на верхнем уровне.</summary>
    private const string AccountUuid = "3f2b6c1e-9a4d-4a11-8f2c-7d5e0b1c4a22";
    private const string RequestUuid = "9c1d2e3f-4b5a-4678-9012-3456789abcde";
    private const string OwnerEmail = "owner@example.com";
    private const string AccountNumber = "42424242";

    /// <summary>Поддельная учётка тестового клиента: она не должна оставаться ни в одном тексте.</summary>
    private const string FakeCredential = "jevprobe-unit-test";

    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "pigeon-jev-fixture-" + Guid.NewGuid().ToString("N"));

    public static TheoryData<string> FixtureFiles()
    {
        var data = new TheoryData<string>();
        var directory = Path.Combine(RepositoryLayout.Root, "tests", "Fixtures", "Jev");
        foreach (var file in Directory.EnumerateFiles(directory, "*.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            data.Add(RepositoryLayout.RelativePath(file));
        }

        return data;
    }

    [Fact]
    public void JevFixtures_Exist()
    {
        Assert.NotEmpty(FixtureFiles());
    }

    [Theory]
    [MemberData(nameof(FixtureFiles))]
    public void Fixture_HasNoSecretsOrAccountIds(string relativePath)
    {
        var text = File.ReadAllText(Path.Combine(RepositoryLayout.Root, relativePath));

        Assert.DoesNotMatch(ApiKey(), text);
        Assert.DoesNotMatch(AccountId(), text);
        Assert.DoesNotContain("\"user_id\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Bearer ", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// Ошибка авторизации несёт аккаунт в глубине дерева: <c>user_id</c> и <c>trace_id</c> в
    /// <c>error</c>, <c>request_id</c> в варианте ответа, почта и числовой id в <c>error.account</c>.
    /// Очистка знала только верхний уровень, поэтому такие поля доезжали до репозитория (#68).
    /// </summary>
    [Fact]
    public void FixtureWriter_StripsAccountKeysAtAnyDepth()
    {
        var written = WriteFixture(ResponseWithNestedAccountData());

        foreach (var key in new[] { "user_id", "request_id", "trace_id", "account", "email" })
        {
            Assert.DoesNotContain($"\"{key}\":", written, StringComparison.Ordinal);
        }
    }

    /// <summary>Значения аккаунта не остаются в тексте — ни UUID, ни числовой id, ни почта (#68).</summary>
    [Fact]
    public void FixtureWriter_StripsAccountValuesAtAnyDepth()
    {
        var written = WriteFixture(ResponseWithNestedAccountData());

        Assert.DoesNotContain(AccountUuid, written, StringComparison.Ordinal);
        Assert.DoesNotContain(RequestUuid, written, StringComparison.Ordinal);
        Assert.DoesNotContain(OwnerEmail, written, StringComparison.Ordinal);
        Assert.DoesNotContain(AccountNumber, written, StringComparison.Ordinal);
    }

    /// <summary>Идентификатор генерации фиксируется на любой глубине, а не только в корне ответа (#68).</summary>
    [Fact]
    public void FixtureWriter_FixesGenerationIdsAtAnyDepth()
    {
        var written = WriteFixture(ResponseWithNestedAccountData());

        Assert.DoesNotContain("gen-7f3a-9b21", written, StringComparison.Ordinal);
        Assert.Contains("\"id\": \"gen-dec-fixture\"", written, StringComparison.Ordinal);
    }

    /// <summary>Контракт после очистки остаётся: выбор, распределение, usage и ответы событий на месте.</summary>
    [Fact]
    public void FixtureWriter_KeepsTheContract()
    {
        var written = WriteFixture(ResponseWithNestedAccountData());

        Assert.Contains("observe_cursor", written, StringComparison.Ordinal);
        Assert.Contains("seek_attention_user", written, StringComparison.Ordinal);
        Assert.Contains("ignore_user_groom", written, StringComparison.Ordinal);
        Assert.Contains("\"input_tokens\": 699", written, StringComparison.Ordinal);
        Assert.Contains("\"provider\": \"TypeSafe\"", written, StringComparison.Ordinal);
        Assert.Contains("\"noul\": 0.5", written, StringComparison.Ordinal);
    }

    /// <summary>
    /// Те же правила, которыми чистим, проверяют и уже записанные фикстуры: имя ключа аккаунта,
    /// нефиксированный id генерации и значение из списка находятся на любой глубине (#68).
    /// </summary>
    [Theory]
    [MemberData(nameof(FixtureFiles))]
    public void Fixture_HasNoAccountData_ByTheSharedRules(string relativePath)
    {
        var problem = FixturePrivacy.FindAccountData(JsonNode.Parse(File.ReadAllText(Path.Combine(RepositoryLayout.Root, relativePath))));

        Assert.True(problem is null, $"{relativePath}: {problem}");
    }

    /// <summary>Страж не пропускает аккаунт, спрятанный вложеннее верхнего уровня (#68).</summary>
    [Fact]
    public void SharedRules_CatchAccountDataBelowTheTopLevel()
    {
        var problem = FixturePrivacy.FindAccountData(JsonNode.Parse(ResponseWithNestedAccountData()));

        Assert.NotNull(problem);
    }

    /// <summary>Записанная фикстура проходит тем же правилам, что и страж: чистка и проверка не расходятся.</summary>
    [Fact]
    public void FixtureWriter_OutputPassesTheSharedRules()
    {
        var written = WriteFixture(ResponseWithNestedAccountData());

        var problem = FixturePrivacy.FindAccountData(JsonNode.Parse(written));

        Assert.True(problem is null, problem);
    }

    /// <summary>
    /// Чистка клиента пользуется тем же списком, что и запись фикстур: иначе в <c>results.jsonl</c>
    /// и отчёте остаются id аккаунта из текста ошибки (#68).
    /// </summary>
    [Fact]
    public void DecisionsClient_RedactsEveryAccountValue()
    {
        using var client = new DecisionsClient(FakeCredential);
        var text = $"HTTP 401: {FakeCredential}; no access for {AccountUuid}; request {RequestUuid}; owner {OwnerEmail}";

        var redacted = client.Redact(text);

        Assert.DoesNotContain(FakeCredential, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(AccountUuid, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(RequestUuid, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(OwnerEmail, redacted, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_scratch, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Как пишет фикстуру прогон замера: тот же <see cref="FixtureWriter"/> и та же чистка клиента.</summary>
    private string WriteFixture(string response)
    {
        using var client = new DecisionsClient(FakeCredential);
        var request = RequestBuilder.Build("typesafe/jev-1.13", ScenarioCatalog.All[0], RequestVariant.Plain);
        var call = new CallResult(CallOutcome.Ok, 200, TimeSpan.FromMilliseconds(900), response);
        var writer = new FixtureWriter(_scratch, client.Redact);
        writer.Write("typesafe/jev-1.13", "ok-nested", request, call);
        return File.ReadAllText(Path.Combine(_scratch, "typesafe_jev-1.13", "ok-nested.json"));
    }

    /// <summary>Ответ как его отдаёт OpenRouter с ошибкой авторизации: аккаунт в глубине дерева.</summary>
    private static string ResponseWithNestedAccountData() => new JsonObject
    {
        ["id"] = "gen-7f3a-9b21",
        ["model"] = "typesafe/jev-1.13-20260917",
        ["provider"] = "TypeSafe",
        ["answers"] = new JsonObject
        {
            ["intent"] = new JsonObject
            {
                ["type"] = "choice",
                ["choice"] = "observe_cursor",
                ["request_id"] = RequestUuid,
                ["probabilities"] = new JsonObject
                {
                    ["observe_cursor"] = 0.5,
                    ["seek_attention_user"] = 0.19,
                    ["ignore_user_groom"] = 0.06,
                },
                ["confidence"] = 0.4,
            },
            ["react"] = new JsonObject { ["type"] = "noul", ["noul"] = 0.5 },
        },
        ["usage"] = new JsonObject { ["input_tokens"] = 699, ["output_tokens"] = 75, ["cost"] = 0.000029358 },
        ["provider_metadata"] = new JsonObject { ["id"] = "gen-7f3a-9b21", ["region"] = "eu" },
        ["error"] = new JsonObject
        {
            ["code"] = "unauthorized",
            ["message"] = $"no access for {AccountUuid}",
            ["user_id"] = AccountUuid,
            ["trace_id"] = RequestUuid,
            ["account"] = new JsonObject
            {
                ["id"] = long.Parse(AccountNumber, System.Globalization.CultureInfo.InvariantCulture),
                ["email"] = OwnerEmail,
            },
        },
    }.ToJsonString();

    [GeneratedRegex(@"sk-or-[A-Za-z0-9-]{16,}")]
    private static partial Regex ApiKey();

    [GeneratedRegex(@"\buser_[A-Za-z0-9]{20,}\b")]
    private static partial Regex AccountId();
}
