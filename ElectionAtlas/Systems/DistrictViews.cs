using System;
using System.Collections.Generic;
using ElectionAtlas.Model;

namespace ElectionAtlas.Systems
{
    /// <summary>One district as the UI shows it: its result in an election, and how it feels now.</summary>
    internal sealed class DistrictView
    {
        public long Id;
        public string Name;
        public long Eligible;
        public long Votes;
        public float Turnout;
        public int Winner = -1;
        public float WinnerShare;
        public float Margin;
        public uint Color;
        public long[] PartyVotes;
        public bool HasApproval;
        public float Approval;
        public float[] Trend; // oldest first; NaN where the district wasn't polled
        public DistrictProfile Profile; // what kind of place it is now (Unknown until a read has seen it)

        /// <summary>False for the outside-any-district bucket: no seat, and nothing on the map to select.</summary>
        public bool IsSeat => Id != DistrictInfo.OutsideId;

        public float Share(int party) => Votes > 0 && PartyVotes != null && party < PartyVotes.Length ? (float)((double)PartyVotes[party] / Votes) : 0f;
    }

    /// <summary>Builds <see cref="DistrictView"/>s from the ledger: snapshot results plus poll approval by district id.</summary>
    internal static class DistrictViews
    {
        public const int TrendMonths = 12;

        /// <param name="now">How the city feels now (<see cref="ElectionSystem.CurrentPoll"/>).</param>
        public static List<DistrictView> ForElection(ElectionLedger ledger, ElectionSnapshot election, IReadOnlyDictionary<long, DistrictProfile> profiles, PollRecord now)
        {
            var list = new List<DistrictView>();
            if (election == null) return list;

            foreach (var d in election.Districts)
            {
                if (d.Eligible <= 0) continue;
                var view = FromSnapshot(d);
                AddApproval(view, ledger, now);
                view.Profile = ProfileOf(profiles, view.Id);
                list.Add(view);
            }

            list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
            return list;
        }

        /// <summary>The district's result in the latest election that included it, plus its approval. Null if it has neither.</summary>
        public static DistrictView ForDistrict(ElectionLedger ledger, long id, string fallbackName,
            IReadOnlyDictionary<long, DistrictProfile> profiles, PollRecord now, out ElectionSnapshot election)
        {
            election = null;
            DistrictView view = null;

            var all = ledger.Archive.All;
            for (int i = all.Count - 1; i >= 0 && view == null; i--)
            {
                foreach (var d in all[i].Districts)
                {
                    if (d.DistrictId != id) continue;
                    view = FromSnapshot(d);
                    election = all[i];
                    break;
                }
            }

            if (view == null)
                view = new DistrictView { Id = id, Name = fallbackName };

            AddApproval(view, ledger, now);
            view.Profile = ProfileOf(profiles, id);
            return view.HasApproval || election != null ? view : null;
        }

        private static DistrictProfile ProfileOf(IReadOnlyDictionary<long, DistrictProfile> profiles, long id) =>
            profiles != null && profiles.TryGetValue(id, out var p) ? p : DistrictProfile.Unknown;

        private static DistrictView FromSnapshot(DistrictSnapshot d)
        {
            var view = new DistrictView
            {
                Id = d.DistrictId,
                Name = d.IsSeat ? d.Name : DistrictInfo.OutsideName, // older results called it "Unassigned"
                Eligible = d.Eligible,
                Votes = d.Votes,
                Turnout = d.Turnout,
                Winner = d.WinnerIndex,
                Margin = d.Margin,
                Color = d.MapColor,
                PartyVotes = d.PartyVotes,
            };
            view.WinnerShare = view.Winner >= 0 ? view.Share(view.Winner) : 0f;
            return view;
        }

        private static void AddApproval(DistrictView view, ElectionLedger ledger, PollRecord now)
        {
            var records = ledger.Polls.Records;
            int start = Math.Max(0, records.Count - TrendMonths);
            view.Trend = new float[records.Count - start];

            for (int i = start; i < records.Count; i++) view.Trend[i - start] = ApprovalIn(records[i], view.Id);

            float current = now != null ? ApprovalIn(now, view.Id) : float.NaN;
            view.HasApproval = !float.IsNaN(current);
            if (view.HasApproval) view.Approval = current;
        }

        /// <summary>A district's approval in a poll; NaN where it wasn't polled.</summary>
        private static float ApprovalIn(PollRecord poll, long district)
        {
            if (poll.DistrictIds == null || poll.DistrictApproval == null) return float.NaN;
            int k = Array.IndexOf(poll.DistrictIds, district);
            return k >= 0 ? poll.DistrictApproval[k] : float.NaN;
        }
    }
}
