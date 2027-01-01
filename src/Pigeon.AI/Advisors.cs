using Pigeon.Common.Numerics;
using Pigeon.Core;

namespace Pigeon.AI;

public enum AdvisorLocality { Local, Remote }

public enum AdvisorReason { Chose, Abstain, Invalid, Timeout, Expired, Unavailable, LowConfidence }

public sealed record IntentOption(string Key, IntentKind Intent, AffordanceId? Target, double Utility);

/// <summary>Снимок для одного вопроса. Ключи задаёт каталог, данные окон не передаются.</summary>
public sealed record DecisionRequest(long ContextVersion, MoodLabel Mood, Needs Needs, IReadOnlyList<IntentOption> Options);

public sealed record AdvisorResult(long ContextVersion, AdvisorReason Reason, int Index = -1,
    double Confidence = 0, IReadOnlyList<double>? Probabilities = null, string? ModelSnapshot = null);

public interface IDecisionAdvisor
{
    string Name { get; }
    AdvisorLocality Locality { get; }
    Task<AdvisorResult> AdviseAsync(DecisionRequest request, CancellationToken cancellationToken);
}

public sealed class SimulatedDecisionAdvisor : IDecisionAdvisor
{
    public string Name => "Simulated";
    public AdvisorLocality Locality => AdvisorLocality.Local;

    public Task<AdvisorResult> AdviseAsync(DecisionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Options.Any(o => !double.IsFinite(o.Utility) || o.Utility < 0))
        {
            return Task.FromResult(new AdvisorResult(request.ContextVersion, AdvisorReason.Invalid));
        }

        var total = request.Options.Sum(o => o.Utility);
        if (total <= 0)
        {
            return Task.FromResult(new AdvisorResult(request.ContextVersion, AdvisorReason.Abstain));
        }

        var values = request.Options.Select(o => o.Utility / total).ToArray();
        var best = Array.IndexOf(values, values.Max());
        return Task.FromResult(new AdvisorResult(request.ContextVersion, AdvisorReason.Chose, best, values[best], values, Name));
    }
}

public readonly record struct AdvisorVote(IntentKind Intent, AffordanceId? Target, double Probability);

/// <summary>Проверенный ответ для журнала и воспроизведения. Внешнего текста здесь нет.</summary>
public sealed record Advice
{
    /// <summary>Время жизни совета от момента поступления до тика решения (S0.10).</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(5);

    public Advice(long contextVersion, AdvisorReason reason, string? modelSnapshot, int index, double confidence,
        IReadOnlyList<AdvisorVote> votes, int weight)
    {
        ArgumentNullException.ThrowIfNull(votes);
        var copy = votes.ToArray();
        if (!Enum.IsDefined(reason) || !ValidModel(modelSnapshot) || weight is < 0 or > 8 ||
            !Unit(confidence) || copy.Length > 256 ||
            copy.Any(v => !Enum.IsDefined(v.Intent) || !Unit(v.Probability)) ||
            copy.Select(v => (v.Intent, v.Target)).Distinct().Count() != copy.Length ||
            (copy.Length > 0 && (index < 0 || index >= copy.Length || Math.Abs(copy.Sum(v => v.Probability) - 1) > 0.000001)) ||
            (copy.Length == 0 && (reason == AdvisorReason.Chose || index != -1)) ||
            (reason == AdvisorReason.Chose && string.IsNullOrEmpty(modelSnapshot)))
        {
            throw new ArgumentException("Неверные данные совета.");
        }

        ContextVersion = contextVersion;
        Reason = reason;
        ModelSnapshot = modelSnapshot;
        Index = index;
        Confidence = confidence;
        Votes = Array.AsReadOnly(copy);
        Weight = weight;
    }

    public long ContextVersion { get; }
    public AdvisorReason Reason { get; }
    public string? ModelSnapshot { get; }
    public int Index { get; }
    public double Confidence { get; }
    public IReadOnlyList<AdvisorVote> Votes { get; }
    public int Weight { get; }

    public bool Equals(Advice? other) =>
        other is not null &&
        ContextVersion == other.ContextVersion &&
        Reason == other.Reason &&
        string.Equals(ModelSnapshot, other.ModelSnapshot, StringComparison.Ordinal) &&
        Index == other.Index &&
        Confidence.Equals(other.Confidence) &&
        Weight == other.Weight &&
        Votes.SequenceEqual(other.Votes);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(ContextVersion);
        hash.Add(Reason);
        hash.Add(ModelSnapshot, StringComparer.Ordinal);
        hash.Add(Index);
        hash.Add(Confidence);
        hash.Add(Weight);
        foreach (var vote in Votes)
        {
            hash.Add(vote);
        }

        return hash.ToHashCode();
    }

    private static bool Unit(double n) => double.IsFinite(n) && n is >= 0 and <= 1;

    /// <summary>Проверка безопасного идентификатора модели без привязки ядра к конкретному провайдеру.</summary>
    public static bool ValidModel(string? model) =>
        model is null || (model.Length is > 0 and <= 128 &&
            model.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.' or ':'));

    public static Advice Evaluate(DecisionRequest request, AdvisorResult answer, TimeSpan age, int weight = 1, double threshold = 0)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(answer);
        if (!Unit(threshold))
        {
            throw new ArgumentOutOfRangeException(nameof(threshold));
        }

        Advice Empty(AdvisorReason reason) => new(request.ContextVersion, reason, null, -1, 0, [], weight);
        if (!Enum.IsDefined(answer.Reason))
        {
            return Empty(AdvisorReason.Invalid);
        }

        if (answer.Reason != AdvisorReason.Chose)
        {
            return Empty(answer.Reason);
        }

        if (answer.ContextVersion != request.ContextVersion || answer.Probabilities is not { } probabilities ||
            probabilities.Count != request.Options.Count || probabilities.Count == 0)
        {
            return Empty(AdvisorReason.Invalid);
        }

        var reason = age < TimeSpan.Zero || age > Lifetime ? AdvisorReason.Expired
            : answer.Confidence < threshold ? AdvisorReason.LowConfidence : AdvisorReason.Chose;
        var votes = request.Options.Select((o, i) => new AdvisorVote(o.Intent, o.Target, probabilities[i])).ToArray();
        try
        {
            return new Advice(request.ContextVersion, reason, answer.ModelSnapshot, answer.Index, answer.Confidence, votes, weight);
        }
        catch (ArgumentException)
        {
            return Empty(AdvisorReason.Invalid);
        }
    }

    /// <summary>Сверка с уже отфильтрованными целями и кулдаунами, до отбора лучших K.</summary>
    public IReadOnlyList<ScoredOption> Mix(IReadOnlyList<ScoredOption> options)
    {
        if (Reason != AdvisorReason.Chose || Weight == 0 || options.Count != Votes.Count)
        {
            return options;
        }

        var byTarget = Votes.ToDictionary(v => (v.Intent, v.Target));
        if (options.Any(o => !byTarget.ContainsKey((o.Intent, o.Target))))
        {
            return options;
        }

        return options.Select(o =>
        {
            var p = byTarget[(o.Intent, o.Target)].Probability;
            return o with
            {
                Score = o.Score * DeterministicMath.PowInt(0.001 + p, Weight),
                Factors = [.. o.Factors, new DecisionFactor("advisor", p)],
            };
        }).ToArray();
    }
}
