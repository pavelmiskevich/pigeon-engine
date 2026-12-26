# Баланс скуки и мягкий выбор (#93) — план реализации

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** скука колеблется и зависит от характера, выбор намерения — склонность, а не порог; ритм перелётов 20–30 / 40–60 / 2–6 в сутки.

**Architecture:** в `selection` два новых параметра — `keepDelta` (порог удержания текущего намерения) и `sharpness` (вес варианта = оценка в степени); `delta` расширяется. Баланс — числа в `behavior.json`. Ритм проверяет общий стенд суточных прогонов трёх характеров на двух мониторах.

**Tech Stack:** .NET 10, xUnit, `System.Text.Json` (строгий разбор `behavior.json`).

**Spec:** `docs/superpowers/specs/2026-11-28-boredom-balance-design.md`

## Global Constraints

- Ветка `feature/93-boredom-balance` от `feature/89-home-dwell`; `Closes #93` в PR.
- Детерминизм (ADR-0016): никаких новых вызовов случайности; `Decide` по-прежнему тянет один `NextDouble()` и только когда выбирает.
- `sharpness` — **целое** ≥ 1, вес считается умножением (`s·s·s`), не `Math.Pow`: точное значение на всех платформах и тождество при 1 (уточнение проекта, моё решение).
- Без `keepDelta` в JSON он равен `delta`, без `sharpness` — 1: старые файлы дают нынешнее поведение.
- Формат снимка, журнал и `IntentDefinition` не меняются.
- Цели ритма (сиды 21 и 5, сутки, два монитора): средний 20–30 перелётов, любопытный 40–60, робкий 2–6 и не 0; средняя скука среднего ниже 0,75 и ниже, чем у любопытного; робкий ниже среднего.
- Тесты в Debug; полный прогон `dotnet test` перед PR.
- Ответы и описания — по-русски; никаких подписей об инструменте в коммитах и PR.

## Review Focus

- Угроза при спокойном занятии: курсор-опасность появляется, `flee` должен прервать занятие сразу, хотя текущее намерение в широком круге — тест в задаче 2 (`Interrupted` удерживает только по `keepDelta`).
- Залипание: широкий круг + `momentum` держат одно намерение часами — проверка «не дольше часа подряд» в задаче 3.
- Сон бодрым: мягкий выбор поднимает слабые варианты, `sleep` при усталости ниже 0,4 — проверка в задаче 3.
- Разброс сидов: ритм сходится на 21 и рассыпается на 5 — обе проверки на обоих сидах в задаче 3.
- Конфиг Developer Mode: `keepDelta > delta` или `sharpness = 0` — понятная ошибка, а не тихий сбой (задача 2).

---

### Task 1: Стенд суточного ритма

**Files:**
- Create: `tests/Pigeon.World.Desktop.Tests/TwoMonitorHost.cs` — класс `Host` из `TwoMonitorLifeTests` выносится как `internal sealed class TwoMonitorHost` без изменений поведения.
- Create: `tests/Pigeon.World.Desktop.Tests/CharacterRhythm.cs` — замер и общий фикстур.
- Create: `tests/Pigeon.World.Desktop.Tests/CharacterRhythmTests.cs`
- Modify: `tests/Pigeon.World.Desktop.Tests/TwoMonitorLifeTests.cs` — использует `TwoMonitorHost`.

**Interfaces:**
- Produces:
  - `internal enum Character { Average, Curious, Timid }` — `Personality.Average`, `{ Curiosity = 100, Boldness = 100 }`, `{ Curiosity = 0, Boldness = 0 }`.
  - `internal sealed record RhythmRun(Character Character, ulong Seed, double MeanBoredom, int Flights, long? FirstFlightTick, bool HasFavorite, int Flees, double MinFatigueAtSleep, long LongestSameIntentTicks)`.
  - `internal static class CharacterRhythm { public static RhythmRun Measure(Character c, ulong seed, long ticks); }` — скука усредняется по каждому тику; `Flights` — `Landings.Count`; `Flees` — число переходов в `IntentKind.Flee`; `MinFatigueAtSleep` — минимальная усталость в тиках входа в `Sleep` (`double.PositiveInfinity`, если сна не было); `LongestSameIntentTicks` — самая длинная серия тиков подряд с одним и тем же `IntentKind`.
  - `public sealed class RhythmFixture` — в конструкторе параллельно (`Parallel.ForEach`, хосты независимы) меряет 6 прогонов: 3 характера × сиды 21 и 5, по 24 ч (`TwoMonitorHost.TicksPerHour = 36_000`); `IReadOnlyList<RhythmRun> Runs`; `RhythmRun Get(Character, ulong)`. Если задана переменная окружения `PIGEON_RHYTHM_REPORT`, пишет туда таблицу всех полей.

- [ ] **Step 1:** Вынести `Host` в `TwoMonitorHost.cs`, `TwoMonitorLifeTests` перевести на него. Запуск: `dotnet test tests/Pigeon.World.Desktop.Tests --filter "FullyQualifiedName~TwoMonitorLifeTests"` — всё зелёное, как до выноса.
- [ ] **Step 2:** Написать `CharacterRhythm`, `RhythmFixture` и тест `CharacterRhythmTests.Fixture_MeasuresAllCharactersOnBothSeeds`: 6 прогонов, у каждого `MeanBoredom` в 0..1, у любопытного `Flights > 0`.
- [ ] **Step 3:** Прогнать с отчётом (замер «до»): `$env:PIGEON_RHYTHM_REPORT = "<scratchpad>\rhythm-before.txt"; dotnet test tests/Pigeon.World.Desktop.Tests --filter "FullyQualifiedName~CharacterRhythmTests"`. Ожидание: PASS, в отчёте скука ~0,93–0,98, перелёты ~120 у среднего и любопытного, 0 у робкого. Засечь время прогона — если больше 3 минут, сказать об этом.
- [ ] **Step 4:** Коммит: «Тесты: стенд суточного ритма трёх характеров на двух мониторах».

### Task 2: Мягкий выбор — `keepDelta` и `sharpness`

**Files:**
- Modify: `src/Pigeon.AI/Behavior/BehaviorConfig.cs` — параметры и `Problems()`.
- Modify: `src/Pigeon.AI/Behavior/BehaviorConfigJson.cs` — `SelectionDto.KeepDelta` (`double?`), `SelectionDto.Sharpness` (`int`, по умолчанию 1).
- Modify: `src/Pigeon.AI/UtilityBrain.cs` — `Pool`, `Decide`, комментарий класса.
- Modify: `src/Pigeon.AI/Behavior/behavior.json` — `"keepDelta": 0.1, "sharpness": 1` (значения пока не меняют поведение) и шапка.
- Test: `tests/Pigeon.AI.Tests/UtilityBrainTests.cs`, `tests/Pigeon.AI.Tests/BehaviorConfigTests.cs`

**Interfaces:**
- Produces: `BehaviorConfig(int TopK, double Delta, double KeepDelta, int Sharpness, double Momentum, TimeSpan TravelCostScale, IReadOnlyList<IntentDefinition> Intents)`.
- Правило `Decide`: круг выбора — как сейчас (`delta`, `topK`); текущее намерение удерживается при `Periodic`/`Interrupted`, только если оно в круге **и** его оценка ≥ `лучшая · (1 − keepDelta)`; иначе розыгрыш с весом `score^sharpness`. `Decision.Pool` — круг выбора, как раньше.

- [ ] **Step 1: Тесты (падают).**
  - `BehaviorConfigTests.Parse_WithoutKeepDeltaAndSharpness_BehavesAsBefore`: JSON без новых полей → `KeepDelta == Delta`, `Sharpness == 1`.
  - `BehaviorConfigTests.Parse_ListsEveryProblemAtOnce` дополнить: `"keepDelta": 0.5` при `"delta": 0.3` и `"sharpness": 0` → обе ошибки в списке (`keepDelta … нужно 0 ≤ keepDelta ≤ delta`, `sharpness … нужно не меньше 1`).
  - `UtilityBrainTests.Sharpness_WeighsOptionsByScoreToThePower`: конфиг `Default with { Delta = 0.6, TopK = 10, Sharpness = 3 }`, голубь `Needs(0.5, 0.5, 0.5)`, цели `Window, Cursor, OtherMonitor`, `Completed`, 4000 сидов `Pcg32(seed, 7)`: частота каждого варианта круга совпадает с `s³ / Σ s³` с точностью 0,03; при `Sharpness = 1` — с `s / Σ s`.
  - `UtilityBrainTests.WideCircle_KeepsTheCurrentIntentOnlyWithinKeepDelta`: конфиг `Default with { Delta = 0.6, KeepDelta = 0.1, TopK = 10, Sharpness = 3 }`; голубь в `Explore` у окна с `Attractiveness`, подобранной так, что его оценка (с `momentum`) — между 0,4 и 0,9 от лучшей (это предусловие проверяется `Assert`); 200 сидов, `Periodic` → хотя бы одно решение выбирает другой вариант; то же с `Interrupted`.
  - Существующие `PeriodicReview_KeepsTheCurrentIntentWhileItIsAmongTheBest` и `Pool_HoldsAtMostTopKWithinDeltaOfTheBest` не меняются и остаются зелёными.
- [ ] **Step 2:** `dotnet test tests/Pigeon.AI.Tests` — новые тесты не компилируются или падают.
- [ ] **Step 3:** Реализовать параметры, разбор, проверки и правило `Decide`. Вес — `Weight(score) = score` умноженный сам на себя `Sharpness` раз.
- [ ] **Step 4:** `dotnet test tests/Pigeon.AI.Tests` и `dotnet test tests/Pigeon.Simulation.Tests` — всё зелёное, **эталонный хеш `0xA5758C8F3889A6F4` не изменился** (при `sharpness 1` и `keepDelta = delta` поведение прежнее).
- [ ] **Step 5:** Коммит: «Utility AI: удержание по keepDelta и острота выбора sharpness».

### Task 3: Баланс скуки под ритм

**Files:**
- Modify: `src/Pigeon.AI/Behavior/behavior.json` — `selection` (`delta` ~0,4, `sharpness` ~3, `topK`), `needs.boredom` у `wander`, `rest`, `groom` (и при нужде остальных), `cooldownSeconds` у `explore`, `relocate`, при нужде веса `novelty`/`homeAttachment`; шапка.
- Modify (только если без этого не сходится): `src/Pigeon.Core/NeedModel.cs` — `BoredomGrowthPerSecond` / влияние характера на снижение; тогда и `NeedModelTests`.
- Modify: `tests/Pigeon.World.Desktop.Tests/CharacterRhythmTests.cs`, `TwoMonitorLifeTests.cs`
- Modify: `tests/Shared/GoldenSimulation.cs` — `ExpectedHash`.
- Modify: `docs/adr/0016-determinism-contract.md` (раздел «Баланс скуки (#93)»), `docs/roadmap/status.md` (строка #93 и хеш).

**Interfaces:**
- Consumes: `RhythmFixture`, `RhythmRun` (задача 1); `keepDelta`, `sharpness` (задача 2).

- [ ] **Step 1: Тесты цели (падают)** в `CharacterRhythmTests` через `IClassFixture<RhythmFixture>`, теории по сидам 21 и 5:
  - `Flights_FollowTheCharacter`: средний 20..30, любопытный 40..60, робкий 2..6; `робкий < средний < любопытный`.
  - `Boredom_StaysBelowTheLimit_AndFollowsTheCharacter`: у среднего `MeanBoredom < 0.75`; `робкий < средний < любопытный`.
  - `TheTimid_KeepsAFavoriteMonitor`: у робкого `HasFavorite`, у любопытного нет.
  - `TheTimid_SettlesBeforeFlying`: `FirstFlightTick` робкого ≥ `TicksPerHour`; у любопытного < `TicksPerHour / 6`.
  - `NoAntiGoals`: у всех `Flees == 0`, `MinFatigueAtSleep >= 0.4`, `LongestSameIntentTicks <= TicksPerHour`.
  - Из `TwoMonitorLifeTests` убрать `TheCuriousFliesOffAtOnce_TheTimidStaysAtHome` и `TheTimidSettlesAtHome_AndGetsAFavoriteMonitor` — их заменяют проверки выше.
- [ ] **Step 2:** Прогон `CharacterRhythmTests` — падают на ритме и скуке (подтверждение, что тесты ловят нынешний баланс).
- [ ] **Step 3: Подбор.** Менять числа `behavior.json`, прогонять стенд с `PIGEON_RHYTHM_REPORT`, пока все проверки шага 1 не пройдут на обоих сидах с запасом — значение не должно стоять у самой границы диапазона. Порядок: сначала `selection` и снятие скуки спокойными занятиями, затем паузы, затем веса `novelty`/`homeAttachment`, последним — `NeedModel`. Итоговый отчёт сохранить как `<scratchpad>\rhythm-after.txt`.
- [ ] **Step 4:** Прогнать `tests/Pigeon.AI.Tests` и `tests/Pigeon.Simulation.Tests`. Тесты, которые закрепляли старые числа (оценки, длительности, пул), исправить только там, где они проверяли значение, а не правило; каждое такое изменение — в описание PR.
- [ ] **Step 5:** Новый эталонный хеш в `GoldenSimulation.ExpectedHash`; раздел ADR-0016 «Баланс скуки (#93)»: что изменилось в `selection` и `needs`, причина, новый хеш; строка и хеш в `status.md`; шапка `behavior.json` описывает `keepDelta`, `sharpness` и новый смысл `delta`.
- [ ] **Step 6:** Коммит: «Баланс скуки: скука колеблется по характеру, перелёты — склонность».

### Task 4: Проверка и PR

- [ ] **Step 1:** `dotnet test` по всему решению — всё зелёное; число тестов записать.
- [ ] **Step 2:** `dotnet build src/Pigeon.Desktop -c Release` — без ошибок.
- [ ] **Step 3:** `git push -u origin feature/93-boredom-balance`; PR с базой `feature/89-home-dwell` (пока #91 не влит), описание по-русски: таблица «до/после» из двух отчётов, выбранные числа, изменённые старые тесты, новый хеш, порядок вливания (#91 → #92 → #93, конфликты с #92 в `UtilityBrain`, шапке `behavior.json`, `status.md`, ADR-0016), `Closes #93`.
- [ ] **Step 4:** Дождаться CI на 6 платформах.
