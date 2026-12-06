using System;

namespace ElectionAtlas.Model
{
    /// <summary>
    /// How well the government is working, from the City Hall's state. A shutdown doesn't stop elections;
    /// it costs the governing party approval and votes (design decision, 21 November 2026).
    /// The default value means "working normally".
    /// </summary>
    public readonly struct GovernmentCondition
    {
        public GovernmentCondition(float shutdownMonths, float efficiencyDeficit)
        {
            ShutdownMonths = shutdownMonths < 0f ? 0f : shutdownMonths;
            EfficiencyDeficit = efficiencyDeficit < 0f ? 0f : efficiencyDeficit > 1f ? 1f : efficiencyDeficit;
        }

        /// <summary>Months the City Hall has been shut down (switched off or at zero efficiency) this term.</summary>
        public readonly float ShutdownMonths;

        /// <summary>1 - the City Hall's efficiency while it's open: 0 = fully working, 1 = barely working.</summary>
        public readonly float EfficiencyDeficit;

        public bool IsNormal => ShutdownMonths <= 0f && EfficiencyDeficit <= 0f;

        /// <summary>Approval points the governing party loses.</summary>
        public float ApprovalPenalty(ModelConfig cfg)
        {
            return Math.Min(cfg.ShutdownApprovalCap, ShutdownMonths * cfg.ShutdownApprovalPerMonth)
                + EfficiencyDeficit * cfg.LowEfficiencyApprovalPoints;
        }

        /// <summary>
        /// The shock to the governing party, in the vote model's utility units (the same units as the incumbent bonus).
        /// Under <see cref="FailureReaction.Uniform"/> every voter takes all of it; under
        /// <see cref="FailureReaction.Uneven"/> each group splits it between switching and staying home (see <see cref="FailureWeights"/>).
        /// </summary>
        public float IncumbentPenalty(ModelConfig cfg)
        {
            return Math.Min(cfg.ShutdownIncumbentCap, ShutdownMonths * cfg.ShutdownIncumbentPerMonth)
                + EfficiencyDeficit * cfg.LowEfficiencyIncumbent;
        }
    }

    /// <summary>How voters punish a failing government: a City Hall shut down or inefficient, or unhappy voters.</summary>
    public enum FailureReaction
    {
        /// <summary>Every voter group takes the same cut to the governing party's appeal, so every district swings alike.</summary>
        Uniform,

        /// <summary>
        /// Groups that were torn between the government and its nearest rival switch; its base mostly stays loyal or stays
        /// home; its opponents turn out a little more.
        /// </summary>
        Uneven,
    }

    /// <summary>
    /// The uneven reaction to a failing government (<see cref="FailureReaction.Uneven"/>). Each voter group takes a shock: the
    /// City Hall's <see cref="GovernmentCondition.IncumbentPenalty"/>, plus the group's unhappiness (the incumbent bonus below
    /// 50 happiness). How the group acts on it depends on its lead: the governing party's appeal over its nearest rival's in
    /// that group, in log-odds (0 = torn between them, positive = the government's base, negative = leaning elsewhere).
    /// <list type="bullet">
    /// <item>It acts on <see cref="SwitchShare"/> of the shock by switching, to the parties it already likes next best, in
    /// proportion to their appeal: 1 / (1 + e^(lead / <see cref="LoyaltyScale"/>)). Half for a torn group, little for the base,
    /// nearly all for groups leaning elsewhere, whose few government voters are its least attached.</item>
    /// <item>The government's voters who don't switch turn out less: their log-odds of voting fall by
    /// <see cref="StayHome"/> x the rest of the shock. So a disappointed base stays home rather than changing sides.</item>
    /// <item>Everyone else's log-odds of voting rise by <see cref="Mobilization"/> x the shock.</item>
    /// </list>
    /// The turnout preset still sets the turnout of a city whose government is working. A failing government moves it: down
    /// where its voters stay home, a little up where its opponents live. A working government (City Hall fine, no group
    /// below 50 happiness) gives exactly the same result as <see cref="FailureReaction.Uniform"/>.
    /// </summary>
    public sealed class FailureWeights
    {
        /// <summary>Uneven, with the coefficients below, was signed off by the owner on 2026-12-05 ("We should keep this on").</summary>
        public FailureReaction Reaction = FailureReaction.Uneven;

        /// <summary>How gradually loyalty grows with the lead, in log-odds. At a lead of this much a group switches on 27% of the shock; smaller is sharper.</summary>
        public float LoyaltyScale = 0.5f;

        /// <summary>Turnout log-odds the government's remaining voters lose per unit of shock they don't act on by switching.</summary>
        public float StayHome = 0.3f;

        /// <summary>Turnout log-odds everyone else gains per unit of shock.</summary>
        public float Mobilization = 0.1f;

        /// <summary>The share of the shock a group acts on by switching, 0 to 1, from its lead for the government over its nearest rival.</summary>
        public float SwitchShare(float lead)
        {
            if (LoyaltyScale <= 0f) return lead > 0f ? 0f : lead < 0f ? 1f : 0.5f;
            return (float)(1.0 / (1.0 + Math.Exp(lead / LoyaltyScale)));
        }
    }

    /// <summary>
    /// How a failing government moves one group's turnout, as log-odds added to the group's turnout curve: one offset for the
    /// governing party's voters, one for everyone else's. Both 0 under a working government or <see cref="FailureReaction.Uniform"/>.
    /// </summary>
    public readonly struct FailureTurnout
    {
        public FailureTurnout(float governing, float others)
        {
            Governing = governing;
            Others = others;
        }

        public readonly float Governing;
        public readonly float Others;

        public bool IsNone => Governing == 0f && Others == 0f;
    }
}
