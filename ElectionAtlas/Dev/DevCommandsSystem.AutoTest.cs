#if DEV_TOOLS
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Colossal.Serialization.Entities;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Approval;
using ElectionAtlas.Systems;
using Game;
using Game.City;
using Game.SceneFlow;
using Game.Simulation;

namespace ElectionAtlas.Dev
{
    /// <summary>
    /// Dev builds only: the autotest that tools/smoke.ps1 starts. When a city finishes loading and the flag file
    /// (<see cref="AutoTestFlag"/>) exists, it is read and deleted, and the checks run over the next frames through the same
    /// methods the Developer buttons call. Each check logs one line, "[autotest] PASS|FAIL|SKIP name: detail", and the run
    /// ends with "[autotest] DONE run=… pass=… fail=… skip=…"; the game then quits if the flag asked for it.
    ///
    /// The checks add an election and a poll and switch the lineup for a moment. First an in-memory save is taken
    /// (<see cref="SaveRoundTrip"/>), and at the end the city's election data is put back from it, which gives exactly
    /// what saving and loading the city would. Months the calendar counts while the test runs are lost with it.
    ///
    /// Without the flag file the cost is one File.Exists per city load and a null check per UI frame.
    /// </summary>
    public partial class DevCommandsSystem
    {
        private const float kCheckTimeoutSeconds = 90f; // a check that's still waiting after this fails
        private const float kWaitSeconds = 10f;          // the longest a check waits for the map to build and draw
        private const float kQuitDelaySeconds = 2f;
        private const int kMaxReplaySteps = 10000;
        private const int kMaxProblems = 5;

        private AutoTestFlag m_Test;          // set from city load until DONE
        private float m_TestStartAt;
        private float m_TestStartedAt = -1f;
        // A List, not Queue<T>: with the toolchain Queue<T> exists in both System and mscorlib (CS0433).
        private readonly List<KeyValuePair<string, Func<IEnumerator>>> m_TestQueue = new List<KeyValuePair<string, Func<IEnumerator>>>();
        private string m_CheckName;
        private IEnumerator m_CheckBody;
        private float m_CheckDeadline;
        private bool m_CheckSilent;           // runs for the others' sake without a line of its own (the save copy, a no-op restore)
        private readonly List<string> m_Problems = new List<string>();
        private string m_CheckNote, m_CheckSkip;
        private int m_Passed, m_Failed, m_Skipped;
        private float m_QuitAt = -1f;

        // What the checks hand on to later ones.
        private SaveRoundTrip.Result m_Before; // the city's election data as a load would read it, taken before anything changed
        private int m_BeforeElections, m_BeforePolls;
        private string m_BeforeLineup;
        private PollResult m_BeforePoll;
        private string[] m_BeforePollNames;
        private DistrictInfo[] m_BeforePollDistricts;
        private bool m_DataChanged;
        private ElectionSnapshot m_TestElection;
        private int m_RefusedBefore;

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            if (mode != GameMode.Game) return;

            AutoTestFlag flag;
            try
            {
                flag = AutoTestFlag.Take();
            }
            catch (Exception e)
            {
                Mod.Log.Warn($"[autotest] FAIL flag: {AutoTestFlag.FilePath} didn't read ({e.Message})");
                Mod.Log.Info("[autotest] DONE run=unreadable pass=0 fail=1 skip=0");
                return;
            }
            if (flag != null) BeginAutoTest(flag);
        }

        protected override void OnUpdate()
        {
            base.OnUpdate();
            if (m_Test != null || m_QuitAt >= 0f) StepAutoTest();
        }

        private void BeginAutoTest(AutoTestFlag flag)
        {
            m_Test = flag;
            m_TestStartAt = RealNow + flag.Delay;
            m_TestStartedAt = -1f;
            m_TestQueue.Clear();
            m_Passed = m_Failed = m_Skipped = 0;
            m_Before = null;
            m_DataChanged = false;
            m_TestElection = null;

            string checks = flag.Checks != null && flag.Checks.Length > 0 ? string.Join(",", flag.Checks) : "all";
            Mod.Log.Info($"[autotest] begin run={flag.Run}: checks {checks}, quit afterwards {(flag.Quit ? "yes" : "no")}, starting in {flag.Delay:0.#} s");

            var unknown = flag.UnknownChecks();
            if (unknown.Length > 0)
                Enqueue("flag", true, () => FailWith($"unknown check(s) {string.Join(", ", unknown)}; known: {string.Join(", ", AutoTestFlag.AllChecks)}"));

            // The save copy always runs first: the restore at the end puts the city back from it.
            Enqueue("save", flag.Wants("save"), CheckSave);
            Enqueue("census", flag.Wants("census"), CheckCensus);
            Enqueue("poll", flag.Wants("poll"), CheckPoll);
            Enqueue("election", flag.Wants("election"), CheckElection);
            Enqueue("approval", flag.Wants("approval"), CheckApproval);
            Enqueue("replay", flag.Wants("replay"), CheckReplay);
            Enqueue("live", flag.Wants("live"), CheckLive);
            Enqueue("map", flag.Wants("map"), CheckMap);
            Enqueue("precincts", flag.Wants("precincts"), CheckPrecincts);
            Enqueue("restore", true, CheckRestore);
            Enqueue("bindings", flag.Wants("bindings"), CheckBindings);
        }

        private void Enqueue(string name, bool wanted, Func<IEnumerator> body)
        {
            if (wanted || name == "save") m_TestQueue.Add(new KeyValuePair<string, Func<IEnumerator>>(wanted ? name : "~" + name, body));
        }

        /// <summary>One step per frame: start the next check, or let the current one run to its next wait.</summary>
        private void StepAutoTest()
        {
            float now = RealNow;
            if (m_QuitAt >= 0f)
            {
                if (now < m_QuitAt) return;
                m_QuitAt = -1f;
                Mod.Log.Info("[autotest] quitting the game");
                GameManager.QuitGame();
                return;
            }
            if (now < m_TestStartAt || !m_Elections.HasLoadedCity || GameManager.instance.isGameLoading) return;
            if (m_TestStartedAt < 0f)
            {
                m_TestStartedAt = now;
                m_RefusedBefore = ShapeGuard.Refused;
            }

            if (m_CheckBody == null)
            {
                if (m_TestQueue.Count == 0)
                {
                    FinishAutoTest(null);
                    return;
                }
                var next = m_TestQueue[0];
                m_TestQueue.RemoveAt(0);
                m_CheckSilent = next.Key.StartsWith("~", StringComparison.Ordinal);
                m_CheckName = next.Key.TrimStart('~');
                m_Problems.Clear();
                m_CheckNote = m_CheckSkip = null;
                m_CheckDeadline = now + kCheckTimeoutSeconds;
                m_CheckBody = next.Value();
            }

            bool waiting;
            try
            {
                waiting = m_CheckBody.MoveNext();
            }
            catch (Exception e)
            {
                Mod.Log.Error(e, $"[autotest] {m_CheckName} threw");
                Fail($"{e.GetType().Name}: {e.Message}");
                waiting = false;
            }
            if (waiting && now > m_CheckDeadline)
            {
                Fail($"still waiting after {kCheckTimeoutSeconds:0} s");
                waiting = false;
            }
            if (!waiting) EndCheck();
        }

        private void EndCheck()
        {
            string name = m_CheckName;
            m_CheckBody = null;
            m_CheckName = null;
            if (m_CheckSilent)
            {
                if (m_Problems.Count > 0) Mod.DevLog($"[autotest] (not reported) {name}: {string.Join("; ", m_Problems)}");
                return;
            }
            if (m_Problems.Count > 0)
            {
                m_Failed++;
                Mod.Log.Warn($"[autotest] FAIL {name}: {OneLine(string.Join("; ", m_Problems))}");
            }
            else if (m_CheckSkip != null)
            {
                m_Skipped++;
                Mod.Log.Info($"[autotest] SKIP {name}: {OneLine(m_CheckSkip)}");
            }
            else
            {
                m_Passed++;
                Mod.Log.Info($"[autotest] PASS {name}: {OneLine(m_CheckNote ?? "ok")}");
            }
        }

        private void FinishAutoTest(string abortReason)
        {
            if (m_Test == null) return;
            if (abortReason != null)
            {
                m_Failed++;
                Mod.Log.Warn($"[autotest] FAIL run: {abortReason}");
            }
            float seconds = m_TestStartedAt >= 0f ? RealNow - m_TestStartedAt : 0f;
            Mod.Log.Info($"[autotest] DONE run={m_Test.Run} pass={m_Passed} fail={m_Failed} skip={m_Skipped} in {seconds:0.0} s");
            m_Status.Update($"Autotest run {m_Test.Run}: {m_Passed} passed, {m_Failed} failed, {m_Skipped} skipped. Details in ElectionAtlas.Mod.log.");
            if (m_Test.Quit) m_QuitAt = RealNow + kQuitDelaySeconds;
            m_Test = null;
            m_TestQueue.Clear();
            m_CheckBody = null;
            m_Before = null;
            m_BeforePoll = null;
            m_TestElection = null;
        }

        /// <summary>Leaving the city ends a run that's still going (its checks need the city).</summary>
        private void AbortAutoTest()
        {
            if (m_Test == null) return;
            if (m_CheckBody != null)
            {
                Fail("the city unloaded during the check");
                EndCheck();
            }
            FinishAutoTest("the city unloaded before the run finished");
        }

        // ---------------------------------------------------------------- outcome helpers

        private void Fail(string problem)
        {
            if (m_Problems.Count < kMaxProblems) m_Problems.Add(problem);
        }

        private void Expect(bool ok, string problem)
        {
            if (!ok) Fail(problem);
        }

        private void Note(string detail) => m_CheckNote = detail;

        private void Skip(string reason) => m_CheckSkip = reason;

        private static string OneLine(string s) => s.Replace("\r", "").Replace("\n", " / ");

        /// <summary>Unscaled seconds since the game started (a system's own Time is the ECS world clock).</summary>
        private static float RealNow => UnityEngine.Time.realtimeSinceStartup;

        /// <summary>The election the replay, live and map checks use: the one the election check held, else the latest.</summary>
        private ElectionSnapshot TestElection => m_TestElection ?? m_Elections.Ledger.Archive.Latest;

        /// <summary>Waits (one frame at a time) until <paramref name="done"/> or <see cref="kWaitSeconds"/>.</summary>
        private static IEnumerator WaitFor(Func<bool> done)
        {
            float until = RealNow + kWaitSeconds;
            while (!done() && RealNow < until) yield return null;
        }

        /// <summary>A check that only fails (the flag's unknown check names).</summary>
        private IEnumerator FailWith(string problem)
        {
            Fail(problem);
            yield break;
        }

        private void RefusedBindings(string when)
        {
            foreach (string binding in ShapeGuard.CheckAll()) Fail($"binding '{binding}' refused {when}");
        }

        // ---------------------------------------------------------------- checks

        /// <summary>The save path: the election data through ElectionStoreSystem's writer and reader in memory, compared with the
        /// live data; then a switched party lineup (as the party editor's Save lineup sets it) the same way.</summary>
        private IEnumerator CheckSave()
        {
            var store = World.GetExistingSystemManaged<ElectionStoreSystem>();
            var live = m_Elections.Ledger;
            var lineup = m_Elections.CurrentParties();
            m_BeforeElections = live.Archive.Count;
            m_BeforePolls = live.Polls.Count;
            m_BeforeLineup = PartyLineupSettings.Write(lineup);
            m_BeforePoll = m_Elections.LatestPoll;
            m_BeforePollNames = m_Elections.LatestPollDistrictNames;
            m_BeforePollDistricts = m_Elections.LatestPollDistricts;

            Mod.Log.Info("[autotest] the 'Election data saved' and 'Election data read' lines next are in-memory copies; nothing is written to disk");
            var saved = SaveRoundTrip.Run(store, m_Elections);
            m_Before = saved;
            if (saved.Ledger == null)
            {
                Skip(m_Elections.NewerSave != null ? "the city keeps a newer build's election data, which this build can't compare"
                    : "Save election data is off in Options, so a save holds none to compare");
                yield break;
            }
            Expect(saved.BytesRead == saved.Bytes, $"the reader used {saved.BytesRead:N0} of {saved.Bytes:N0} bytes");
            foreach (string difference in SaveRoundTrip.Differences(live, lineup, saved)) Fail($"differs after loading: {difference}");
            if (m_CheckSilent) yield break; // only the copy for the restore was wanted

            var other = m_BeforeLineup == PartyLineupSettings.Write(Setting.FourPartyPreset) ? Setting.TwoPartyPreset : Setting.FourPartyPreset;
            m_DataChanged = true;
            m_Elections.SetCityParties(other);
            try
            {
                var switched = SaveRoundTrip.Run(store, m_Elections);
                Expect(switched.Ledger?.Parties != null && PartyLineupSettings.Write(switched.Ledger.Parties) == PartyLineupSettings.Write(other),
                    $"a switched {other.Length}-party lineup didn't come back from the save");
            }
            finally
            {
                m_Elections.SetCityParties(lineup);
            }

            Note($"{saved.Bytes:N0} bytes in memory: {live.Archive.Count} election(s), {live.Polls.Count} poll(s) and the {lineup.Length}-party lineup " +
                $"read back the same; a switched {other.Length}-party lineup did too");
        }

        /// <summary>The census read (the reader dev commands use): consistent counts, Burst code, and voters to test with.</summary>
        private IEnumerator CheckCensus()
        {
            var sw = Stopwatch.StartNew();
            var table = m_Reader.ReadAll(out var districts, out var names);
            double ms = sw.Elapsed.TotalMilliseconds;

            long counted = 0;
            bool inRange = true;
            foreach (var group in table.Groups)
            {
                counted += group.Count;
                if (group.District < 0 || group.District >= table.DistrictCount) inRange = false;
            }
            Expect(table.DistrictCount == districts.Length && names.Length == districts.Length,
                $"{table.DistrictCount} districts in the table, {districts.Length} ids, {names.Length} names");
            Expect(counted == table.TotalVoters, $"the groups hold {counted:N0} voters, the table says {table.TotalVoters:N0}");
            Expect(inRange, "a voter group points outside the district list");
            Expect(m_Reader.LastReadUsedBurst, "the read fell back to managed code (Burst code didn't run)");
            Expect(table.TotalVoters > 0, "the city has no voting-age residents; load a city with residents");

            // The game also counts the homeless, so the two never match exactly; missing a quarter means a whole kind of household is skipped.
            var stats = m_Reader.Stats;
            long residents = (long)stats.Children + stats.Teens + stats.Adults + stats.Elderly;
            int population = EntityManager.GetComponentData<Population>(World.GetExistingSystemManaged<CitySystem>().City).m_Population;
            Expect(residents * 4 >= population * 3L, $"the census found {residents:N0} residents in homes, but the city's population is {population:N0}");
            Note($"{table.TotalVoters:N0} voters in {table.Groups.Count:N0} groups and {districts.Count(d => d.IsSeat)} districts; " +
                $"{stats.Households:N0} households, {residents:N0} residents of the city's {population:N0}, read in {ms:0.0} ms with Burst");
            yield break;
        }

        /// <summary>"Run poll": a poll comes back with sane numbers, and the poll history reaches this month.</summary>
        private IEnumerator CheckPoll()
        {
            m_DataChanged = true;
            var parties = m_Elections.CurrentParties();
            var previous = m_Elections.LatestPoll;
            string status = m_Elections.RunPollNow();
            var poll = m_Elections.LatestPoll;
            if (poll == null || ReferenceEquals(poll, previous))
            {
                Fail(status);
                yield break;
            }
            Expect(poll.Approval >= 0f && poll.Approval <= 100f, $"approval {poll.Approval}");
            Expect(poll.Intention.Length == parties.Length, $"{poll.Intention.Length} intentions for {parties.Length} parties");
            float sum = 0f;
            bool valid = true;
            foreach (float share in poll.Intention)
            {
                sum += share;
                if (float.IsNaN(share) || share < 0f || share > 1f) valid = false;
            }
            Expect(valid && Math.Abs(sum - 1f) < 0.01f, $"vote intentions add up to {sum:0.000}");
            // The ledger keeps a poll only if it's newer than its latest, so a city whose latest poll is dated after today
            // (dev clock moves, then a save) keeps that one; the history must still reach today.
            int now = m_Elections.NowMonth;
            var latest = m_Elections.Ledger.Polls.Latest;
            Expect(latest != null && latest.MonthIndex >= now, $"the poll history ends at {(latest != null ? ElectionSchedule.Format(latest.MonthIndex) : "nothing")}, before today ({ElectionSchedule.Format(now)})");
            Note(latest != null && latest.MonthIndex > now
                ? $"{status} (not added to the history: its latest poll, {ElectionSchedule.Format(latest.MonthIndex)}, is dated after today)"
                : status);
        }

        /// <summary>The government's record: a tax rise, a budget cut, unemployment and a closed clinic each lower approval for
        /// their own reason, the decisions survive a save, and the tax and the budget are put back.</summary>
        private IEnumerator CheckApproval()
        {
            if (!ElectionSystem.ApprovalEnabled)
            {
                Skip("\"Government actions affect approval\" is off in Options");
                yield break;
            }
            m_DataChanged = true;
            m_Elections.RunPollNow();
            if (string.IsNullOrEmpty(m_Elections.Ledger.GoverningPartyId))
            {
                Skip("nobody governs, so nobody can be blamed (run it with the election check)");
                yield break;
            }

            int tax = m_Actions.DevResidentialTax, budget = m_Actions.DevBudget(BudgetKind.HealthcareAndDeathcare);
            m_Elections.DevClearActions();
            var start = m_Elections.Interim;
            if (start == null)
            {
                Fail("no interim poll after a poll");
                yield break;
            }
            var unemployment = m_Elections.DevUnemploymentRate();
            Expect(unemployment.Plausible, $"voters see {unemployment.Rate:0.0}% unemployment, but many of them are out of work: the game hadn't counted yet");
            string changes = $"approval {start.Approval:0.0} with {unemployment.Rate:0.0}% unemployment";
            try
            {
                m_Actions.DevSetResidentialTax(tax + 2);
                var taxed = m_Elections.Interim;
                Expect(m_Elections.Ledger.Approval.Actions.Count > 0, "a tax rise wasn't noticed");
                Expect(taxed.Terms.Tax < 0f && taxed.Approval < start.Approval, $"a tax rise moved approval {start.Approval:0.00} to {taxed.Approval:0.00}, tax {taxed.Terms.Tax:0.00}");
                changes += $", tax +2: {taxed.Approval:0.0}";

                if (budget > 50)
                {
                    m_Actions.DevSetBudget(BudgetKind.HealthcareAndDeathcare, budget - 25);
                    var cut = m_Elections.Interim;
                    Expect(cut.Terms.Budget < 0f && cut.Approval < taxed.Approval, $"a health budget cut moved approval {taxed.Approval:0.00} to {cut.Approval:0.00}, budget {cut.Terms.Budget:0.00}");
                    changes += $", health budget -{budget - m_Actions.DevBudget(BudgetKind.HealthcareAndDeathcare)}: {cut.Approval:0.0}";
                }

                float before = m_Elections.Interim.Terms.Unemployment;
                m_Elections.DevSetUnemployment(5f);
                Expect(m_Elections.Interim.Terms.Unemployment < before, $"unemployment +5 moved its points {before:0.00} to {m_Elections.Interim.Terms.Unemployment:0.00}");
                changes += $", unemployment +5: {m_Elections.Interim.Approval:0.0}";

                string closure = m_Actions.DevRumour(CoverageKind.Healthcare, reopen: false);
                if (m_Elections.Ledger.Approval.Actions.Actions.Any(a => a.Kind == ActionKind.Closure))
                {
                    m_Elections.RunPollNow(); // a full read: the homes around it have to be counted
                    var poll = m_Elections.LatestPoll;
                    Expect(poll.Terms.Buildings < 0f, $"a closed clinic moved approval by {poll.Terms.Buildings:0.000}: {closure}");
                    Expect(poll.Districts.All(d => d.Approval >= 0f && d.Approval <= 100f && !float.IsNaN(d.Terms.Total)), "a district's approval isn't a number from 0 to 100");
                    changes += $", clinic closed: {poll.Approval:0.0}";
                }

                var saved = SaveRoundTrip.Run(World.GetExistingSystemManaged<ElectionStoreSystem>(), m_Elections);
                if (saved.Ledger != null)
                {
                    Expect(saved.BytesRead == saved.Bytes, $"the reader used {saved.BytesRead:N0} of {saved.Bytes:N0} bytes");
                    foreach (string difference in SaveRoundTrip.Differences(m_Elections.Ledger, m_Elections.CurrentParties(), saved))
                        Fail($"differs after loading: {difference}");
                }
            }
            finally
            {
                m_Elections.DevSetUnemployment(0f);
                m_Actions.DevSetResidentialTax(tax);
                if (budget > 50) m_Actions.DevSetBudget(BudgetKind.HealthcareAndDeathcare, budget);
                m_Elections.DevClearActions();
            }
            Expect(m_Actions.DevResidentialTax == tax && m_Actions.DevBudget(BudgetKind.HealthcareAndDeathcare) == budget, "the tax or the health budget wasn't put back");
            Note(changes + "; all put back");
        }

        /// <summary>"Run election": one new election in the archive whose numbers hold together, colored by its winners.</summary>
        private IEnumerator CheckElection()
        {
            m_DataChanged = true;
            var archive = m_Elections.Ledger.Archive;
            int before = archive.Count;
            int number = archive.NextNumber;
            var parties = m_Elections.CurrentParties();
            string status = m_Elections.RunElectionNow();
            var s = m_Elections.Ledger.Archive.Latest;
            if (m_Elections.Ledger.Archive.Count != before + 1 || s == null)
            {
                Fail(status);
                yield break;
            }
            m_TestElection = s;

            Expect(s.Number == number, $"numbered #{s.Number}, expected #{number}");
            Expect(s.Parties.Select(p => p.Id).SequenceEqual(parties.Select(p => p.Id)), "its parties aren't the city's lineup");
            Expect(s.Votes > 0 && s.Votes <= s.Eligible, $"{s.Votes:N0} votes from {s.Eligible:N0} eligible");
            Expect(s.GoverningPartyIndex >= -1 && s.GoverningPartyIndex < s.Parties.Length, $"governing party index {s.GoverningPartyIndex}");
            var tint = m_Elections.Config.Map;
            foreach (var d in s.Districts)
            {
                long sum = d.PartyVotes.Sum();
                Expect(sum == d.Votes && d.Votes >= 0 && d.Votes <= d.Eligible, $"'{d.Name}': {sum:N0} party votes, {d.Votes:N0} votes, {d.Eligible:N0} eligible");
                if (d.WinnerIndex >= 0)
                {
                    Expect(d.PartyVotes.All(v => v <= d.PartyVotes[d.WinnerIndex]), $"'{d.Name}' was given to a party that didn't top it");
                    Expect(d.MapColor == tint.DistrictColor(d.WinnerIndex, s.Parties[d.WinnerIndex].Color, d.Margin),
                        $"'{d.Name}' has a map color that isn't its winner's");
                }
            }

            // The panel takes the new result on its next update (it opens, and starts Election Day when that's the reveal).
            yield return null;
            yield return null;
            RefusedBindings("after the result came in");
            Note(status);
        }

        /// <summary>"Watch latest" then "Step" to the final frame: the count never goes back and ends on the archive's totals.</summary>
        private IEnumerator CheckReplay()
        {
            var election = TestElection;
            if (election == null)
            {
                Skip("no election to replay (add the election check, or load a city that has held one)");
                yield break;
            }
            string status = m_ElectionUI.DevWatchLatest();
            var play = m_ElectionUI.MapReplay;
            if (play == null || play.Night.Snapshot != election)
            {
                Fail($"no replay of election #{election.Number} started ({status})");
                yield break;
            }

            int steps = 0, hours = 0;
            long counted = -1;
            while (!play.IsFinished && steps < kMaxReplaySteps)
            {
                m_ElectionUI.DevStepReplay();
                steps++;
                if (m_ElectionUI.MapReplay != play)
                {
                    Fail($"the replay closed at step {steps}, before its final frame");
                    yield break;
                }
                if (!ShapeGuard.Check("replay", w => w.ElectionDayReplay(play, false)))
                    Fail($"the replay binding was refused at step {steps}");
                if (play.IsVoting)
                {
                    hours++;
                    continue;
                }
                long votes = play.Frame.Votes;
                Expect(votes >= counted, $"the count went down at frame {play.FrameIndex}");
                counted = votes;
            }

            Expect(play.IsFinished, $"not finished after {steps} steps");
            var final = play.Frame;
            Expect(final.IsFinal, "the last frame isn't the final one");
            Expect(final.Votes == election.Votes, $"final count {final.Votes:N0}, archive {election.Votes:N0}");
            Expect(final.SeatsReported == final.SeatCount, $"{final.SeatsReported} of {final.SeatCount} districts reported at the end");
            for (int p = 0; p < election.Parties.Length; p++)
            {
                Expect(final.PartyVotes(p) == election.PartyVotes[p], $"{election.Parties[p].Name}: {final.PartyVotes(p):N0} counted, archive {election.PartyVotes[p]:N0}");
                Expect(final.Seats(p) == election.DistrictsWon[p], $"{election.Parties[p].Name}: {final.Seats(p)} seats, archive {election.DistrictsWon[p]}");
            }
            yield return null; // the binding publishes the final frame
            m_ElectionUI.DevCloseReplay();
            Note($"{steps} steps ({hours} voting hours, {play.Night.FrameCount} count frames of up to {play.Night.WaveSize} districts); " +
                $"final {final.Votes:N0} ballots, every party's votes and seats equal election #{election.Number}");
        }

        /// <summary>"Watch by city clock" (as a scheduled Election Day starts) and the two notice previews: the button beside
        /// Chirper shows while the day is live and goes when it closes; every binding keeps its shape meanwhile.</summary>
        private IEnumerator CheckLive()
        {
            if (TestElection == null)
            {
                Skip("no election to go live with (add the election check, or load a city that has held one)");
                yield break;
            }
            bool notifications = Mod.Settings?.ElectionNotifications ?? true;
            m_ElectionUI.DevWatchCityClock();
            yield return null;
            bool shown = m_ElectionUI.DevLiveButtonShown;
            Expect(shown == notifications, shown ? "the live button shows with notifications off" : "the live button didn't show for a live Election Day");
            m_ElectionUI.DevShowElectionNotice(false);
            yield return null;
            RefusedBindings("with the polls-closed notice up");
            m_ElectionUI.DevShowElectionNotice(true);
            yield return null;
            RefusedBindings("with the results notice up");
            m_ElectionUI.DevCloseReplay();
            yield return null;
            Expect(!m_ElectionUI.DevLiveButtonShown, "the live button stayed after the replay closed");
            Note(notifications
                ? "the button showed for a live Election Day and went when it closed; both notices wrote cleanly"
                : "Election notifications are off in Options: no button, as expected; both notice previews were skipped by the setting");
        }

        /// <summary>The panel's map view: geometry built and drawn, and every district filled with its winner's color at its margin.</summary>
        private IEnumerator CheckMap()
        {
            var election = TestElection;
            if (election == null)
            {
                Skip("no election to map (add the election check, or load a city that has held one)");
                yield break;
            }
            var map = World.GetOrCreateSystemManaged<ElectionMapSystem>();
            long drawsBefore = map.DevProbe().DistrictDraws;
            m_ElectionUI.DevCloseReplay(); // a replay greys districts until they report
            m_ElectionUI.DevShowMap(true);
            var wait = WaitFor(() =>
            {
                var probe = map.DevProbe();
                return probe.Disabled || (probe.DistrictsBuilt && probe.DistrictDraws > drawsBefore);
            });
            while (wait.MoveNext()) yield return null;

            var state = map.DevProbe();
            var shown = m_ElectionUI.ShownElection;
            if (state.Disabled)
                Fail("the map switched itself off (its error is in the log)");
            else
            {
                Expect(state.DistrictsBuilt, $"the geometry wasn't built within {kWaitSeconds:0} s");
                Expect(state.DistrictDraws > drawsBefore, $"nothing was drawn within {kWaitSeconds:0} s");
                Expect(state.DistrictTriangles > 0 && state.Districts > 0, "the map has no district triangles");
                Expect(shown == election, $"the map shows election #{shown?.Number}, not #{election.Number}");
            }

            int districts = 0;
            var missing = new List<string>();
            var wrong = new List<string>();
            if (shown != null && !state.Disabled)
            {
                var tint = m_Elections.Config.Map;
                foreach (var d in shown.Districts)
                {
                    if (!d.IsSeat || d.DistrictId < 0) continue; // outside any district, or a district dissolved since
                    bool hasResult = d.Votes > 0 && d.WinnerIndex >= 0;
                    if (!map.DevTryGetFill(DistrictKey.ToEntity(d.DistrictId), out var fill))
                    {
                        if (hasResult) missing.Add(d.Name);
                        continue;
                    }
                    districts++;
                    uint? rgb = hasResult ? tint.DistrictColor(d.WinnerIndex, shown.Parties[d.WinnerIndex].Color, d.Margin) : (uint?)null;
                    if (fill != ElectionMapSystem.DevDistrictFill(rgb)) wrong.Add(d.Name);
                }
                Expect(missing.Count == 0, $"{missing.Count} district(s) with results aren't on the map: {string.Join(", ", missing.Take(3))}");
                Expect(wrong.Count == 0, $"{wrong.Count} district(s) aren't filled with their winner's color: {string.Join(", ", wrong.Take(3))}");
            }
            RefusedBindings("with the map open");
            m_ElectionUI.DevShowMap(false);
            yield return null;
            Note($"{districts} districts ({state.DistrictTriangles:N0} triangles) built and drawn for election #{shown?.Number}; " +
                "each is filled with its winner's color at its margin, or grey without a result");
        }

        /// <summary>A real election's precinct returns through the map, archived replay and the city's save writer.</summary>
        private IEnumerator CheckPrecincts()
        {
            m_ElectionUI.DevCloseReplay();
            if (!(Mod.Settings?.PrecinctMaps ?? true))
            {
                Skip("Precinct maps is off in Options");
                yield break;
            }
            if (m_TestElection == null && (TestElection?.Precincts.Count ?? 0) == 0)
            {
                m_DataChanged = true;
                m_Elections.RunElectionNow();
                m_TestElection = m_Elections.Ledger.Archive.Latest;
                yield return null;
                m_ElectionUI.DevCloseReplay();
            }
            var election = TestElection;
            if (election == null || !election.Districts.Any(d => d.IsSeat && d.Eligible > 0))
            {
                Skip("no election with voters in drawn districts");
                yield break;
            }

            m_Elections.CollectPrecinctCounts(waitMs: 60000);
            if (election.Precincts.Count == 0)
            {
                Fail("the election did not record precincts");
                yield break;
            }
            foreach (var group in election.Precincts.GroupBy(p => p.District).Where(g => g.Any(p => p.Tally.HasWinner)))
            {
                var district = election.Districts[group.Key];
                for (int p = 0; p < election.Parties.Length; p++)
                    Expect(group.Sum(q => q.PartyVotes[p]) == district.PartyVotes[p], $"'{district.Name}' precincts do not sum to party {p + 1}'s district total");
            }

            var map = World.GetOrCreateSystemManaged<ElectionMapSystem>();
            m_ElectionUI.DevWatchLatest();
            m_ElectionUI.DevMarkReplayLive();
            m_ElectionUI.DevShowMap(true);
            yield return null;
            yield return null;
            Expect(map.PrecinctPreview == null, "the precinct layer was offered before the live count finished");
            m_ElectionUI.DevFinishReplay();
            yield return null;
            yield return null;
            Expect(map.PrecinctPreview != null, "the precinct layer was missing from the posted result");

            m_ElectionUI.DevCloseReplay();
            m_ElectionUI.DevWatchLatest();
            m_ElectionUI.DevShowMap(true);
            yield return null;
            yield return null;
            var preview = map.PrecinctPreview;
            if (preview == null)
            {
                Fail("the archived replay did not offer its precinct layer");
                yield break;
            }
            m_ElectionUI.DevSetMapLayer("precincts");
            Expect(m_ElectionUI.VisiblePrecincts == preview && !preview.IsReported(0, m_ElectionUI.MapReplay),
                "the precinct layer or its unrevealed replay state was wrong");
            var wait = WaitFor(() =>
            {
                var probe = map.DevProbe();
                return probe.Disabled || probe.PrecinctsBuilt;
            });
            while (wait.MoveNext()) yield return null;

            var state = map.DevProbe();
            int expected = preview.Geometry.Triangles.Count;
            Expect(!state.Disabled, "the map switched itself off (its error is in the log)");
            Expect(state.PrecinctsBuilt, $"the precinct layer wasn't built within {kWaitSeconds:0} s");
            Expect(expected > 0 && state.PrecinctTriangles == expected, $"{state.PrecinctTriangles:N0} precinct triangles uploaded for {expected:N0}");
            m_ElectionUI.DevFinishReplay();
            Expect(preview.IsReported(0, m_ElectionUI.MapReplay), "the precinct did not reveal at the end of the replay");
            m_ElectionUI.DevSetMapLayer("districts");
            Expect(m_ElectionUI.VisiblePrecincts == null, "switching back to Districts left the precincts visible");

            var store = World.GetOrCreateSystemManaged<ElectionStoreSystem>();
            var saved = SaveRoundTrip.Run(store, m_Elections);
            if (saved.Ledger != null)
                foreach (string difference in SaveRoundTrip.Differences(m_Elections.Ledger, m_Elections.CurrentParties(), saved))
                    Fail($"precinct save round trip: {difference}");
            RefusedBindings("with the precinct layer showing");
            m_ElectionUI.DevCloseReplay();
            m_ElectionUI.DevShowMap(false);
            yield return null;
            Note($"Election #{election.Number}: {preview.Precincts} precincts, {expected:N0} triangles, live reveal gate, replay, and save round trip");
        }

        /// <summary>Puts the city's election data back from the copy the save check took, so nothing the test added stays.</summary>
        private IEnumerator CheckRestore()
        {
            // Whatever a check that failed half way left open.
            m_ElectionUI.DevCloseReplay();
            if (World.GetOrCreateSystemManaged<ElectionMapSystem>().PrecinctPreview != null) m_ElectionUI.ShowPrecinctMap(null);
            m_ElectionUI.DevShowMap(false);
            if (!m_DataChanged)
            {
                m_CheckSilent = true; // nothing to put back
                yield break;
            }
            if (m_Before == null)
            {
                Fail("no copy of the city's election data was taken, so the test's election and poll stay: quit without saving");
                yield break;
            }
            if (m_Before.Ledger == null)
            {
                Skip("a save holds none of this build's election data now, so nothing the test added can reach one");
                yield break;
            }

            m_Elections.DevRestore(m_Before.Ledger, m_BeforePoll, m_BeforePollNames, m_BeforePollDistricts);
            yield return null; // the panel and the map see the change
            var ledger = m_Elections.Ledger;
            Expect(ledger.Archive.Count == m_BeforeElections, $"{ledger.Archive.Count} elections after, {m_BeforeElections} before");
            Expect(ledger.Polls.Count == m_BeforePolls, $"{ledger.Polls.Count} polls after, {m_BeforePolls} before");
            Expect(PartyLineupSettings.Write(m_Elections.CurrentParties()) == m_BeforeLineup, "the party lineup isn't the one from before");
            Note($"the city's election data is as it was before the test: {m_BeforeElections} election(s), {m_BeforePolls} poll(s), the same lineup");
        }

        /// <summary>Every panel binding writes its fixed shape now, and no write was refused during the whole run.</summary>
        private IEnumerator CheckBindings()
        {
            for (int i = 0; i < 5; i++) yield return null; // let the last real writes go out
            RefusedBindings("at the end of the run");
            int refused = ShapeGuard.Refused - m_RefusedBefore;
            Expect(refused == 0, $"{refused} UI write(s) refused during the run (each logged as \"[dev] UI write ... refused\")");
            Note($"{ShapeGuard.BindingCount} panel bindings checked now; no UI write was refused during the run");
        }
    }
}
#endif
