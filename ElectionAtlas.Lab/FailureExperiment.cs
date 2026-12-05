using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ElectionAtlas.Model;

namespace ElectionAtlas.Lab
{
    /// <summary>
    /// The same election with the government working, then failing under each <see cref="FailureReaction"/>: the governing
    /// party's share, turnout and winner by district, strongholds first. Same parties, seed and turnout target throughout.
    /// </summary>
    internal sealed class FailureExperiment
    {
        private readonly GovernmentCondition m_Condition;
        private readonly ModelConfig m_Uniform;
        private readonly ModelConfig m_Uneven;
        private readonly ModelConfig m_SwitchOnly;

        /// <summary>Reads --shutdown-months, --efficiency-gap and the uneven reaction's overrides; null when neither condition option is given.</summary>
        public static FailureExperiment From(IReadOnlyDictionary<string, string> opts)
        {
            string months = Get(opts, "shutdown-months"), gap = Get(opts, "efficiency-gap");
            if (months == null && gap == null) return null;

            var condition = new GovernmentCondition(Parse(months ?? "0"), Parse(gap ?? "0"));
            var cfg = new ModelConfig();
            var weights = new FailureWeights
            {
                LoyaltyScale = Parse(Get(opts, "loyalty-scale") ?? cfg.Failure.LoyaltyScale.ToString(CultureInfo.InvariantCulture)),
                StayHome = Parse(Get(opts, "stay-home") ?? cfg.Failure.StayHome.ToString(CultureInfo.InvariantCulture)),
                Mobilization = Parse(Get(opts, "mobilization") ?? cfg.Failure.Mobilization.ToString(CultureInfo.InvariantCulture)),
            };
            return new FailureExperiment(condition, weights);
        }

        /// <summary>Each arm is the default model with only its reaction to a failing government changed.</summary>
        private FailureExperiment(GovernmentCondition condition, FailureWeights weights)
        {
            m_Condition = condition;
            m_Uniform = new ModelConfig { Failure = new FailureWeights { Reaction = FailureReaction.Uniform } };
            m_Uneven = new ModelConfig { Failure = Copy(weights, FailureReaction.Uneven, weights.StayHome, weights.Mobilization) };
            // Switching alone, to split the governing party's losses into switching and staying home.
            m_SwitchOnly = new ModelConfig { Failure = Copy(weights, FailureReaction.Uneven, 0f, 0f) };
        }

        public void Print(GroupTable table, IReadOnlyList<Party> parties, string incumbent, GoverningRule rule, TurnoutPreset preset,
            ulong seed, string[] names, int outside)
        {
            int gov = parties.ToList().FindIndex(p => p.Id == incumbent);
            if (gov < 0) throw new ArgumentException("--shutdown-months and --efficiency-gap need a governing party: pass --incumbent.");

            // A working City Hall, and every group at its own happiness: the uneven reaction already counts unhappiness, so its
            // working arm is the uniform model's own (they match exactly when no group is below 50).
            var working = ElectionModel.RunElection(table, parties, incumbent, rule, preset, m_Uniform, seed, default, outside);
            var uniform = ElectionModel.RunElection(table, parties, incumbent, rule, preset, m_Uniform, seed, m_Condition, outside);
            var uneven = ElectionModel.RunElection(table, parties, incumbent, rule, preset, m_Uneven, seed, m_Condition, outside);
            var switchOnly = ElectionModel.RunElection(table, parties, incumbent, rule, preset, m_SwitchOnly, seed, m_Condition, outside);
            var w = m_Uneven.Failure;

            Console.WriteLine();
            Console.WriteLine($"  Failing government: {parties[gov].Name} governs · City Hall shut down {m_Condition.ShutdownMonths:0.#} months, " +
                $"efficiency gap {m_Condition.EfficiencyDeficit:P0} · shock {m_Condition.IncumbentPenalty(m_Uniform):0.00}");
            Console.WriteLine($"  Uneven reaction: loyalty scale {w.LoyaltyScale:0.##}, stay home {w.StayHome:0.##}, mobilization {w.Mobilization:0.##}");
            Console.WriteLine($"  {parties[gov].Name} share: working → uniform → uneven · turnout: working → uneven · " +
                "stayed home: of the votes it lost under uneven, the share that stayed home instead of switching");

            const string notASeat = " (not a seat)";
            int width = Math.Max(10, names.Select((n, i) => n.Length + (i == outside ? notASeat.Length : 0)).Max());
            Console.WriteLine($"    {"District".PadRight(width)}  {"Voters",8}  {"Working",7}  {"Uniform",7}  {"Uneven",7}  {"Δ uni",6}  {"Δ unev",6}  " +
                $"{"Turnout",13}  {"Stayed home",11}  Winner");
            foreach (var d in working.Districts.Where(d => d.Votes > 0).OrderByDescending(d => Share(d, gov)))
            {
                int i = d.District;
                PrintRow(names[i] + (i == outside ? notASeat : ""), width, d.Eligible, gov, parties,
                    d, uniform.Districts[i], uneven.Districts[i], switchOnly.Districts[i]);
            }

            Console.WriteLine($"    {"City".PadRight(width)}  {working.Eligible,8:N0}  {working.Shares[gov],7:P1}  {uniform.Shares[gov],7:P1}  {uneven.Shares[gov],7:P1}  " +
                $"{Points(working.Shares[gov], uniform.Shares[gov]),6}  {Points(working.Shares[gov], uneven.Shares[gov]),6}  " +
                $"{working.Turnout,5:P1} → {uneven.Turnout,5:P1}  {StayedHome(working.PartyVotes[gov], switchOnly.PartyVotes[gov], uneven.PartyVotes[gov]),11}");
            Console.WriteLine("    Shares: " + string.Join(" · ", parties.Select((p, i) =>
                $"{p.Name} {working.Shares[i]:P1} → {uniform.Shares[i]:P1} → {uneven.Shares[i]:P1}")));
            Console.WriteLine("    Seats:  " + string.Join(" · ", parties.Select((p, i) =>
                $"{p.Name} {working.DistrictsWon[i]} → {uniform.DistrictsWon[i]} → {uneven.DistrictsWon[i]}")));
            // The switching-only arm has the working turnout, so the other parties' gains there are exactly where switchers went.
            long switched = working.PartyVotes[gov] - switchOnly.PartyVotes[gov];
            if (switched > 0 && parties.Count > 2)
                Console.WriteLine("    Switchers went to: " + string.Join(" · ", parties.Select((p, i) => (p, i)).Where(x => x.i != gov).Select(x =>
                    $"{x.p.Name} {(double)(switchOnly.PartyVotes[x.i] - working.PartyVotes[x.i]) / switched:P0}")));
            Console.WriteLine($"    Governing next: {Name(parties, working.GoverningPartyIndex)} → {Name(parties, uniform.GoverningPartyIndex)} → {Name(parties, uneven.GoverningPartyIndex)}");
        }

        private static void PrintRow(string name, int width, long eligible, int gov, IReadOnlyList<Party> parties,
            DistrictResult working, DistrictResult uniform, DistrictResult uneven, DistrictResult switchOnly)
        {
            float before = Share(working, gov), u = Share(uniform, gov), e = Share(uneven, gov);
            string winners = string.Join(" → ", new[] { working, uniform, uneven }.Select(d => Name(parties, d.WinnerIndex)));
            Console.WriteLine($"    {name.PadRight(width)}  {eligible,8:N0}  {before,7:P1}  {u,7:P1}  {e,7:P1}  {Points(before, u),6}  {Points(before, e),6}  " +
                $"{working.Turnout,5:P1} → {uneven.Turnout,5:P1}  {StayedHome(working.PartyVotes[gov], switchOnly.PartyVotes[gov], uneven.PartyVotes[gov]),11}  {winners}");
        }

        private static string StayedHome(long working, long switchOnly, long uneven)
        {
            long lost = working - uneven;
            return lost > 0 ? $"{(double)(switchOnly - uneven) / lost,11:P0}" : "—";
        }

        private static float Share(DistrictResult d, int party) => d.Votes > 0 ? (float)d.PartyVotes[party] / d.Votes : 0f;

        private static string Points(float before, float after) => $"{(after - before) * 100f:+0.0;-0.0;0.0}";

        private static string Name(IReadOnlyList<Party> parties, int index) => index >= 0 ? parties[index].Name : "—";

        private static FailureWeights Copy(FailureWeights w, FailureReaction reaction, float stayHome, float mobilization)
        {
            return new FailureWeights { Reaction = reaction, LoyaltyScale = w.LoyaltyScale, StayHome = stayHome, Mobilization = mobilization };
        }

        private static string Get(IReadOnlyDictionary<string, string> opts, string key) => opts.TryGetValue(key, out var v) ? v : null;

        private static float Parse(string s)
        {
            if (!float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) || !float.IsFinite(v))
                throw new FormatException($"'{s}' is not a number.");
            return v;
        }
    }
}
