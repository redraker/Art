using Artisan.RawInformation;
using Artisan.RawInformation.Character;
using System;
using System.Collections.Generic;

namespace Artisan.CraftingLogic.Solvers;

/// <summary>
/// An opt-in Expert solver which compares the existing Expert solver's recommendation
/// with a small set of legal synthesis alternatives using stochastic forward simulations.
/// The existing Expert solver and all of its settings remain untouched.
/// </summary>
public sealed class ExpertProbabilitySolverDefinition : ISolverDefinition
{
    public const string EnglishName = "Expert Recipe Solver (Probability Up)";

    public IEnumerable<ISolverDefinition.Desc> Flavours(CraftState craft)
    {
        if (craft.CraftExpert)
            yield return new(this, 0, 1, "고난이도 확률업",
                craft.StatLevel < 90 ? "Requires Level 90" : !craft.UnlockedManipulation ? "You need to unlock Manipulation" : "");
    }

    public IEnumerable<ISolverDefinition.Desc> Flavours()
    {
        yield return new(this, 0, 1, "고난이도 확률업");
    }

    public Solver Create(CraftState craft, int flavour) => new ExpertProbabilitySolver();
}

/// <summary>
/// Uses the Expert solver, with its configured lookahead, as its baseline. At each step it
/// evaluates the baseline action and legal synthesis alternatives over multiple random
/// action-success and condition rolls. Completion probability is weighted ahead of quality.
/// </summary>
public sealed class ExpertProbabilitySolver : Solver
{
    private const int RolloutCount = 500;
    private const double RequiredConfidenceZScore = 2.576; // conservative 99% confidence threshold
    private const int MaxRolloutSteps = 100;

    private static readonly Skills[] SynthesisCandidates =
    [
        Skills.RapidSynthesis,
        Skills.IntensiveSynthesis,
        Skills.CarefulSynthesis,
        Skills.PrudentSynthesis,
        Skills.Groundwork,
        Skills.BasicSynthesis
    ];

    private ExpertSolver _baseline = new();

    public override void SetActiveProfile(ExpertSolverProfiles.ExpertProfile activeProfile)
        => _baseline.SetActiveProfile(activeProfile);

    public override Solver Clone()
    {
        var clone = (ExpertProbabilitySolver)MemberwiseClone();
        clone._baseline = (ExpertSolver)_baseline.Clone();
        return clone;
    }

    public override Recommendation Solve(CraftState craft, StepState step)
    {
        if (!craft.CraftExpert)
            return _baseline.Solve(craft, step);

        var baselineRecommendation = _baseline.Solve(craft, step);
        if (baselineRecommendation.Action == Skills.None
            || !Array.Exists(SynthesisCandidates, action => action == baselineRecommendation.Action))
            return baselineRecommendation;

        // Only optimize when the baseline is already choosing a progress action.
        // Do not replace openers, buffs, repairs, or quality-building decisions with synthesis.
        var candidates = new List<Skills> { baselineRecommendation.Action };
        foreach (var action in SynthesisCandidates)
        {
            // The profile option is intended to prevent risky Rapid Synthesis as a finisher.
            // It should not suppress a non-finishing Rapid Synthesis alternative.
            var rapidWouldFinish = action == Skills.RapidSynthesis
                && step.Progress + Simulator.CalculateProgress(craft, step, action) >= craft.CraftProgress;
            if (action == Skills.RapidSynthesis
                && rapidWouldFinish
                && !_baseline.ActiveProfile.Settings.RapidSynthYoloAllowed)
                continue;

            if (action != baselineRecommendation.Action && Simulator.CanUseAction(craft, step, action))
                candidates.Add(action);
        }

        if (candidates.Count == 1)
            return baselineRecommendation;

        var baselineScores = EvaluateActionTrials(baselineRecommendation.Action, craft, step);
        var bestAction = baselineRecommendation.Action;
        var bestMeanScore = Mean(baselineScores);

        // Compare paired outcomes from identical random streams. A candidate replaces
        // the baseline only when its 99% confidence lower bound is above zero.
        // This avoids switching on a small, noisy sample advantage.
        for (var i = 1; i < candidates.Count; ++i)
        {
            var candidateScores = EvaluateActionTrials(candidates[i], craft, step);
            var (meanDifference, standardError) = PairedDifference(baselineScores, candidateScores);
            var candidateMeanScore = Mean(candidateScores);

            if (meanDifference - RequiredConfidenceZScore * standardError > 0
                && candidateMeanScore > bestMeanScore)
            {
                bestMeanScore = candidateMeanScore;
                bestAction = candidates[i];
            }
        }

        return bestAction == baselineRecommendation.Action
            ? baselineRecommendation
            : new(bestAction, $"확률업 평가: 기존 추천 {baselineRecommendation.Action.NameOfAction()} 대신 선택");
    }

    private double[] EvaluateActionTrials(Skills firstAction, CraftState craft, StepState initialStep)
    {
        var scores = new double[RolloutCount];

        for (var trial = 0; trial < RolloutCount; ++trial)
        {
            var solver = (ExpertSolver)_baseline.Clone();
            // Evaluate both first actions with the same follow-up rules, without nesting lookahead.
            solver.Lookahead = false;
            var step = initialStep with { };

            // Use the same random stream for every candidate at this exact craft
            // state. Common random numbers make paired comparisons less noisy.
            var random = new Random(CreateTrialSeed(initialStep, trial));

            var (firstResult, nextStep) = Simulator.Execute(
                craft, step, firstAction, RandomRoll(random), RandomRoll(random));

            if (firstResult == Simulator.ExecuteResult.CantUse)
            {
                scores[trial] = 0;
                continue;
            }

            step = nextStep;
            var rolloutCount = 0;

            while (Simulator.Status(craft, step) == Simulator.CraftStatus.InProgress
                   && rolloutCount++ < MaxRolloutSteps)
            {
                var recommendation = solver.Solve(craft, step);
                if (recommendation.Action == Skills.None)
                    break;

                var (result, next) = Simulator.Execute(
                    craft, step, recommendation.Action, RandomRoll(random), RandomRoll(random));

                if (result == Simulator.ExecuteResult.CantUse)
                    break;

                step = next;
            }

            var status = Simulator.Status(craft, step);
            var completed = status is Simulator.CraftStatus.SucceededQ1
                or Simulator.CraftStatus.SucceededQ2
                or Simulator.CraftStatus.SucceededQ3
                or Simulator.CraftStatus.SucceededMaxQuality
                or Simulator.CraftStatus.SucceededSomeQuality
                or Simulator.CraftStatus.SucceededNoQualityReq
                or Simulator.CraftStatus.SucceededMetQualityReq;

            if (!completed || (craft.CraftRequiredQuality > 0 && step.Quality < craft.CraftRequiredQuality))
            {
                scores[trial] = 0;
                continue;
            }

            // Completion remains the primary objective. Once completed, reward the
            // actual expert quality breakpoint reached rather than raw quality ratio.
            // Use the recipe's actual quality breakpoints even when Status reports
            // SucceededMetQualityReq before it can report Q1/Q2/Q3.
            var qualityTierScore = craft.CraftQualityMax > 0 && step.Quality >= craft.CraftQualityMax ? 20_000
                : step.Quality >= craft.CraftQualityMin3 ? 15_000
                : step.Quality >= craft.CraftQualityMin2 ? 10_000
                : step.Quality >= craft.CraftQualityMin1 ? 5_000
                : status == Simulator.CraftStatus.SucceededMetQualityReq ? 2_500
                : 0;

            scores[trial] = 100_000 + qualityTierScore;
        }

        return scores;
    }

    private static double Mean(double[] values)
    {
        double total = 0;
        foreach (var value in values)
            total += value;
        return total / values.Length;
    }

    private static (double MeanDifference, double StandardError) PairedDifference(double[] baseline, double[] candidate)
    {
        double total = 0;
        double totalSquared = 0;
        for (var i = 0; i < baseline.Length; ++i)
        {
            var difference = candidate[i] - baseline[i];
            total += difference;
            totalSquared += difference * difference;
        }

        var mean = total / baseline.Length;
        var variance = Math.Max(0, (totalSquared - baseline.Length * mean * mean) / (baseline.Length - 1));
        return (mean, Math.Sqrt(variance / baseline.Length));
    }

    private static int CreateTrialSeed(StepState step, int trial)
    {
        var stateHash = HashCode.Combine(
            step.Index, step.Progress, step.Quality, step.Durability,
            step.RemainingCP, step.IQStacks, (int)step.Condition, step.PrevComboAction);
        return HashCode.Combine(stateHash, trial);
    }

    private static float RandomRoll(Random random) => (float)random.NextDouble();
}
