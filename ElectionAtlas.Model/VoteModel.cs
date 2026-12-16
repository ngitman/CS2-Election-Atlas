using System;
using System.Collections.Generic;

namespace ElectionAtlas.Model
{
    /// <summary>
    /// Vote choice for one group: P(party i) = exp(u_i) / sum_j exp(u_j), with u_i = -k * d_i + D * (v · p_i) + b_i,
    /// where d is the distance to the party, v · p the dot product of voter and party positions (directional voting,
    /// <see cref="ModelConfig.DirectionWeight"/>), and b the incumbent bonus (governing party only).
    /// </summary>
    public static class VoteModel
    {
        /// <summary>Bonus for the governing party: positive when the group is happy, negative when not.</summary>
        public static float IncumbentBonus(float avgHappiness, ModelConfig cfg)
        {
            return (avgHappiness - 50f) / 50f * cfg.IncumbentWeight;
        }

        /// <summary>
        /// Writes each party's share of the group's vote into <paramref name="sharesOut"/> (same order as
        /// <paramref name="parties"/>). The shares sum to 1. <paramref name="incumbentIndex"/> is -1 when nobody governs.
        /// <paramref name="incumbentPenalty"/> is the shock of a failing City Hall (see GovernmentCondition), applied as
        /// <see cref="FailureWeights.Reaction"/> says.
        /// </summary>
        public static void Shares(Position voter, float avgHappiness, IReadOnlyList<Party> parties, int incumbentIndex, ModelConfig cfg, float[] sharesOut, float incumbentPenalty = 0f)
        {
            Shares(voter, avgHappiness, parties, incumbentIndex, cfg, sharesOut, incumbentPenalty, out _);
        }

        /// <summary>
        /// As above, and gives how a failing government moves the group's turnout (<see cref="FailureTurnout"/>): none under
        /// <see cref="FailureReaction.Uniform"/>, where the whole shock comes off the governing party's appeal.
        /// <paramref name="incumbentGain"/> is credit for what the government did well: it joins the bonus either way.
        /// </summary>
        public static void Shares(Position voter, float avgHappiness, IReadOnlyList<Party> parties, int incumbentIndex, ModelConfig cfg, float[] sharesOut, float incumbentPenalty, out FailureTurnout turnout, float incumbentGain = 0f)
        {
            if (parties == null) throw new ArgumentNullException(nameof(parties));
            if (sharesOut == null || sharesOut.Length < parties.Count)
                throw new ArgumentException("sharesOut must have room for every party.", nameof(sharesOut));

            int n = parties.Count;
            var failure = cfg.Failure;
            bool uneven = failure.Reaction == FailureReaction.Uneven && incumbentIndex >= 0;
            float happiness = IncumbentBonus(avgHappiness, cfg);
            // Uneven: only a happy group's bonus is a plain bonus; unhappiness joins the City Hall's shock below.
            float bonus = (uneven ? Math.Max(0f, happiness) : happiness - incumbentPenalty) + incumbentGain;

            // Softmax, shifted by the largest utility so exp() never overflows.
            float max = float.NegativeInfinity;
            float direction = cfg.DirectionWeight;
            for (int i = 0; i < n; i++)
            {
                var party = parties[i].Position;
                float u = -cfg.DistanceWeight * voter.DistanceTo(party);
                if (direction != 0f) u += direction * (voter.Economic * party.Economic + voter.Social * party.Social);
                if (i == incumbentIndex) u += bonus;
                sharesOut[i] = u;
                if (u > max) max = u;
            }

            turnout = default;
            float shock = uneven ? incumbentPenalty + Math.Max(0f, -happiness) : 0f;
            if (shock > 0f)
            {
                // The lead over the nearest rival decides how much of the shock the group acts on by switching. Lowering the
                // governing party's utility sends those voters to the others in proportion to their appeal. max stays an
                // upper bound, so the softmax below is still safe.
                float rival = float.NegativeInfinity;
                for (int i = 0; i < n; i++)
                    if (i != incumbentIndex && sharesOut[i] > rival) rival = sharesOut[i];

                float switchShare = n > 1 ? failure.SwitchShare(sharesOut[incumbentIndex] - rival) : 0f;
                sharesOut[incumbentIndex] -= shock * switchShare;
                turnout = new FailureTurnout(-failure.StayHome * shock * (1f - switchShare), failure.Mobilization * shock);
            }

            double sum = 0;
            for (int i = 0; i < n; i++)
            {
                double e = Math.Exp(sharesOut[i] - max);
                sharesOut[i] = (float)e;
                sum += e;
            }

            for (int i = 0; i < n; i++)
                sharesOut[i] = (float)(sharesOut[i] / sum);
        }
    }
}
