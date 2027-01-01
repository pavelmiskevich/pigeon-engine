using Pigeon.AI;
using Pigeon.Simulation;

namespace Pigeon.Desktop;

internal static class DeveloperReport
{
    public static string State(PigeonSimulation simulation, int speed)
    {
        var pigeon = simulation.Pigeon;
        var needs = pigeon.Needs;
        var mood = pigeon.Mood;
        return $"Тик {simulation.Tick}    ·    ×{speed}    ·    {pigeon.Intent}    ·    {simulation.MoodLabel}\r\n" +
            $"Усталость {needs.Fatigue:P0}     Скука {needs.Boredom:P0}     Внимание {needs.Attention:P0}\r\n" +
            $"Тон {mood.Valence:F2}     Возбуждение {mood.Arousal:F2}     Стресс {mood.Stress:F2}";
    }

    public static string Scores(Decision? decision)
    {
        if (decision is null)
        {
            return "Ожидание первого решения…";
        }

        if (decision.Scores.Count == 0)
        {
            return $"Нет доступных вариантов. Выбрано {decision.Choice.Intent}.";
        }

        var matched = false;
        var lines = decision.Scores.OrderByDescending(option => option.Score).Select(option =>
        {
            var chosen = option == decision.Choice;
            matched |= chosen;
            var mark = chosen ? "●" : "○";
            var target = option.Target is { } id ? $" #{id.Value}" : "";
            var factors = string.Join(", ", option.LeadingFactors().Select(f => $"{f.Key} {f.Value:F2}"));
            return $"{mark} {option.Intent}{target}    {option.Score:F3}    {factors}";
        }).ToList();

        if (!matched)
        {
            lines.Insert(0, $"● {decision.Choice.Intent}    {decision.Choice.Score:F3}");
        }

        return string.Join("\r\n", lines);
    }
}
