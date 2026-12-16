using System;
using System.Collections.Generic;

namespace ElectionAtlas.Model.Approval
{
    /// <summary>The service coverage the game measures at a home, in the order of its own Game.Net.CoverageService.</summary>
    public enum CoverageKind
    {
        Healthcare, FireRescue, Police, Park, PostService, Education, EmergencyShelter, Welfare,
    }

    /// <summary>The budgets a player sets, in the order of the game's own Game.Prefabs.CityService.</summary>
    public enum BudgetKind
    {
        Communications, Districts, Education, Electricity, FireAndRescue, GarbageManagement, HealthcareAndDeathcare,
        Landscaping, ParksAndRecreation, PoliceAndAdministration, Roads, Transportation, WaterAndSewage, Zones,
    }

    /// <summary>Who relies on a service: one row of the reliance table (<see cref="ApprovalWeights.RawReliance"/>). The first
    /// eight match <see cref="CoverageKind"/>.</summary>
    public enum Reliance
    {
        Healthcare, FireRescue, Police, Park, PostService, Education, EmergencyShelter, Welfare,
        School, HigherEducation, Transit, Utilities,
    }

    public enum ActionKind
    {
        /// <summary>Key: <see cref="BudgetKind"/>. Delta: budget points (percent).</summary>
        Budget,

        /// <summary>Key: education level, 0 to 4. Delta: tax points.</summary>
        ResidentialTax,

        /// <summary>Key: <see cref="JobSector"/> (Commercial, Industrial or Office). Delta: tax points.</summary>
        BusinessTax,

        /// <summary>Key: <see cref="Reliance"/>. Delta: percent of the game's default fee.</summary>
        Fee,

        /// <summary>Key: <see cref="Reliance"/>. A service building was switched off or demolished.</summary>
        Closure,

        /// <summary>Key: <see cref="Reliance"/>. A switched-off service building was switched on again.</summary>
        Reopening,

        /// <summary>Key: <see cref="Reliance"/>. A new service building opened.</summary>
        Opening,
    }

    /// <summary>One decision of the city government: what changed, by how much, when and, for a building, where.</summary>
    public readonly struct GovernmentAction
    {
        /// <param name="time">When, in months (<see cref="ElectionSchedule.MonthIndex"/> plus how far the month has run).</param>
        /// <param name="building">The building's id, for closures: reopening the same one cancels the closure.</param>
        /// <param name="range">How far the building's service reaches, in metres.</param>
        public GovernmentAction(ActionKind kind, int key, float delta, double time, long building = 0, float x = 0f, float z = 0f, float range = 0f)
        {
            Kind = kind;
            Key = key;
            Delta = delta;
            Time = time;
            Building = building;
            X = x;
            Z = z;
            Range = range;
        }

        public readonly ActionKind Kind;
        public readonly int Key;
        public readonly float Delta;
        public readonly double Time;
        public readonly long Building;
        public readonly float X, Z, Range;

        /// <summary>Whether it reaches only the homes around a building.</summary>
        public bool IsLocal => Kind == ActionKind.Closure || Kind == ActionKind.Reopening || Kind == ActionKind.Opening;

        /// <summary>Whether this is a decision this build understands: a kind it has, about something that kind can be about.</summary>
        public bool IsValid
        {
            get
            {
                int keys = Kind == ActionKind.Budget ? GovernmentLevers.BudgetCount
                    : Kind == ActionKind.ResidentialTax ? VoterGroup.EducationLevels
                    : Kind == ActionKind.BusinessTax ? GovernmentLevers.BusinessTaxCount
                    : Kind == ActionKind.Fee ? ApprovalWeights.RelianceRows
                    : IsLocal ? ApprovalRow.BuildingRows
                    : 0;
                return Key >= 0 && Key < keys && IsFinite(Delta) && IsFinite(X) && IsFinite(Z) && IsFinite(Range) &&
                    !double.IsNaN(Time) && !double.IsInfinity(Time);
            }
        }

        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    }

    /// <summary>
    /// The government's recent decisions, oldest first. Each one's effect halves over its half-life, and it's dropped once
    /// no voter would notice it. Bounded, so the save stays small.
    /// </summary>
    public sealed class ActionLedger
    {
        public const int Capacity = 64;

        private readonly List<GovernmentAction> m_Actions = new List<GovernmentAction>();

        public IReadOnlyList<GovernmentAction> Actions => m_Actions;
        public int Count => m_Actions.Count;

        /// <summary>Records a decision. A reopening first cancels what is left of that building's closure. When the ledger is
        /// full, the decision with the least effect left makes room.</summary>
        public void Add(GovernmentAction action, ApprovalWeights weights)
        {
            if (weights == null) throw new ArgumentNullException(nameof(weights));
            if (action.Kind == ActionKind.Reopening)
                m_Actions.RemoveAll(a => a.Kind == ActionKind.Closure && a.Building == action.Building);

            m_Actions.Add(action);
            if (m_Actions.Count <= Capacity) return;

            int weakest = 0;
            float least = float.MaxValue;
            for (int i = 0; i < m_Actions.Count; i++)
            {
                float left = weights.LargestEffect(m_Actions[i], action.Time);
                if (left >= least) continue;
                least = left;
                weakest = i;
            }
            m_Actions.RemoveAt(weakest);
        }

        /// <summary>Drops the decisions whose effect is now below <see cref="ApprovalWeights.ForgottenBelow"/> points for every voter.</summary>
        public void Prune(double now, ApprovalWeights weights) =>
            m_Actions.RemoveAll(a => weights.LargestEffect(a, now) < weights.ForgottenBelow);

        public void Clear() => m_Actions.Clear();

        /// <summary>Puts back the decisions a save kept.</summary>
        public void Load(IReadOnlyList<GovernmentAction> actions)
        {
            if (actions == null) throw new ArgumentNullException(nameof(actions));
            if (actions.Count > Capacity) throw new ArgumentException($"More than {Capacity} decisions.", nameof(actions));
            foreach (var action in actions)
                if (!action.IsValid) throw new ArgumentException($"Not a decision: {action.Kind} {action.Key}.", nameof(actions));
            m_Actions.Clear();
            m_Actions.AddRange(actions);
        }
    }

    /// <summary>
    /// Notices settled changes in a list of numbers the player sets (budgets, tax rates, fees). A change counts once two
    /// reads in a row agree, so dragging a slider is one decision.
    /// </summary>
    public sealed class SettledValues
    {
        private float[] m_LastRead;

        /// <summary>The values the last decisions left, or null before the first read.</summary>
        public float[] Settled { get; private set; }

        /// <summary>Takes the values as they are, with no decision: a new city, or a save without them (null: at the next read).</summary>
        public void Reset(float[] values)
        {
            Settled = (float[])values?.Clone();
            m_LastRead = (float[])values?.Clone();
        }

        /// <summary>Compares a read with the last one and calls <paramref name="changed"/> (index, before, after) for each
        /// settled change. The first read, or one of another length, only takes the values.</summary>
        public void Read(float[] values, Action<int, float, float> changed)
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            if (Settled == null || Settled.Length != values.Length)
            {
                Reset(values);
                return;
            }

            for (int i = 0; i < values.Length; i++)
            {
                float value = values[i];
                if (value == m_LastRead[i] && value != Settled[i])
                {
                    float before = Settled[i];
                    Settled[i] = value;
                    changed?.Invoke(i, before, value);
                }
                m_LastRead[i] = value;
            }
        }
    }
}
