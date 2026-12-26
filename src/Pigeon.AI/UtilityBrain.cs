using Pigeon.AI.Behavior;
using Pigeon.Common.Numerics;
using Pigeon.Common.Randomness;
using Pigeon.Core;
using Pigeon.World.Abstractions;

namespace Pigeon.AI;

/// <summary>Почему решение пересматривается (ТЗ §9.2, «когда пересчитывать»).</summary>
public enum DecisionTrigger
{
    /// <summary>Плановый пересмотр: текущее намерение можно оставить, если оно всё ещё среди лучших.</summary>
    Periodic = 0,

    /// <summary>Намерение завершилось: выбирается новое, без надбавки текущему.</summary>
    Completed = 1,

    /// <summary>Срочная потребность или значимое событие: пересмотр раньше минимальной длительности.</summary>
    Interrupted = 2,

    /// <summary>Цель намерения пропала из мира.</summary>
    TargetGone = 3,

    /// <summary>Мир не смог исполнить намерение: голубь вздрагивает и выбирает другое.</summary>
    Failed = 4,
}

/// <summary>Один фактор оценки — для объяснения решения (ТЗ §9.2, §36).</summary>
/// <param name="Key">Что это: вход consideration (<c>need.boredom</c>), <c>personality</c>, <c>mood</c>, <c>novelty</c>, <c>momentum</c>.</param>
/// <param name="Value">Значение множителя.</param>
public readonly record struct DecisionFactor(string Key, double Value);

/// <summary>Оценённый вариант: намерение, его цель и из чего сложилась оценка.</summary>
public sealed record ScoredOption(IntentKind Intent, AffordanceId? Target, double Score, IReadOnlyList<DecisionFactor> Factors)
{
    /// <summary>
    /// 2–3 ведущих фактора (ТЗ §9.2): самые высокие considerations, кроме постоянных, затем
    /// личность, настроение и новизна, если они заметно подняли оценку.
    /// </summary>
    public IReadOnlyList<DecisionFactor> LeadingFactors(int count = 3) =>
        [.. Factors
            .Where(f => f.Key is not (UtilityBrain.PersonalityFactor or UtilityBrain.MoodFactor or UtilityBrain.NoveltyFactor
                or UtilityBrain.HomeFactor or UtilityBrain.MomentumFactor or UtilityBrain.ConstantFactor))
            .OrderByDescending(f => f.Value)
            .Concat(Factors.Where(f => f.Key is UtilityBrain.PersonalityFactor or UtilityBrain.MoodFactor or UtilityBrain.NoveltyFactor && f.Value >= 1.1)
                .OrderByDescending(f => f.Value))
            .Take(count)];
}

/// <summary>Решение: выбранный вариант, оставлено ли текущее намерение и из чего выбирали.</summary>
public sealed record Decision(ScoredOption Choice, bool KeptCurrent, DecisionTrigger Trigger, IReadOnlyList<ScoredOption> Pool);

/// <summary>
/// Utility AI режима Autonomous (ТЗ §9.2, ADR-0015): оценивает намерения из каталога вместе с
/// доступными целями и выбирает одно. Работает и без мира — тогда остаются намерения без цели.
/// </summary>
/// <remarks>
/// Оценка — произведение considerations с поправкой на их число (иначе намерение с четырьмя
/// множителями всегда проигрывало бы намерению с одним), умноженное на вес трейтов, модификатор
/// настроения, новизну цели (по памяти голубя) и надбавку текущему намерению. Выбор — случайный, с
/// весом «отношение оценки к лучшей в степени <see cref="BehaviorConfig.Sharpness"/>», из лучших
/// <see cref="BehaviorConfig.TopK"/> в пределах <see cref="BehaviorConfig.Delta"/> от лучшего:
/// множители характера и новизны действуют как склонность, а не как порог (#93). При плановом
/// пересмотре и прерывании текущее намерение остаётся, пока оно в пределах
/// <see cref="BehaviorConfig.KeepDelta"/> от лучшего: так голубь не дёргается между близкими
/// вариантами, но и не держится за заметно худший.
/// </remarks>
public sealed class UtilityBrain
{
    public const string PersonalityFactor = "personality";
    public const string MoodFactor = "mood";
    public const string MomentumFactor = "momentum";
    public const string NoveltyFactor = "novelty";
    public const string HomeFactor = "home";
    public const string ConstantFactor = "constant";

    private const double BoldnessRiskShift = 0.5;
    private const double MinMoodModifier = 0.05;

    private readonly BehaviorConfig _config;

    public UtilityBrain(BehaviorConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var problems = config.Problems();
        if (problems.Count > 0)
        {
            throw new BehaviorConfigException(problems);
        }

        _config = config;
    }

    public BehaviorConfig Config => _config;

    /// <summary>Все допустимые варианты с оценками, в стабильном порядке: по намерению, затем по цели.</summary>
    /// <param name="affordances">Текущие affordances мира, упорядоченные по идентификатору.</param>
    /// <param name="lifeSeconds">Возраст голубя: на этот момент считается знакомство с целями.</param>
    public IReadOnlyList<ScoredOption> Score(
        PigeonState pigeon,
        IReadOnlyList<Affordance> affordances,
        IntentCooldowns cooldowns,
        long tick,
        long lifeSeconds,
        bool withMomentum)
    {
        ArgumentNullException.ThrowIfNull(pigeon);
        ArgumentNullException.ThrowIfNull(affordances);
        ArgumentNullException.ThrowIfNull(cooldowns);

        var home = HomeFamiliarity(pigeon, affordances, lifeSeconds);
        var options = new List<ScoredOption>();
        foreach (var intent in _config.Intents)
        {
            if (cooldowns.IsCoolingDown(intent.Kind, tick))
            {
                continue;
            }

            if (!intent.HasTarget)
            {
                options.Add(Evaluate(intent, pigeon, null, lifeSeconds, home, withMomentum));
                continue;
            }

            foreach (var affordance in affordances)
            {
                if (intent.Targets.Contains(affordance.Kind))
                {
                    options.Add(Evaluate(intent, pigeon, affordance, lifeSeconds, home, withMomentum));
                }
            }
        }

        return options;
    }

    /// <summary>
    /// Выбор намерения. Случайность берётся из <paramref name="random"/>, только когда выбирать
    /// действительно приходится, поэтому неизменное решение не сдвигает поток.
    /// </summary>
    public Decision Decide(
        PigeonState pigeon,
        IReadOnlyList<Affordance> affordances,
        IntentCooldowns cooldowns,
        long tick,
        long lifeSeconds,
        DecisionTrigger trigger,
        IRandomSource random)
    {
        ArgumentNullException.ThrowIfNull(random);

        var keepable = trigger is DecisionTrigger.Periodic or DecisionTrigger.Interrupted;
        var options = Score(pigeon, affordances, cooldowns, tick, lifeSeconds, withMomentum: keepable);
        var pool = Pool(options);

        if (pool.Count == 0)
        {
            var idle = new ScoredOption(IntentKind.Wander, null, 0.0, []);
            return new Decision(idle, KeptCurrent: pigeon.Intent == IntentKind.Wander && pigeon.IntentTarget is null, trigger, []);
        }

        if (keepable)
        {
            // Удержание — по узкому кругу keepDelta: в широком круге выбора голубь держался бы за
            // заметно худшее занятие, и угроза или интересная цель ждали бы его конца.
            var keepFrom = pool[0].Score * (1.0 - _config.KeepDelta);
            var current = pool.FirstOrDefault(o => o.Intent == pigeon.Intent && o.Target == pigeon.IntentTarget && o.Score >= keepFrom);
            if (current is not null)
            {
                return new Decision(current, KeptCurrent: true, trigger, pool);
            }
        }

        // Вес нормирован на лучший вариант и посчитан один раз: лучший вес ровно 1.0, и ни
        // переполнение, ни обнуление не могут сбить розыгрыш на худший вариант (#93, ревью).
        var bestScore = pool[0].Score;
        var weights = pool.Select(o => Weight(o.Score, bestScore)).ToArray();
        var total = weights.Sum();
        var roll = random.NextDouble() * total;
        var chosen = pool[^1];
        for (var i = 0; i < pool.Count; i++)
        {
            roll -= weights[i];
            if (roll < 0.0)
            {
                chosen = pool[i];
                break;
            }
        }

        // После завершения, неудачи или пропажи цели то же намерение — новая попытка, а не продолжение.
        var kept = keepable && chosen.Intent == pigeon.Intent && chosen.Target == pigeon.IntentTarget;
        return new Decision(chosen, kept, trigger, pool);
    }

    /// <summary>Длительность нового намерения: равномерно между минимальной и максимальной.</summary>
    public TimeSpan PlanDuration(IntentKind intent, IRandomSource random)
    {
        ArgumentNullException.ThrowIfNull(random);

        var definition = Definition(intent);
        var span = definition.MaxDuration.Ticks - definition.MinDuration.Ticks;
        return TimeSpan.FromTicks(definition.MinDuration.Ticks + (long)(span * random.NextDouble()));
    }

    /// <summary>Как намерение меняет потребности; намерения вне каталога считаются обычной активностью.</summary>
    public NeedEffects EffectsOf(IntentKind intent) => _config.Find(intent)?.Needs ?? NeedEffects.Active;

    public TimeSpan MinDurationOf(IntentKind intent) => _config.Find(intent)?.MinDuration ?? TimeSpan.Zero;

    public TimeSpan CooldownOf(IntentKind intent) => _config.Find(intent)?.Cooldown ?? TimeSpan.Zero;

    private IntentDefinition Definition(IntentKind intent) =>
        _config.Find(intent) ?? throw new ArgumentOutOfRangeException(nameof(intent), intent, "Намерения нет в каталоге.");

    /// <summary>
    /// Вес варианта в розыгрыше: во сколько раз его оценка меньше лучшей, возведённое в целую
    /// степень <see cref="BehaviorConfig.Sharpness"/> двоичным возведением — результат одинаков
    /// на всех платформах (ADR-0016). У лучшего варианта вес ровно 1.0, поэтому ни переполнение,
    /// ни обнуление не могут сломать розыгрыш (#93, ревью); при остроте 1 вес пропорционален оценке.
    /// </summary>
    private double Weight(double score, double best) =>
        DeterministicMath.PowInt(score / best, _config.Sharpness);

    private List<ScoredOption> Pool(IReadOnlyList<ScoredOption> options)
    {
        var positive = options.Where(o => o.Score > 0.0).ToList();
        if (positive.Count == 0)
        {
            return [];
        }

        var best = positive.Max(o => o.Score);
        var threshold = best * (1.0 - _config.Delta);

        // Сортировка устойчивая: при равных оценках порядок — порядок каталога и целей.
        return [.. positive
            .Where(o => o.Score >= threshold)
            .OrderByDescending(o => o.Score)
            .Take(_config.TopK)];
    }

    /// <summary>
    /// Насколько знакома территория, где голубь сейчас: та, на которой лежат предлагаемые миром
    /// насесты и места отдыха (их ключи — места этой территории, <see cref="PlaceKey.Ancestors"/>).
    /// <c>null</c> — мир не показывает, где голубь сидит.
    /// </summary>
    private static double? HomeFamiliarity(PigeonState pigeon, IReadOnlyList<Affordance> affordances, long lifeSeconds)
    {
        double? home = null;
        foreach (var territory in AffordanceTerritories.Home(affordances))
        {
            home = Math.Max(home ?? 0.0, pigeon.Memory.FamiliarityOf(territory, lifeSeconds));
        }

        return home;
    }

    /// <summary>
    /// Новизна цели 0..1: <c>1 − знакомство</c>. Улететь на другую территорию — значит сменить
    /// знакомое на знакомое, если дом знаком не меньше цели, поэтому у
    /// <see cref="AffordanceKind.TerritoryZone"/> та часть знакомства цели, которой не уступает
    /// дом, наполовину нейтрализуется: <c>1 − f + 0,5 · min(f, дом)</c>. Незнакомая территория —
    /// по-прежнему новизна 1; одинаково знакомые дом и цель — около 0,5, и робкого не тянет с
    /// обжитого монитора на чужой; с нового места знакомая цель тянет его обратно.
    /// </summary>
    private static double Novelty(PigeonState pigeon, Affordance target, long lifeSeconds, double? home)
    {
        var familiarity = pigeon.Memory.FamiliarityOf(target.PlaceKey, lifeSeconds);
        return target.Kind == AffordanceKind.TerritoryZone && home is { } here
            ? 1.0 - familiarity + 0.5 * Math.Min(familiarity, here)
            : 1.0 - familiarity;
    }

    /// <summary>Склонность к новому, −1..1: Curiosity и Boldness поровну; у среднего голубя 0.</summary>
    private static double Lean(PigeonState pigeon) => Math.Clamp(
        0.5 * Personality.Centered(pigeon.Personality.Curiosity) + 0.5 * Personality.Centered(pigeon.Personality.Boldness), -1.0, 1.0);

    private ScoredOption Evaluate(IntentDefinition intent, PigeonState pigeon, Affordance? target, long lifeSeconds, double? home, bool withMomentum)
    {
        var factors = new List<DecisionFactor>(intent.Considerations.Count + 4);
        var count = intent.Considerations.Count;
        var compensation = 1.0 - 1.0 / count;
        var score = 1.0;

        foreach (var consideration in intent.Considerations)
        {
            var value = consideration.Curve.Evaluate(Input(consideration.Input, pigeon, target));
            factors.Add(new DecisionFactor(Key(consideration), value));

            // Поправка на число множителей (Dave Mark): каждый тянется к 1 пропорционально недобору.
            score *= value + (1.0 - value) * compensation * value;
        }

        var personality = 1.0;
        foreach (var (trait, weight) in intent.TraitWeights)
        {
            personality *= 1.0 + weight * Personality.Centered(pigeon.Personality[trait]);
        }

        personality = Math.Max(0.0, personality);
        factors.Add(new DecisionFactor(PersonalityFactor, personality));

        var mood = Math.Max(
            MinMoodModifier,
            1.0 + intent.ArousalWeight * (2.0 * pigeon.Mood.Arousal - 1.0) + intent.ValenceWeight * pigeon.Mood.Valence);
        factors.Add(new DecisionFactor(MoodFactor, mood));

        score *= personality * mood;

        if (intent.NoveltyWeight != 0.0 && target is not null)
        {
            // Новизна — отдельный множитель, а не consideration: у среднего голубя он ровно 1 и не
            // занижает исследование относительно других намерений (ТЗ §20, #33).
            var novelty = Novelty(pigeon, target, lifeSeconds, home);
            var factor = 1.0 + intent.NoveltyWeight * (2.0 * novelty - 1.0) * Lean(pigeon);
            factors.Add(new DecisionFactor(NoveltyFactor, factor));
            score *= factor;
        }

        if (intent.HomeAttachmentWeight != 0.0 && target is { Kind: AffordanceKind.TerritoryZone } && home is { } here)
        {
            // Улететь — значит покинуть обжитое: робкого держит дом тем сильнее, чем он знакомее (#89).
            var factor = 1.0 - intent.HomeAttachmentWeight * here * Math.Max(0.0, -Lean(pigeon));
            factors.Add(new DecisionFactor(HomeFactor, factor));
            score *= factor;
        }

        if (withMomentum && pigeon.Intent == intent.Kind && pigeon.IntentTarget == target?.Id)
        {
            score *= 1.0 + _config.Momentum;
            factors.Add(new DecisionFactor(MomentumFactor, 1.0 + _config.Momentum));
        }

        return new ScoredOption(intent.Kind, target?.Id, score, factors);
    }

    private double Input(ConsiderationInput input, PigeonState pigeon, Affordance? target) => input switch
    {
        ConsiderationInput.None => 0.0,
        ConsiderationInput.FatigueNeed => pigeon.Needs.Fatigue,
        ConsiderationInput.BoredomNeed => pigeon.Needs.Boredom,
        ConsiderationInput.AttentionNeed => pigeon.Needs.Attention,
        ConsiderationInput.Valence => pigeon.Mood.Valence,
        ConsiderationInput.Arousal => pigeon.Mood.Arousal,
        ConsiderationInput.Stress => pigeon.Mood.Stress,
        ConsiderationInput.TargetAttractiveness => Target(target).Attractiveness,
        ConsiderationInput.TargetRisk => Math.Clamp(
            Target(target).Risk * (1.0 - BoldnessRiskShift * Personality.Centered(pigeon.Personality.Boldness)), 0.0, 1.0),
        ConsiderationInput.TargetTravel => Math.Min(1.0, Target(target).TravelCost.Ticks / (double)_config.TravelCostScale.Ticks),
        _ => throw new InvalidOperationException($"Неизвестный вход consideration: {input}."),
    };

    private static Affordance Target(Affordance? target) =>
        target ?? throw new InvalidOperationException("Consideration цели у намерения без цели.");

    private static string Key(Consideration consideration) =>
        consideration.Input == ConsiderationInput.None ? ConstantFactor : BehaviorConfigJson.InputName(consideration.Input);
}
