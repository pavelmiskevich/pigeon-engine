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
        return string.Join("\r\n",
            Ui.Format("State", simulation.Tick, speed, Ui.Text("Intent" + pigeon.Intent), Ui.Text("Mood" + simulation.MoodLabel)),
            Ui.Format("Needs", needs.Fatigue, needs.Boredom, needs.Attention),
            Ui.Format("Mood", mood.Valence, mood.Arousal, mood.Stress));
    }

    public static string Scores(Decision? decision)
    {
        if (decision is null)
        {
            return Ui.Text("Waiting");
        }

        if (decision.Scores.Count == 0)
        {
            return Ui.Format("NoOptions", Ui.Text("Intent" + decision.Choice.Intent));
        }

        return string.Join("\r\n", decision.Scores.OrderByDescending(option => option.Score).Select(option =>
        {
            var mark = option == decision.Choice ? "●" : "○";
            var target = option.Target is { } id ? $" #{id.Value}" : "";
            var factors = string.Join(", ", option.LeadingFactors().Select(f => Ui.Format("Factor", Ui.Text("Factor." + f.Key), f.Value)));
            return Ui.Format("Score", mark, Ui.Text("Intent" + option.Intent), target, option.Score, factors);
        }));
    }
}
