using System;
using System.Collections.Generic;

namespace ElectionAtlas.Model.Precincts
{
    /// <summary>How precincts are drawn (PRECINCTS.md section 4); the owner picks the default after the Lab maps (E4).</summary>
    public enum PrecinctMode : byte
    {
        /// <summary>Spanning-tree splits, best of 16 whole plans by boundary cost.</summary>
        Random = 0,

        /// <summary>Catchments around real civic buildings, balanced by an exact transport solution.</summary>
        PollingPlaces = 1,
    }

    public enum PrecinctSize : byte
    {
        Small = 0,
        Medium = 1,
        Large = 2,
    }

    public sealed class PlanSettings
    {
        private const int kMediumCap = 2_000;
        private const int kMediumPrecinctTarget = 200;

        public PrecinctMode Mode = PrecinctMode.Random;
        public PrecinctSize Size = PrecinctSize.Medium;

        /// <summary>Overrides the size's cap and minimum when positive (tests and Lab sweeps).</summary>
        public int CapOverride, MinimumOverride;

        /// <summary>
        /// Precincts per piece: k = ceil(voters / (cap x TargetPercent / 100)). With the cap itself, a big district's
        /// average precinct sits at 90-100% of the cap, and the last splits have almost no valid edges; 80% leaves room
        /// for whole units (and gives Test City the ~25 precincts PRECINCTS.md estimated at Medium).
        /// </summary>
        public int TargetPercent = 80;

        public int PlansToTry = 16;
        public int MaxAttempts = 50;

        /// <summary>Random mode: improve the kept plan's shapes by re-splitting neighbouring precincts (<see cref="PrecinctRefiner"/>).</summary>
        public bool Refine = true;

        /// <summary>How much a spread-out precinct costs against its border: tenths per metre, like the cut weights.</summary>
        public int SpreadWeight = 10;
        public int MaxPrecinctsPerDistrict = 32;

        /// <summary>Optional minimum average area in square metres, used to size the district's precinct plan.</summary>
        public int MinimumAverageAreaM2;

        /// <summary>Polling place mode: units considered for virtual centers (by voters), and k-medoid swap passes.</summary>
        public int MedoidPool = 256;
        public int SwapPasses = 3;

        public bool IncludePoliceStations;

        /// <summary>Ignore link classes: every link cuts at 1.0 per metre and steps at 1x (tests compare against it).</summary>
        public bool UniformWeights;

        /// <summary>The starting cap for the selected size.</summary>
        public int Cap => CapOverride > 0 ? CapOverride : Size == PrecinctSize.Small ? 750 : Size == PrecinctSize.Large ? 4000 : kMediumCap;

        public int Minimum => MinimumOverride > 0 ? MinimumOverride : Size == PrecinctSize.Small ? 190 : Size == PrecinctSize.Large ? 1000 : 500;

        /// <summary>Scale the cap with the electorate once Medium would need about 200 precincts.</summary>
        public int CapForCity(long eligibleVoters)
        {
            if (CapOverride > 0) return CapOverride;
            long referenceVoters = Math.Max(1, (long)kMediumPrecinctTarget * kMediumCap * TargetPercent / 100);
            long scaledCap = (eligibleVoters * Cap + referenceVoters - 1) / referenceVoters;
            return (int)Math.Max(Cap, scaledCap);
        }

        /// <summary>The minimum for a raised cap: the same share of the cap as the size's (or override's) own minimum.</summary>
        public int MinimumForCap(int cap) => (int)((long)Minimum * cap / Cap);
    }

    public struct Precinct
    {
        public int District;

        /// <summary>1, 2, ... within the district, ordered by voter centroid, north-west first.</summary>
        public int Number;

        public int Voters;
        public int Units;
        public int CentroidX, CentroidZ;

        /// <summary>Polling place mode: the unit the precinct's center sits in; -1 in random mode.</summary>
        public int CenterUnit;

        /// <summary>Polling place mode: the polling place (an input candidate), or -1 for a temporary one.</summary>
        public int PollingPlace;

        /// <summary>The center had no civic building and sat at a voter-weighted medoid; its polling place is the
        /// nearest candidate, possibly one another precinct also uses.</summary>
        public bool VirtualCenter;

        /// <summary>A piece of the district too small for a precinct of its own was merged in: it isn't contiguous.</summary>
        public bool HasExclave;

        /// <summary>One unit with more voters than the cap (a big tower) on its own.</summary>
        public bool Oversized;
    }

    public sealed class DistrictPlanStats
    {
        public int District;
        public PrecinctMode Mode;
        public bool FellBack;
        public string FallbackReason;
        public int Units, Voters, Pieces, PopulatedPieces, ExclavePieces, EmptyExclavePieces;
        public int Precincts, Oversized, Candidates, VirtualCenters;
        public int Cap, Minimum;

        /// <summary>Random mode: splits that needed the minimum halved, and splits that took the closest-to-valid edge.</summary>
        public int Relaxations, LastResorts;

        /// <summary>The same, summed over all the plans drawn (best of 16), not just the one kept.</summary>
        public int RelaxationsAllPlans, LastResortsAllPlans;
        public int TreesDrawn;

        /// <summary>Random mode: neighbouring pairs re-split and single units moved while improving the kept plan.</summary>
        public int Resplits, UnitMoves;

        /// <summary>Polling place mode: centers dropped and the piece re-planned because their catchment came out under the
        /// minimum (a center reached only through another center's unit).</summary>
        public int StarvedCenters;

        /// <summary>Precincts outside [minimum, cap] in the final plan (exclaves included).</summary>
        public int SizeViolations;
        public long CutWeight;
        public double Ms;
    }

    public sealed class PrecinctPlan
    {
        public PlanSettings Settings;
        public ulong Seed;

        /// <summary>Per unit of the block graph: its precinct, or -1 for empty districts and areas outside districts.</summary>
        public int[] UnitPrecinct = Array.Empty<int>();

        public Precinct[] Precincts = Array.Empty<Precinct>();
        public readonly List<DistrictPlanStats> Districts = new List<DistrictPlanStats>();
        public readonly List<string> Log = new List<string>();
        public long CutWeight;
        public double Ms;

        /// <summary>
        /// Moves units to other precincts of their district, keeping the voter and unit counts right; centroids and
        /// numbers stay as drawn. The map's shapes ask for this when a stray piece with homes joins the precinct around
        /// it (<see cref="PrecinctShapes.UnitMoves"/>), so apply them before allocating votes.
        /// </summary>
        public void MoveUnits(BlockGraph graph, IReadOnlyList<UnitMove> moves)
        {
            foreach (var move in moves)
            {
                int from = UnitPrecinct[move.Unit];
                if (from < 0 || from == move.To) continue;
                int voters = graph.Units[move.Unit].Voters;
                Precincts[from].Voters -= voters;
                Precincts[from].Units--;
                Precincts[move.To].Voters += voters;
                Precincts[move.To].Units++;
                UnitPrecinct[move.Unit] = move.To;
            }
        }
    }

    /// <summary>A unit that belongs in another precinct: see <see cref="PrecinctPlan.MoveUnits"/>.</summary>
    public struct UnitMove
    {
        public int Unit, To;
    }
}
