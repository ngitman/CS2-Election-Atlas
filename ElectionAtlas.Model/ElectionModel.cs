using System;
using System.Collections.Generic;
using ElectionAtlas.Model.Approval;

namespace ElectionAtlas.Model
{
    /// <summary>
    /// Runs elections and polls over a <see cref="GroupTable"/>. Uses expected values, not dice:
    /// votes = count x turnout x share, rounded once per district and party. The only randomness is
    /// the citywide turnout shift, drawn from the seed, so the same seed always gives the same result.
    /// </summary>
    public static class ElectionModel
    {
        /// <summary>A seed that is stable for a given save and election.</summary>
        public static ulong MakeSeed(int startingYear, int electionNumber)
        {
            return ((ulong)(uint)startingYear << 32) | (uint)electionNumber;
        }

        public static ElectionResult RunElection(
            GroupTable table,
            IReadOnlyList<Party> parties,
            string incumbentId,
            GoverningRule rule,
            TurnoutPreset preset,
            ModelConfig cfg,
            ulong seed,
            GovernmentCondition condition = default,
            int outsideDistrict = -1,
            ApprovalContext record = null)
            => RunElectionCore(table, parties, incumbentId, rule, preset, cfg, seed, condition, outsideDistrict, record, false, out _);

        /// <summary>Runs the same election and retains the district group rates for precinct allocation.</summary>
        public static ElectionWithRates RunElectionWithRates(
            GroupTable table,
            IReadOnlyList<Party> parties,
            string incumbentId,
            GoverningRule rule,
            TurnoutPreset preset,
            ModelConfig cfg,
            ulong seed,
            GovernmentCondition condition = default,
            int outsideDistrict = -1,
            ApprovalContext record = null)
        {
            RunElectionCore(table, parties, incumbentId, rule, preset, cfg, seed, condition, outsideDistrict, record, true, out var election);
            return election;
        }

        private static ElectionResult RunElectionCore(
            GroupTable table, IReadOnlyList<Party> parties, string incumbentId, GoverningRule rule, TurnoutPreset preset,
            ModelConfig cfg, ulong seed, GovernmentCondition condition, int outsideDistrict, ApprovalContext record, bool retainRates,
            out ElectionWithRates election)
        {
            ValidateInputs(table, parties, cfg);
            int partyCount = parties.Count;
            int districtCount = table.DistrictCount;
            int incumbent = IndexOf(parties, incumbentId);
            float incumbentPenalty = incumbent >= 0 ? condition.IncumbentPenalty(cfg) : 0f;

            var causes = incumbent >= 0 && record != null ? new ApprovalModel(table, cfg.Approval, record) : null;

            var rng = new SplitMix64(seed);
            var presetData = cfg.GetPreset(preset);
            float shift = (float)((rng.NextDouble() * 2.0 - 1.0) * cfg.TurnoutVariation);
            float target = Clamp(presetData.Target + shift, 0.01f, 0.99f);
            var curve = TurnoutModel.Calibrate(table, cfg.Turnout, presetData.ElderlyBoost, target);

            var votes = new double[districtCount * partyCount];
            var eligible = new long[districtCount];
            var shares = new float[partyCount];
            var centers = PlaceCenters.Of(cfg.Lean, table.Traits);

            var groups = table.Groups;
            var groupTurnout = retainRates ? new float[groups.Count] : null;
            var groupGoverningTurnout = retainRates ? new float[groups.Count] : null;
            var groupShares = retainRates ? new float[checked(groups.Count * partyCount)] : null;
            for (int i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                eligible[g.District] += g.Count;

                var lean = LeanModel.Lean(g, cfg.Lean, centers, table.Profile(g.District));
                float points = causes != null ? causes.ForGroup(i).Total : 0f;
                VoteModel.Shares(lean, g.AvgHappiness, parties, incumbent, cfg, shares,
                    incumbentPenalty + Appeal(Math.Max(0f, -points), cfg), out var failure, Appeal(Math.Max(0f, points), cfg));
                // A failing government moves its own voters' turnout and everyone else's apart (FailureWeights).
                float turnout = curve.Turnout(g, failure.Others);
                float governingTurnout = failure.IsNone ? turnout : curve.Turnout(g, failure.Governing);
                double voters = g.Count * (double)turnout;
                double governingVoters = g.Count * (double)governingTurnout;

                if (retainRates)
                {
                    groupTurnout[i] = turnout;
                    groupGoverningTurnout[i] = governingTurnout;
                    Array.Copy(shares, 0, groupShares, i * partyCount, partyCount);
                }

                int row = g.District * partyCount;
                for (int p = 0; p < partyCount; p++)
                    votes[row + p] += (p == incumbent ? governingVoters : voters) * shares[p];
            }

            var districts = new DistrictResult[districtCount];
            var cityVotes = new long[partyCount];
            var districtsWon = new int[partyCount];
            long cityTotal = 0, cityEligible = 0;

            for (int d = 0; d < districtCount; d++)
            {
                var partyVotes = new long[partyCount];
                for (int p = 0; p < partyCount; p++)
                {
                    long v = (long)Math.Round(votes[d * partyCount + p], MidpointRounding.AwayFromZero);
                    partyVotes[p] = v;
                    cityVotes[p] += v;
                }

                var tally = RegionTally.From(partyVotes, eligible[d]);
                // Residents outside every district vote in the city total, but that bucket is not a seat.
                if (tally.HasWinner && d != outsideDistrict) districtsWon[tally.WinnerIndex]++;

                districts[d] = new DistrictResult
                {
                    District = d,
                    Eligible = tally.Eligible,
                    Votes = tally.Votes,
                    Turnout = tally.Turnout,
                    PartyVotes = partyVotes,
                    WinnerIndex = tally.WinnerIndex,
                    Margin = tally.Margin,
                };

                cityTotal += tally.Votes;
                cityEligible += tally.Eligible;
            }

            var cityShares = new float[partyCount];
            for (int p = 0; p < partyCount; p++)
                cityShares[p] = cityTotal > 0 ? (float)((double)cityVotes[p] / cityTotal) : 0f;

            var result = new ElectionResult
            {
                PartyIds = CopyIds(parties),
                Eligible = cityEligible,
                Votes = cityTotal,
                Turnout = cityEligible > 0 ? (float)((double)cityTotal / cityEligible) : 0f,
                TargetTurnout = target,
                PartyVotes = cityVotes,
                Shares = cityShares,
                DistrictsWon = districtsWon,
                Rule = rule,
                GoverningPartyIndex = PickGoverningParty(rule, cityVotes, districtsWon),
                Districts = districts,
                Seed = seed,
            };
            election = retainRates
                ? new ElectionWithRates(result, table, outsideDistrict, incumbent, groupTurnout, groupGoverningTurnout, groupShares)
                : null;
            return result;
        }

        /// <summary>
        /// Monthly poll: voting intention among all voting-age residents (no turnout step) and approval of the
        /// governing party, which starts from the game's happiness and shifts with how much the group prefers
        /// that party over the others. With a <paramref name="record"/>, what the government did and how the city is
        /// doing move both.
        /// </summary>
        public static PollResult RunPoll(GroupTable table, IReadOnlyList<Party> parties, string incumbentId, ModelConfig cfg, GovernmentCondition condition = default,
            ApprovalContext record = null)
        {
            ValidateInputs(table, parties, cfg);
            int partyCount = parties.Count;
            int districtCount = table.DistrictCount;
            int incumbent = IndexOf(parties, incumbentId);
            float incumbentPenalty = incumbent >= 0 ? condition.IncumbentPenalty(cfg) : 0f;
            float approvalPenalty = incumbent >= 0 ? condition.ApprovalPenalty(cfg) : 0f;

            var intention = new double[districtCount * partyCount];
            var approvalSum = new double[districtCount];
            var respondents = new long[districtCount];
            var causes = incumbent >= 0 && record != null ? new ApprovalModel(table, cfg.Approval, record) : null;
            var termSums = new double[districtCount * TermBreakdown.Count];
            var shares = new float[partyCount];
            var preference = new float[partyCount];
            var centers = PlaceCenters.Of(cfg.Lean, table.Traits);

            var groups = table.Groups;
            for (int i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                var lean = LeanModel.Lean(g, cfg.Lean, centers, table.Profile(g.District));
                respondents[g.District] += g.Count;

                float governingPreference = 0f;
                if (incumbent >= 0)
                {
                    // Preference on policy alone: no incumbent bonus, so happiness isn't counted twice.
                    VoteModel.Shares(lean, g.AvgHappiness, parties, -1, cfg, preference);
                    governingPreference = preference[incumbent];
                }

                float approval = Approval(g.AvgHappiness, incumbent >= 0, governingPreference, partyCount, cfg);
                float points = 0f;
                if (causes != null)
                {
                    var terms = causes.ForGroup(i);
                    points = terms.Total;
                    for (int t = 0; t < TermBreakdown.Count; t++)
                        termSums[g.District * TermBreakdown.Count + t] += g.Count * (double)terms[t];
                }
                approval = Clamp(approval - approvalPenalty + points, 0f, 100f);
                approvalSum[g.District] += g.Count * (double)approval;

                VoteModel.Shares(lean, g.AvgHappiness, parties, incumbent, cfg, shares,
                    incumbentPenalty + Appeal(Math.Max(0f, -points), cfg), out _, Appeal(Math.Max(0f, points), cfg));
                int row = g.District * partyCount;
                for (int p = 0; p < partyCount; p++)
                    intention[row + p] += g.Count * (double)shares[p];
            }

            var districts = new DistrictPoll[districtCount];
            var cityIntention = new double[partyCount];
            var cityTerms = new double[TermBreakdown.Count];
            double cityApproval = 0;
            long cityRespondents = 0;

            for (int d = 0; d < districtCount; d++)
            {
                long n = respondents[d];
                var districtIntention = new float[partyCount];
                for (int p = 0; p < partyCount; p++)
                {
                    double v = intention[d * partyCount + p];
                    cityIntention[p] += v;
                    districtIntention[p] = n > 0 ? (float)(v / n) : 0f;
                }

                var districtTerms = new TermBreakdown();
                for (int t = 0; t < TermBreakdown.Count; t++)
                {
                    double v = termSums[d * TermBreakdown.Count + t];
                    cityTerms[t] += v;
                    if (n > 0) districtTerms[t] = (float)(v / n);
                }

                districts[d] = new DistrictPoll
                {
                    Terms = districtTerms,
                    District = d,
                    Respondents = n,
                    Approval = n > 0 ? (float)(approvalSum[d] / n) : 0f,
                    Intention = districtIntention,
                };

                cityApproval += approvalSum[d];
                cityRespondents += n;
            }

            var cityShares = new float[partyCount];
            for (int p = 0; p < partyCount; p++)
                cityShares[p] = cityRespondents > 0 ? (float)(cityIntention[p] / cityRespondents) : 0f;

            var averageTerms = new TermBreakdown();
            for (int t = 0; cityRespondents > 0 && t < TermBreakdown.Count; t++)
                averageTerms[t] = (float)(cityTerms[t] / cityRespondents);

            return new PollResult
            {
                Terms = averageTerms,
                PartyIds = CopyIds(parties),
                Respondents = cityRespondents,
                Approval = cityRespondents > 0 ? (float)(cityApproval / cityRespondents) : 0f,
                Intention = cityShares,
                Districts = districts,
            };
        }

        /// <summary>Approval points as the governing party's appeal to voters, on the scale happiness has there.</summary>
        private static float Appeal(float points, ModelConfig cfg) => points / 50f * cfg.IncumbentWeight;

        /// <summary>
        /// A group's approval of the governing party, 0 to 100. Starts at the game's happiness. Alignment is
        /// partyCount x the group's policy share for the governing party - 1, clamped to -1..+1: 0 at an even
        /// split, +1 when the group clearly prefers the government, -1 when it never would vote for it.
        /// </summary>
        public static float Approval(float avgHappiness, bool hasGovernment, float governingPreference, int partyCount, ModelConfig cfg)
        {
            if (!hasGovernment || partyCount < 2)
                return avgHappiness;

            float alignment = Clamp(partyCount * governingPreference - 1f, -1f, 1f);
            return Clamp(avgHappiness + cfg.ApprovalAlignmentPoints * alignment, 0f, 100f);
        }

        /// <summary>
        /// Who governs given citywide votes and districts won (seats only, never the outside bucket): the popular-vote
        /// leader, or under <see cref="GoverningRule.MostDistricts"/> the party with the most districts, a tie going to
        /// the one with more votes and then to the lower index. Nobody has a district yet: the popular-vote leader.
        /// -1 when nobody voted. Election Night uses it for the provisional leader of a partial count.
        /// </summary>
        public static int PickGoverningParty(GoverningRule rule, long[] cityVotes, int[] districtsWon)
        {
            if (cityVotes == null) throw new ArgumentNullException(nameof(cityVotes));
            if (districtsWon == null) throw new ArgumentNullException(nameof(districtsWon));
            if (districtsWon.Length != cityVotes.Length)
                throw new ArgumentException("Need one district count per party.", nameof(districtsWon));

            int popular = RegionTally.From(cityVotes, 0).WinnerIndex;
            if (rule == GoverningRule.PopularVote || popular < 0)
                return popular;

            int best = -1;
            for (int p = 0; p < districtsWon.Length; p++)
            {
                if (districtsWon[p] == 0) continue;
                if (best < 0 || districtsWon[p] > districtsWon[best]
                    || (districtsWon[p] == districtsWon[best] && cityVotes[p] > cityVotes[best]))
                    best = p;
            }

            return best >= 0 ? best : popular;
        }

        private static void ValidateInputs(GroupTable table, IReadOnlyList<Party> parties, ModelConfig cfg)
        {
            if (table == null) throw new ArgumentNullException(nameof(table));
            if (parties == null) throw new ArgumentNullException(nameof(parties));
            if (cfg == null) throw new ArgumentNullException(nameof(cfg));
            if (parties.Count == 0) throw new ArgumentException("At least one party is needed.", nameof(parties));

            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < parties.Count; i++)
            {
                if (parties[i] == null) throw new ArgumentException("Parties can't be null.", nameof(parties));
                if (!seen.Add(parties[i].Id)) throw new ArgumentException($"Duplicate party id '{parties[i].Id}'.", nameof(parties));
            }
        }

        private static int IndexOf(IReadOnlyList<Party> parties, string id)
        {
            if (string.IsNullOrEmpty(id)) return -1;
            for (int i = 0; i < parties.Count; i++)
                if (string.Equals(parties[i].Id, id, StringComparison.Ordinal))
                    return i;
            return -1;
        }

        private static string[] CopyIds(IReadOnlyList<Party> parties)
        {
            var ids = new string[parties.Count];
            for (int i = 0; i < ids.Length; i++) ids[i] = parties[i].Id;
            return ids;
        }

        private static float Clamp(float v, float min, float max) => v < min ? min : v > max ? max : v;
    }
}
