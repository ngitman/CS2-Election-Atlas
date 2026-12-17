using System;
using System.Collections.Generic;
using System.Linq;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Approval;
using Game.Simulation;

namespace ElectionAtlas.Systems
{
    /// <summary>
    /// How the government's decisions reach the polls. <see cref="GovernmentActionSystem"/> notices them; an interim poll
    /// shows their effect at once, and the month's own poll is the one recorded.
    ///
    /// A budget, tax or fee is judged on the voters the last poll counted, so it needs no census. A building that closes or
    /// opens is felt by the homes around it, so it takes an interim census in the background first, or joins one that is
    /// running. An interim census never stands in for the month's.
    /// </summary>
    public partial class ElectionSystem
    {
        /// <summary>At most one interim census in this many months: about a minute at normal speed, where a month takes 73.</summary>
        private const double kInterimInterval = 1 / 64.0;

        private CountHouseholdDataSystem m_HouseholdCounts;
        [KeepOnReload] private readonly CityRates m_Rates = new CityRates();

        // The voters the last poll counted, kept for interim polls (not saved).
        [KeepOnReload] private GroupTable m_PollTable;
        [KeepOnReload] private DistrictInfo[] m_PollDistricts;

        [KeepOnReload] private bool m_InterimWanted;   // a building changed since the last census looked
        [KeepOnReload] private bool m_InterimOnFinish; // the running read's aggregate has seen it
        private bool m_ReadIsInterim;                  // the running read is only for that
        private double m_LastInterim = double.NegativeInfinity;

        /// <summary>The poll as it stands after the government's latest decision; null when the month's poll says it all. Never saved.</summary>
        public PollRecord Interim
        {
            get => ApprovalEnabled ? m_Interim : null;
            private set => m_Interim = value;
        }

        [KeepOnReload] private PollRecord m_Interim;

        /// <summary>How the city feels now: the interim poll while there is one, otherwise the latest month's.</summary>
        public PollRecord CurrentPoll => Interim ?? Ledger.Polls.Latest;

        /// <summary>The budget that pays for each coverage service, as the city's own buildings show it.</summary>
        internal BudgetKind[] BudgetOfCoverage { get; } = ApprovalContext.DefaultBudgets();

        /// <summary>The player's "Government actions affect approval" option.</summary>
        internal static bool ApprovalEnabled => Mod.Settings?.GovernmentActions ?? true;

        /// <summary>Now, in months, with how far the month has run.</summary>
        internal double NowInMonths => NowMonth + (double)MonthProgress;

        /// <summary>Dev builds: percent added to the unemployment rate voters react to.</summary>
        [KeepOnReload] internal float DevUnemployment { get; set; }

        private static float Sensitivity
        {
            get
            {
                switch (Mod.Settings?.ActionSensitivity ?? ActionSensitivity.Normal)
                {
                    case ActionSensitivity.Mild: return 0.5f;
                    case ActionSensitivity.Strong: return 1.5f;
                    default: return 1f;
                }
            }
        }

        /// <summary>The government's record for a poll or election held now; null when the player switched it off.</summary>
        private ApprovalContext CurrentRecord()
        {
            if (!ApprovalEnabled) return null;
            m_Rates.Read(m_Simulation.frameIndex, CountedResidents, m_HouseholdCounts.UnemploymentRate, m_HouseholdCounts.HomelessnessRate);
            return new ApprovalContext
            {
                Actions = Ledger.Approval.Actions.Actions,
                Now = NowInMonths,
                UnemploymentRate = m_Rates.Unemployment < 0f ? -1f : m_Rates.Unemployment + DevUnemployment,
                HomelessnessRate = m_Rates.Homelessness,
                Sensitivity = Sensitivity,
                BudgetOfCoverage = BudgetOfCoverage,
            };
        }

        /// <summary>The people in the game's household count; 0 when the save held none.</summary>
        private int CountedResidents => m_HouseholdCounts.IsCountDataNotReady() ? 0 : m_HouseholdCounts.MovedInCitizenCount;

        /// <summary>What a census measures for approval; null when the player switched it off.</summary>
        internal VoterReader.ApprovalRead ApprovalRead(bool interim) => !ApprovalEnabled ? null : new VoterReader.ApprovalRead
        {
            Actions = Ledger.Approval.Actions.Actions,
            Weights = m_Config.Approval,
            Time = NowInMonths,
            StepReferences = !interim,
        };

        /// <summary>The government decided something: voters remember it, and an interim poll shows how they take it.</summary>
        internal void RecordActions(IReadOnlyList<GovernmentAction> actions)
        {
            if (actions.Count == 0) return;
            var ledger = Ledger.Approval.Actions;
            foreach (var action in actions)
            {
                ledger.Add(action, m_Config.Approval);
                Mod.DevLog($"[approval] {Describe(action)}: {m_Config.Approval.Points(action):+0.0;-0.0} points to an average voter");
            }
            ledger.Prune(NowInMonths, m_Config.Approval);

            if (string.IsNullOrEmpty(Ledger.GoverningPartyId) || !GovernmentGate.PollsRun(Ledger.State)) return;
            if (m_PollTable == null || actions.Any(a => a.IsLocal)) m_InterimWanted = true;
            if (m_PollTable != null && actions.Any(a => !a.IsLocal)) RunInterimPoll();
        }

        internal static string Describe(GovernmentAction action)
        {
            switch (action.Kind)
            {
                case ActionKind.Budget: return $"{(BudgetKind)action.Key} budget {action.Delta:+0;-0}%";
                case ActionKind.ResidentialTax: return $"residential tax at education level {action.Key} {action.Delta:+0;-0} points";
                case ActionKind.BusinessTax: return $"{(JobSector)action.Key} tax {action.Delta:+0;-0} points";
                case ActionKind.Fee: return $"{(Reliance)action.Key} fee {action.Delta:+0;-0}% of the default";
                default: return $"{(Reliance)action.Key} building at {action.X:0}, {action.Z:0}: {action.Kind}";
            }
        }

        /// <summary>Polls the voters of the last count again, with the government's record as it stands.</summary>
        private void RunInterimPoll()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var poll = ElectionModel.RunPoll(m_PollTable, CurrentParties(), Ledger.GoverningPartyId, ActiveConfig, CurrentCondition(), CurrentRecord());
            Interim = PollRecord.From(poll, NowMonth, Ledger.GoverningPartyId, m_PollDistricts);
            DataVersion++;
            Mod.DevLog($"[approval] interim poll: {poll.Approval:0.0} ({DescribeTerms(poll.Terms)}); model {sw.Elapsed.TotalMilliseconds:0.00} ms");
        }

        private static readonly string[] s_TermNames =
            { "unemployment", "budget", "tax", "fees", "buildings", "coverage", "rent", "commute", "homelessness" };

        internal static string DescribeTerms(TermBreakdown terms) =>
            $"causes {terms.Total:+0.0;-0.0;0}: " + string.Join(", ", s_TermNames.Select((name, t) => $"{name} {terms[t]:+0.0;-0.0;0}"));

        /// <summary>After a step of the running read: once its aggregate is scheduled, it has seen every building decision so far.</summary>
        private void NoteInterimSeen()
        {
            if (!m_InterimWanted || !m_Reader.AllScheduled || m_Reader.Approval == null) return;
            m_InterimWanted = false;
            m_InterimOnFinish = true;
        }

        private void FinishInterim(GroupTable table, DistrictInfo[] districts)
        {
            if (!m_InterimOnFinish) return;
            m_InterimOnFinish = false;
            if (table.TotalVoters == 0 || string.IsNullOrEmpty(Ledger.GoverningPartyId)) return;
            m_PollTable = table;
            m_PollDistricts = districts;
            RunInterimPoll();
        }

        /// <summary>Asked only while nothing is read: m_InterimOnFinish then means a hot reload ended the read that had seen the change.</summary>
        private bool InterimDue => (m_InterimWanted || m_InterimOnFinish) && ApprovalEnabled && GovernmentGate.PollsRun(Ledger.State) &&
            NowInMonths - m_LastInterim >= kInterimInterval;

        /// <summary>A building closed or opened after this census: it can't say how the homes around it feel.</summary>
        private bool MissesBuildings(GroupTable census) => ApprovalEnabled &&
            (census.Approval == null || Ledger.Approval.Actions.Actions.Any(a => a.IsLocal && a.Time > census.Approval.Time));

        private void ForgetInterim()
        {
            m_PollTable = null;
            m_PollDistricts = null;
            Interim = null;
            m_InterimWanted = m_InterimOnFinish = m_ReadIsInterim = false;
            m_LastInterim = double.NegativeInfinity;
        }

#if DEV_TOOLS
        /// <summary>The approval breakdown on a fresh count: the city, and the five districts that lost most.</summary>
        internal string DevApprovalBreakdown(VoterReader reader)
        {
            if (!m_InGame) return "Load a city first.";
            if (!ApprovalEnabled) return "\"Government actions affect approval\" is off in the options.";
            reader.LoadReferences(m_Reader.CopyReferences());
            var table = reader.ReadAll(out _, out var names, approval: ApprovalRead(interim: true));
            if (table.TotalVoters == 0) return "There are no voting-age residents yet.";
            var poll = ElectionModel.RunPoll(table, CurrentParties(), Ledger.GoverningPartyId, ActiveConfig, CurrentCondition(), CurrentRecord());
            var lines = new List<string>
            {
                $"Approval {poll.Approval:0.0}; {DescribeTerms(poll.Terms)}",
                $"Unemployment {m_Rates.Unemployment:0.0}% (dev +{DevUnemployment:0}), homeless {m_Rates.Homelessness:0.0}%, governing {Ledger.GoverningPartyId ?? "nobody (so nobody is blamed)"}",
            };
            lines.AddRange(poll.Districts.Where(d => d.Respondents > 0).OrderBy(d => d.Terms.Total).Take(5)
                .Select(d => $"{names[d.District]}: {d.Approval:0.0}; {DescribeTerms(d.Terms)}"));
            foreach (string line in lines) Mod.DevLog($"[approval] {line}");
            return string.Join("\n", lines);
        }

        /// <summary>The raw coverage, rent, commute and unemployment numbers, to check the weights against the game's own scales.</summary>
        internal string DevApprovalInputs(VoterReader reader)
        {
            if (!m_InGame) return "Load a city first.";
            if (!ApprovalEnabled) return "\"Government actions affect approval\" is off in the options.";
            reader.ReadAll(out _, out _, approval: ApprovalRead(interim: true));
            string inputs = reader.DevApprovalInputs();
            foreach (string line in inputs.Split('\n')) Mod.DevLog($"[approval] {line}");
            return inputs;
        }

        /// <summary>The unemployment rate voters react to, in percent (negative: unknown), and whether it can be true: a city
        /// with many jobless voters can't have none.</summary>
        internal (float Rate, bool Plausible) DevUnemploymentRate()
        {
            float rate = CurrentRecord()?.UnemploymentRate ?? -1f;
            long jobless = m_PollTable?.Groups.Where(g => g.Job == JobSector.Unemployed).Sum(g => (long)g.Count) ?? 0;
            return (rate, rate > 0f || jobless * 50 < (m_PollTable?.TotalVoters ?? 0));
        }

        internal string DevActions()
        {
            var actions = Ledger.Approval.Actions.Actions;
            if (actions.Count == 0) return "Voters hold nothing against the government, and thank it for nothing.";
            var lines = actions.Select(a => $"{Describe(a)}: {m_Config.Approval.PointsLeft(a, NowInMonths):+0.00;-0.00} left after {NowInMonths - a.Time:0.00} months").ToList();
            foreach (string line in lines) Mod.DevLog($"[approval] {line}");
            return string.Join("\n", lines);
        }

        internal string DevClearActions()
        {
            Ledger.Approval.Actions.Clear();
            DevUnemployment = 0f;
            if (m_PollTable != null) RunInterimPoll();
            return "Every government decision is forgotten.";
        }

        internal string DevSetUnemployment(float added)
        {
            DevUnemployment = added;
            if (m_PollTable == null) return $"Voters see unemployment {added:0} points higher. Run a poll to see it.";
            RunInterimPoll();
            return $"Voters see unemployment {added:0} points higher. Approval {Interim.Approval:0.0}.";
        }
#endif
    }
}
