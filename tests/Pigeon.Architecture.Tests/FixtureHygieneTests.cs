using System.Text.Json.Nodes;
using Pigeon.JevProbe;

namespace Pigeon.Architecture.Tests;

/// <summary>
/// Записанные ответы внешних API (ТЗ §17.4) лежат в публичном репозитории: в них не должно быть
/// ни ключей, ни идентификаторов аккаунта. Ответ OpenRouter с ошибкой содержит <c>user_id</c>
/// владельца ключа, поэтому фикстуры после перезаписи проверяются здесь.
/// </summary>
public sealed class FixtureHygieneTests : IDisposable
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

    /// <summary>
    /// Значения аккаунта не остаются в тексте — ни UUID, ни почта; числовой id уходит вместе
    /// с ключом <c>account</c>, а числовые значения в обычных полях список не трогает (#68).
    /// </summary>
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

    /// <summary>
    /// Страж не пропускает аккаунт, спрятанный вложеннее верхнего уровня, и говорит, где именно он
    /// лежит: вложенный ключ аккаунта, нефиксированный id генерации и значение внутри глубокой
    /// строки. Верхний уровень каждого случая чист — проверка обязана проваливаться в дерево (#68).
    /// </summary>
    [Theory]
    [MemberData(nameof(NestedAccountDataCases))]
    public void SharedRules_CatchAccountDataBelowTheTopLevel(string response, string path)
    {
        var problem = FixturePrivacy.FindAccountData(JsonNode.Parse(response));

        Assert.NotNull(problem);
        Assert.StartsWith(path + ":", problem, StringComparison.Ordinal);
    }

    /// <summary>Случаи для стража: нарушение только в глубине дерева, путь первого нарушения.</summary>
    public static TheoryData<string, string> NestedAccountDataCases() => new()
    {
        { NestedErrorWithUserId(), "$.error.user_id" },
        { NestedUnfixedGenerationId(), "$.provider_metadata.id" },
        { NestedSecretInMessage(), "$.error.message" },
        { ResponseWithNestedAccountData(), "$.answers.intent.request_id" },
    };

    /// <summary>
    /// Имя ключа аккаунта узнаётся и с окончанием: <c>account_number</c>, <c>user_name</c>,
    /// <c>api_key_hash</c> и другие суффиксные варианты раньше проходили проверку (#68).
    /// </summary>
    [Theory]
    [InlineData("account_number")]
    [InlineData("account_name")]
    [InlineData("email_address")]
    [InlineData("user_name")]
    [InlineData("username")]
    [InlineData("user_id_hash")]
    [InlineData("request_id_header")]
    [InlineData("api_key_hash")]
    public void SharedRules_CatchAccountKeysWithSuffixes(string key)
    {
        var response = new JsonObject { ["usage"] = new JsonObject { [key] = 42 } }.ToJsonString();

        var problem = FixturePrivacy.FindAccountData(JsonNode.Parse(response));

        Assert.True(problem is not null && problem.StartsWith($"$.usage.{key}", StringComparison.Ordinal), problem ?? "нарушение не найдено");
    }

    /// <summary>Счётчики токенов из контракта — не ключи аккаунта: маркер <c>token</c> только как суффикс.</summary>
    [Theory]
    [InlineData("input_tokens")]
    [InlineData("output_tokens")]
    public void SharedRules_KeepContractTokenCounters(string key)
    {
        Assert.False(FixturePrivacy.IsAccountKey(key));
    }

    /// <summary>Идентификатор генерации в любом регистре — тоже идентификатор генерации: запись чинит его (#68).</summary>
    [Fact]
    public void FixtureWriter_FixesGenerationIdInAnyCase()
    {
        var written = WriteFixture(new JsonObject { ["ID"] = "gen-7f3a-9b21", ["provider"] = "TypeSafe" }.ToJsonString());

        Assert.DoesNotContain("gen-7f3a-9b21", written, StringComparison.Ordinal);
        Assert.Contains("gen-dec-fixture", written, StringComparison.Ordinal);
    }

    /// <summary>И страж находит нефиксированный id в любом регистре, с фактическим именем ключа в пути (#68).</summary>
    [Fact]
    public void SharedRules_CatchGenerationIdInAnyCase()
    {
        var problem = FixturePrivacy.FindAccountData(JsonNode.Parse("""{"error":{"Id":"gen-7f3a-9b21"}}"""));

        Assert.NotNull(problem);
        Assert.StartsWith("$.error.Id:", problem, StringComparison.Ordinal);
    }

    /// <summary>
    /// Числовой id аккаунта под именем генерации — тоже нарушение: значения сверяются только
    /// строковые, но сам ключ <c>Id</c> не зафиксирован, и страж это видит (#68).
    /// </summary>
    [Fact]
    public void SharedRules_CatchNumericGenerationIdNested()
    {
        var problem = FixturePrivacy.FindAccountData(JsonNode.Parse("""{"id":"gen-dec-fixture","meta":{"Id":123456}}"""));

        Assert.NotNull(problem);
        Assert.StartsWith("$.meta.Id:", problem, StringComparison.Ordinal);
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

    /// <summary>
    /// Bearer-заголовок вычищается целиком: если сначала подставить ключ, от <c>Bearer &lt;ключ&gt;</c>
    /// остаётся «Bearer ***» — шапка без токена, которую уже не видит правило Bearer-токена (#68).
    /// </summary>
    [Fact]
    public void DecisionsClient_RedactsBearerHeaderWholesale()
    {
        using var client = new DecisionsClient(FakeCredential);
        // Фейковый ключ собран склейкой: литерал, совпадающий с правилом поиска, не должен
        // появляться в исходниках — его ловят сканеры секретов, а правило живёт здесь же рядом.
        var fakeKey = "sk" + "-or-" + "test-test-test-test-test";
        var text = $"Authorization: Bearer {FakeCredential}; ключ {fakeKey}";

        var redacted = client.Redact(text);

        Assert.DoesNotContain("Bearer ", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeCredential, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(fakeKey, redacted, StringComparison.Ordinal);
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

    /// <summary>Верхний уровень чист; в <c>error</c> прятается <c>user_id</c> владельца ключа.</summary>
    private static string NestedErrorWithUserId() => new JsonObject
    {
        ["id"] = FixturePrivacy.FixedGenerationId,
        ["model"] = "typesafe/jev-1.13-20260917",
        ["error"] = new JsonObject { ["code"] = "unauthorized", ["user_id"] = AccountUuid },
    }.ToJsonString();

    /// <summary>Верхний уровень чист; id генерации в <c>provider_metadata</c> не зафиксирован.</summary>
    private static string NestedUnfixedGenerationId() => new JsonObject
    {
        ["id"] = FixturePrivacy.FixedGenerationId,
        ["provider"] = "TypeSafe",
        ["provider_metadata"] = new JsonObject { ["id"] = "gen-7f3a-9b21", ["region"] = "eu" },
    }.ToJsonString();

    /// <summary>Верхний уровень чист; в тексте <c>error.message</c> — UUID владельца и его почта.</summary>
    private static string NestedSecretInMessage() => new JsonObject
    {
        ["id"] = FixturePrivacy.FixedGenerationId,
        ["error"] = new JsonObject
        {
            ["code"] = "unauthorized",
            ["message"] = $"no access for {AccountUuid}; owner {OwnerEmail}",
        },
    }.ToJsonString();

    /// <summary>Ответ как его отдаёт OpenRouter с ошибкой авторизации: аккаунт в глубине дерева.</summary>
    private static string ResponseWithNestedAccountData() => new JsonObject
    {
        ["id"] = FixturePrivacy.FixedGenerationId,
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
}
