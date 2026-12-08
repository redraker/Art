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
/// Keeps the original Expert solver as its decision-making baseline. At each step it
/// evaluates the baseline action and legal synthesis alternatives over multiple random
/// action-success and condition rolls. Completion probability is weighted ahead of quality.
/// </summary>
public sealed class ExpertProbabilitySolver : Solver
{
    private const int RolloutCount = 16;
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
            if (action == Skills.RapidSynthesis && !_baseline.ActiveProfile.Settings.RapidSynthYoloAllowed)
                continue;

            if (action != baselineRecommendation.Action && Simulator.CanUseAction(craft, step, action))
                candidates.Add(action);
        }

        if (candidates.Count == 1)
            return baselineRecommendation;

        var bestAction = baselineRecommendation.Action;
        var bestScore = EvaluateAction(bestAction, craft, step);

        // Keep the baseline on ties. This prevents sampling noise from needlessly
        // replacing a decision the original solver already considers appropriate.
        for (var i = 1; i < candidates.Count; ++i)
        {
            var score = EvaluateAction(candidates[i], craft, step);
            if (score > bestScore + 0.001)
            {
                bestScore = score;
                bestAction = candidates[i];
            }
        }

        return bestAction == baselineRecommendation.Action
            ? baselineRecommendation
            : new(bestAction, $"확률업 평가: 기존 추천 {baselineRecommendation.Action.NameOfAction()} 대신 선택");
    }

    private double EvaluateAction(Skills firstAction, CraftState craft, StepState initialStep)
    {
        double totalScore = 0;

        for (var trial = 0; trial < RolloutCount; ++trial)
        {
            var solver = (ExpertSolver)_baseline.Clone();
            var step = initialStep with { };

            // Use the same random stream for every candidate at this exact craft
            // state. Common random numbers make action comparisons less noisy.
            var random = new Random(CreateTrialSeed(initialStep, trial));

            var (firstResult, nextStep) = Simulator.Execute(
                craft, step, firstAction, RandomRoll(random), RandomRoll(random));

            if (firstResult == Simulator.ExecuteResult.CantUse)
            {
                totalScore -= 100_000;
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
            var simulatorSucceeded = status is Simulator.CraftStatus.SucceededQ1
                or Simulator.CraftStatus.SucceededQ2
                or Simulator.CraftStatus.SucceededQ3
                or Simulator.CraftStatus.SucceededMaxQuality
                or Simulator.CraftStatus.SucceededSomeQuality
                or Simulator.CraftStatus.SucceededNoQualityReq
                or Simulator.CraftStatus.SucceededMetQualityReq;
            var completed = simulatorSucceeded
                && (craft.CraftRequiredQuality <= 0 || step.Quality >= craft.CraftRequiredQuality);

            var progressRatio = craft.CraftProgress > 0
                ? Math.Clamp((double)step.Progress / craft.CraftProgress, 0, 1)
                : 0;
            var qualityRatio = craft.CraftQualityMax > 0
                ? Math.Clamp((double)step.Quality / craft.CraftQualityMax, 0, 1)
                : 0;

            // Count only Simulator-recognized successful outcomes as completed.
            // Reaching the progress target while missing an expert/collectible
            // minimum-quality requirement is still a failed craft.
            totalScore += completed ? 100_000 : 0;
            totalScore += completed ? qualityRatio * 1_000 : progressRatio * 1_000;

            if (craft.CraftRequiredQuality > 0 && completed && step.Quality >= craft.CraftRequiredQuality)
                totalScore += 250;
        }

        return totalScore / RolloutCount;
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
