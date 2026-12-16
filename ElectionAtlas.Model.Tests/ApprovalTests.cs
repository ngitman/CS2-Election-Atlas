using System;
using System.Collections.Generic;
using System.Linq;
using ElectionAtlas.Model.Approval;
using Xunit;

namespace ElectionAtlas.Model.Tests
{
    public class ApprovalTests
    {
        private static readonly ModelConfig Cfg = new ModelConfig();
        private static readonly ApprovalWeights W = new ApprovalWeights();

        private static VoterGroup Group(int district = 0, AgeBand age = AgeBand.Adult, int education = 2, int wealth = 1,
            JobSector job = JobSector.Commercial, int count = 100, float density = 1f) =>
            new VoterGroup(district, age, education, wealth, job, count, 50f, density);

        /// <summary>A table whose groups are normally covered by every service, with any other entries set by <paramref name="fill"/>.</summary>
        private static GroupTable Table(VoterGroup[] groups, Action<float[], int> fill = null, double time = 0)
        {
            var rows = new float[groups.Length * ApprovalRow.Stride];
            for (int g = 0; g < groups.Length; g++)
            {
                int row = g * ApprovalRow.Stride;
                for (int s = 0; s < ApprovalRow.CoverageKinds; s++) rows[row + ApprovalRow.Exposure + s] = 1f;
            }
            fill?.Invoke(rows, ApprovalRow.Stride);
            return new GroupTable(groups.Max(g => g.District) + 1, groups, null, new ApprovalInputs(rows, time));
        }

        private static ApprovalContext Record(params GovernmentAction[] actions) => new ApprovalContext { Actions = actions };

        private static TermBreakdown Terms(GroupTable table, int group, ApprovalContext record) => new ApprovalModel(table, W, record).ForGroup(group);

        private static GovernmentAction Budget(BudgetKind service, float delta, double time = 0) =>
            new GovernmentAction(ActionKind.Budget, (int)service, delta, time);

        // Off

        [Fact]
        public void WithNothingToReactTo_PollsAndElectionsAreExactlyTheSame()
        {
            // Everyone has work, nothing was decided and the city's rates aren't known.
            var table = Table(new[] { Group(0), Group(0, wealth: 3), Group(1, age: AgeBand.Elderly, job: JobSector.Retired) });
            var quiet = new ApprovalContext();

            var before = ElectionModel.RunPoll(table, TestCity.TwoParties, "left", Cfg);
            var after = ElectionModel.RunPoll(table, TestCity.TwoParties, "left", Cfg, record: quiet);
            Assert.Equal(before.Approval, after.Approval);
            Assert.Equal(before.Intention, after.Intention);

            var held = ElectionModel.RunElection(table, TestCity.TwoParties, "left", GoverningRule.PopularVote, TurnoutPreset.UsGeneral, Cfg, 7);
            var again = ElectionModel.RunElection(table, TestCity.TwoParties, "left", GoverningRule.PopularVote, TurnoutPreset.UsGeneral, Cfg, 7, record: quiet);
            Assert.Equal(held.PartyVotes, again.PartyVotes);
        }

        [Fact]
        public void WithNoGovernment_NobodyIsBlamed()
        {
            var table = Table(new[] { Group() });
            var poll = ElectionModel.RunPoll(table, TestCity.TwoParties, null, Cfg, record: Record(Budget(BudgetKind.Roads, -50f)));
            Assert.Equal(50f, poll.Approval, 3);
            Assert.Equal(0f, poll.Terms.Total);
        }

        // Decisions

        [Fact]
        public void ADecision_HalvesOverItsHalfLife_AndIsForgotten()
        {
            var cut = Budget(BudgetKind.Roads, -20f, time: 10);
            Assert.Equal(-3f, W.PointsLeft(cut, 10), 4);
            Assert.Equal(-1.5f, W.PointsLeft(cut, 12), 4);
            Assert.Equal(-0.75f, W.PointsLeft(cut, 14), 4);

            var ledger = new ActionLedger();
            ledger.Add(cut, W);
            ledger.Prune(14, W);
            Assert.Equal(1, ledger.Count);
            ledger.Prune(40, W);
            Assert.Equal(0, ledger.Count);
        }

        [Fact]
        public void TheLedger_StaysBounded_AndDropsTheWeakestDecision()
        {
            var ledger = new ActionLedger();
            ledger.Add(Budget(BudgetKind.Roads, -1f), W);
            for (int i = 0; i < ActionLedger.Capacity; i++) ledger.Add(Budget(BudgetKind.Education, -50f), W);

            Assert.Equal(ActionLedger.Capacity, ledger.Count);
            Assert.DoesNotContain(ledger.Actions, a => a.Key == (int)BudgetKind.Roads);
        }

        [Fact]
        public void ABudgetCut_HurtsThoseWhoRelyOnTheService_WhereItCoveredThem()
        {
            var groups = new[]
            {
                Group(age: AgeBand.Elderly, job: JobSector.Retired),
                Group(),
                Group(wealth: 2),
            };
            var table = Table(groups, (rows, stride) => rows[2 * stride + ApprovalRow.Exposure + (int)CoverageKind.Healthcare] = 0f);
            // Healthcare alone on its budget, so welfare reliance doesn't enter.
            ApprovalContext Cut(BudgetKind budget)
            {
                var record = Record(Budget(budget, -20f));
                record.BudgetOfCoverage[(int)CoverageKind.Welfare] = BudgetKind.Districts;
                return record;
            }

            var cut = Cut(BudgetKind.HealthcareAndDeathcare);
            Assert.True(Terms(table, 0, cut).Budget < Terms(table, 1, cut).Budget, "the elderly rely on healthcare more");
            Assert.Equal(0f, Terms(table, 2, cut).Budget);
            Assert.Equal(-3f, Terms(table, 2, Cut(BudgetKind.GarbageManagement)).Budget, 3);
        }

        [Fact]
        public void UndoingACut_StillCostsSomething()
        {
            var table = Table(new[] { Group() });
            float left = Terms(table, 0, Record(Budget(BudgetKind.Roads, -20f), Budget(BudgetKind.Roads, 20f))).Budget;
            Assert.Equal(-3f + 3f * W.GainShare, left, 3);
        }

        [Fact]
        public void ATaxRise_HurtsARichHomeownerMoreThanAPoorStudentInATower()
        {
            var groups = new[]
            {
                Group(wealth: 3, density: 0.1f),
                Group(wealth: 0, job: JobSector.Student, density: 10f),
                Group(wealth: 3, density: 0.1f, education: 4),
            };
            var table = Table(groups);
            var rise = Record(new GovernmentAction(ActionKind.ResidentialTax, 2, 2f, 0));

            Assert.Equal(-2f * 2f * 1.4f * 1.2f, Terms(table, 0, rise).Tax, 3);
            Assert.Equal(-2f * 2f * 0.7f * 0.4f * 0.9f, Terms(table, 1, rise).Tax, 3);
            Assert.Equal(0f, Terms(table, 2, rise).Tax); // another education level's rate

            var cut = Record(new GovernmentAction(ActionKind.ResidentialTax, 2, -2f, 0));
            Assert.Equal(-Terms(table, 0, rise).Tax * W.GainShare, Terms(table, 0, cut).Tax, 3);
        }

        [Fact]
        public void ABusinessTax_ReachesItsWorkers_OwnersAndEveryonesPrices()
        {
            var table = Table(new[]
            {
                Group(job: JobSector.Industrial), Group(job: JobSector.Office), Group(job: JobSector.Office, wealth: 3),
                Group(job: JobSector.Industrial, wealth: 3),
            });
            var rise = Record(new GovernmentAction(ActionKind.BusinessTax, (int)JobSector.Industrial, 3f, 0));
            Assert.Equal(new[] { -3f, -0.6f, -3f, -6f }, Enumerable.Range(0, 4).Select(i => (float)Math.Round(Terms(table, i, rise).Tax, 3)));
        }

        [Fact]
        public void AFeeRise_HurtsThePoorMost()
        {
            var table = Table(new[] { Group(wealth: 0), Group(wealth: 1), Group(wealth: 3) });
            var rise = Record(new GovernmentAction(ActionKind.Fee, (int)Reliance.Utilities, 50f, 0));
            float poor = Terms(table, 0, rise).Fees, middle = Terms(table, 1, rise).Fees, rich = Terms(table, 2, rise).Fees;
            Assert.Equal(-4f, middle, 3);
            Assert.True(poor < middle && middle < rich && rich < 0f);
        }

        [Fact]
        public void DraggingASlider_IsOneDecision()
        {
            var seen = new List<(int, float, float)>();
            var values = new SettledValues();
            void Read(float v) => values.Read(new[] { 100f, v }, (i, from, to) => seen.Add((i, from, to)));

            Read(100f);
            Read(95f);
            Read(80f);
            Assert.Empty(seen);
            Read(75f);
            Read(75f);
            Read(75f);
            Assert.Equal(new[] { (1, 100f, 75f) }, seen);

            // Moved and put back between reads: nothing happened.
            Read(60f);
            Read(75f);
            Read(75f);
            Assert.Single(seen);
        }

        [Fact]
        public void EachLever_MeansItsOwnDecision()
        {
            GovernmentAction Change(int lever)
            {
                Assert.True(GovernmentLevers.TryAction(lever, 10f, 14f, 3.5, out var action));
                Assert.Equal(4f, action.Delta);
                Assert.Equal(3.5, action.Time);
                return action;
            }

            var budget = Change(GovernmentLevers.Budgets + (int)BudgetKind.Education);
            Assert.Equal((ActionKind.Budget, (int)BudgetKind.Education), (budget.Kind, budget.Key));
            var home = Change(GovernmentLevers.ResidentialTax + 4);
            Assert.Equal((ActionKind.ResidentialTax, 4), (home.Kind, home.Key));
            var office = Change(GovernmentLevers.BusinessTax + 2);
            Assert.Equal((ActionKind.BusinessTax, (int)JobSector.Office), (office.Kind, office.Key));
            var transit = Change(GovernmentLevers.Fees + 8);
            Assert.Equal((ActionKind.Fee, (int)Reliance.Transit), (transit.Kind, transit.Key));

            Assert.False(GovernmentLevers.TryAction(GovernmentLevers.Fees + 12, 10f, 14f, 0, out _)); // parking
            Assert.False(GovernmentLevers.TryAction(0, 10f, 10f, 0, out _));
            Assert.False(GovernmentLevers.TryAction(GovernmentLevers.Count, 10f, 14f, 0, out _));
        }

        [Fact]
        public void ASavedLedger_LoadsTheSame_AndRefusesWhatIsNotADecision()
        {
            var saved = new[] { Budget(BudgetKind.Roads, -20f), new GovernmentAction(ActionKind.Closure, (int)Reliance.School, 0f, 2.25, 77, 10f, -20f, 900f) };
            var ledger = new ActionLedger();
            ledger.Load(saved);
            Assert.Equal(saved, ledger.Actions);

            GovernmentAction[] Bad(ActionKind kind, int key, float delta = 1f, double time = 0) => new[] { new GovernmentAction(kind, key, delta, time) };
            foreach (var bad in new[]
            {
                Bad((ActionKind)99, 0), Bad((ActionKind)(-1), 0), Bad(ActionKind.Budget, GovernmentLevers.BudgetCount), Bad(ActionKind.Budget, -1),
                Bad(ActionKind.ResidentialTax, 5), Bad(ActionKind.BusinessTax, 3), Bad(ActionKind.Closure, (int)Reliance.Transit),
                Bad(ActionKind.Budget, 0, float.NaN), Bad(ActionKind.Budget, 0, 1f, double.PositiveInfinity),
                new GovernmentAction[ActionLedger.Capacity + 1],
            })
                Assert.Throws<System.ArgumentException>(() => ledger.Load(bad));
            Assert.Equal(saved, ledger.Actions); // a bad save changes nothing
        }

        [Fact]
        public void EveryLeverMakesAValidDecision()
        {
            for (int lever = 0; lever < GovernmentLevers.Count; lever++)
                if (GovernmentLevers.TryAction(lever, 1f, 2f, 0, out var action)) Assert.True(action.IsValid, $"lever {lever}");
        }

        [Fact]
        public void ANewGovernment_IsNotBlamedForTheLastOnesDecisions()
        {
            var table = Table(new[] { Group() });
            ElectionSnapshot Win(string incumbent, int number) => ElectionSnapshot.Capture(
                ElectionModel.RunElection(table, TestCity.TwoParties, incumbent, GoverningRule.PopularVote, TurnoutPreset.UsGeneral, Cfg, 7),
                TestCity.TwoParties, new[] { new DistrictInfo(1, "A") }, number, 2026, 0, Cfg.Map);

            var ledger = new ElectionLedger();
            ledger.Approval.Actions.Add(Budget(BudgetKind.Roads, -20f), W);
            ledger.RecordElection(Win(null, 1), 0, ElectionCadence.EveryYear);
            Assert.Equal(0, ledger.Approval.Actions.Count);

            ledger.Approval.Actions.Add(Budget(BudgetKind.Roads, -20f), W);
            ledger.RecordElection(Win(ledger.GoverningPartyId, 2), 12, ElectionCadence.EveryYear);
            Assert.Equal(1, ledger.Approval.Actions.Count); // re-elected: voters still remember
        }

        [Fact]
        public void APollRecord_KeepsItsCauses_ThroughADistrictRemap()
        {
            var table = Table(new[] { Group() });
            var poll = ElectionModel.RunPoll(table, TestCity.TwoParties, "left", Cfg, record: Record(Budget(BudgetKind.Roads, -20f)));
            var ledger = new ElectionLedger();
            ledger.Polls.Add(PollRecord.From(poll, 5, "left", new[] { new DistrictInfo(1, "A") }));
            ledger.RemapDistricts(new DistrictRemap(new Dictionary<long, long> { [1] = 9 }));
            Assert.Equal(-3f, ledger.Polls.Latest.Terms.Budget, 3);
        }

        // Buildings

        [Fact]
        public void Proximity_IsFullAtTheDoor_AndNothingBeyondTheRange()
        {
            Assert.Equal(1f, ServiceReach.Proximity(0f, 0f, 1000f));
            Assert.Equal(0.75f, ServiceReach.Proximity(300f, 400f, 1000f), 4);
            Assert.Equal(0f, ServiceReach.Proximity(1000f, 0f, 1000f));
            Assert.Equal(0f, ServiceReach.Proximity(3000f, 0f, 1000f));
            Assert.Equal(0f, ServiceReach.Proximity(0f, 0f, 0f));
        }

        [Fact]
        public void Reopening_CancelsThatBuildingsClosure_Only()
        {
            var ledger = new ActionLedger();
            ledger.Add(new GovernmentAction(ActionKind.Closure, (int)Reliance.Police, 0f, 1, building: 5), W);
            ledger.Add(new GovernmentAction(ActionKind.Closure, (int)Reliance.Police, 0f, 1, building: 6), W);
            ledger.Add(new GovernmentAction(ActionKind.Reopening, (int)Reliance.Police, 0f, 2, building: 5), W);

            Assert.Equal(new[] { (ActionKind.Closure, 6L), (ActionKind.Reopening, 5L) }, ledger.Actions.Select(a => (a.Kind, a.Building)));
            Assert.True(W.Points(ledger.Actions[1]) > 0f);
        }

        [Fact]
        public void ClosuresAddedUpAtTheCensus_FadeTogether_AsTheyWouldOneByOne()
        {
            var a = new GovernmentAction(ActionKind.Closure, (int)Reliance.Police, 0f, 1);
            var b = new GovernmentAction(ActionKind.Closure, (int)Reliance.Police, 0f, 3);
            const double census = 4, now = 6.5;
            float atCensus = 0.5f * W.PointsLeft(a, census) + 0.25f * W.PointsLeft(b, census);
            var table = Table(new[] { Group() }, (rows, _) => rows[ApprovalRow.Buildings + (int)Reliance.Police] = atCensus, census);

            float each = 0.5f * W.PointsLeft(a, now) + 0.25f * W.PointsLeft(b, now);
            Assert.Equal(each, Terms(table, 0, new ApprovalContext { Now = now }).Buildings, 4);
        }

        // Conditions

        [Fact]
        public void Unemployment_HurtsTheJoblessMost_AndLongerIsWorse()
        {
            var groups = new[] { Group(), Group(job: JobSector.Unemployed), Group(job: JobSector.Unemployed, wealth: 0), Group(job: JobSector.Student) };
            var table = Table(groups, (rows, stride) => rows[2 * stride + ApprovalRow.JoblessMonths] = 3f);

            var natural = new ApprovalContext { UnemploymentRate = 10f };
            Assert.Equal(0f, Terms(table, 0, natural).Unemployment, 4);
            Assert.Equal(0f, Terms(table, 3, natural).Unemployment, 4);
            Assert.Equal(-12f, Terms(table, 1, natural).Unemployment, 4);
            Assert.Equal(-20f, Terms(table, 2, natural).Unemployment, 4);

            Assert.Equal(-10f, Terms(table, 0, new ApprovalContext { UnemploymentRate = 18f }).Unemployment, 4);
            Assert.Equal(7.5f, Terms(table, 0, new ApprovalContext { UnemploymentRate = 0f }).Unemployment, 4);
        }

        [Theory]
        [InlineData(9.7f, -2f, 1f)]   // what one test city showed when it was loaded
        [InlineData(15.2f, -9f, -6f)] // the same city later, and about what the game itself calls neutral
        [InlineData(16.7f, -10f, -7f)]
        [InlineData(25f, -22f, -18f)] // a jobs crisis
        public void UnemploymentAcrossACity_IsModestWhenSteady_AndHeavyInACrisis(float rate, float least, float most)
        {
            // In that city 6 to 7% of voters were out of work, most for under a month.
            var table = Table(new[] { Group(count: 935), Group(job: JobSector.Unemployed, count: 65) },
                (rows, stride) => rows[stride + ApprovalRow.JoblessMonths] = 0.5f);
            var poll = ElectionModel.RunPoll(table, TestCity.TwoParties, "left", Cfg, record: new ApprovalContext { UnemploymentRate = rate });
            Assert.InRange(poll.Terms.Unemployment, least, most);
        }

        [Fact]
        public void Unemployment_CanWeighMoreThanAnyOtherCondition()
        {
            float crisis = Terms(Table(new[] { Group() }), 0, new ApprovalContext { UnemploymentRate = 20f }).Unemployment;
            Assert.True(crisis < -Math.Max(W.RentCap, Math.Max(W.CommuteCap, W.HomelessnessCap)), $"20% unemployment: {crisis}");
        }

        [Fact]
        public void JustAfterLoading_TheSavedRatesStand_UntilTheGameHasCounted()
        {
            var rates = new CityRates();
            Assert.Equal(-1f, rates.Unemployment);

            rates.Loaded(1000, residents: 40000, unemployment: 9.7f, homelessness: 2f);
            rates.Read(1016, residents: 0, unemployment: 0f, homelessness: 0f);      // the counter starts again at zero
            rates.Read(1080, residents: 90000, unemployment: 3f, homelessness: 0f);  // or with the last city's people
            Assert.Equal(9.7f, rates.Unemployment);
            Assert.Equal(2f, rates.Homelessness);

            rates.Read(1000 + CityRates.SettleFrames, residents: 40010, unemployment: 9.9f, homelessness: 2.1f);
            Assert.Equal(9.9f, rates.Unemployment);
            Assert.Equal(2.1f, rates.Homelessness);

            // Another city, whose save holds no count: unknown, not zero.
            rates.Loaded(50, residents: 0, unemployment: 0f, homelessness: 0f);
            Assert.True(rates.Unemployment < 0f && rates.Homelessness < 0f);
            rates.Read(50 + CityRates.SettleFrames, residents: 500, unemployment: 4f, homelessness: 0f);
            Assert.Equal(4f, rates.Unemployment);
        }

        [Fact]
        public void LocalUnemployment_IsMeasuredAgainstTheCity()
        {
            var table = Table(new[]
            {
                Group(0, count: 90), Group(0, job: JobSector.Unemployed, count: 10),
                Group(1, count: 70), Group(1, job: JobSector.Unemployed, count: 30),
            });
            var record = new ApprovalContext();
            Assert.Equal(5f, Terms(table, 0, record).Unemployment, 3);
            Assert.Equal(-5f, Terms(table, 2, record).Unemployment, 3);
        }

        [Fact]
        public void LosingCoverage_IsNoticedSlowly_ThenGotUsedTo()
        {
            float perceived = CellReferences.Step(-1f, 8f, 1f, CellReferences.PerceivedMonths);
            float expected = CellReferences.Step(-1f, 8f, 1f, CellReferences.ExpectedMonths);
            Assert.Equal(0f, CellReferences.Loss(perceived, expected));

            for (int month = 0; month < 12; month++) // steady city
            {
                perceived = CellReferences.Step(perceived, 8f, 1f, CellReferences.PerceivedMonths);
                expected = CellReferences.Step(expected, 8f, 1f, CellReferences.ExpectedMonths);
                Assert.Equal(0f, CellReferences.Loss(perceived, expected));
            }

        }

        [Theory]
        [InlineData(0f, 0.38f)]   // everything closes
        [InlineData(4f, 0.21f)]   // half the coverage goes
        [InlineData(7.2f, 0.04f)] // a tenth
        public void ACoverageLoss_PeaksAfterAboutThreeMonths_AndFades(float coverageLeft, float peakLoss)
        {
            float perceived = 8f, expected = 8f;
            var felt = new List<float>();
            for (int month = 0; month < 36; month++)
            {
                perceived = CellReferences.Step(perceived, coverageLeft, 1f, CellReferences.PerceivedMonths);
                expected = CellReferences.Step(expected, coverageLeft, 1f, CellReferences.ExpectedMonths);
                felt.Add(CellReferences.Loss(perceived, expected));
            }
            int peak = felt.IndexOf(felt.Max());
            Assert.InRange(peak + 1, 3, 4);
            Assert.Equal(peakLoss, felt[peak], 0.01f);
            Assert.True(felt[17] < felt[peak] / 4f, "people get used to it");
            Assert.True(felt[35] < 0.01f);
        }

        [Fact]
        public void AnImprovement_IsNotBlamed()
        {
            Assert.Equal(0f, CellReferences.Loss(perceived: 9f, expected: 8f));
            Assert.Equal(0f, CellReferences.Loss(perceived: 0f, expected: 0f));
            Assert.Equal(0f, CellReferences.RentRise(current: 28f, reference: 10f));
            Assert.Equal(0f, CellReferences.RentRise(current: 45f, reference: 50f));
            Assert.Equal(0f, CellReferences.RentRise(current: 45f, reference: -1f)); // not measured yet
            Assert.Equal(10f, CellReferences.RentRise(current: 45f, reference: 35f), 4);
            Assert.Equal(0f, CellReferences.CommuteRise(current: 5f, reference: 0f));
            Assert.Equal(25f, CellReferences.CommuteRise(current: 5f, reference: 4f), 3);
        }

        // Together

        [Fact]
        public void Reliance_AveragesToOneAcrossTheCity()
        {
            var table = Table(new[]
            {
                Group(wealth: 1, count: 300), Group(age: AgeBand.Elderly, job: JobSector.Retired, wealth: 2, count: 150),
                Group(wealth: 3, count: 120, education: 4), Group(job: JobSector.Student, count: 90),
            }, (rows, stride) => rows[ApprovalRow.WithChildren] = 0.5f);
            var model = new ApprovalModel(table, new ApprovalWeights { RelianceCap = 1000f }, new ApprovalContext());

            foreach (Reliance service in Enum.GetValues(typeof(Reliance)))
                Assert.Equal(1.0, table.Groups.Select((g, i) => g.Count * (double)model.RelianceOf(i, service)).Sum() / table.TotalVoters, 4);
        }

        [Fact]
        public void TheTotal_StaysWithinTheCaps_AndTheCausesStillAddUp()
        {
            var table = Table(new[] { Group(job: JobSector.Unemployed), Group() });
            var disaster = Record(Budget(BudgetKind.Roads, -100f), new GovernmentAction(ActionKind.ResidentialTax, 2, 20f, 0));
            disaster.UnemploymentRate = 30f;
            Assert.Equal(-W.LossCap, Terms(table, 0, disaster).Total, 2);

            var bonanza = Record(new GovernmentAction(ActionKind.ResidentialTax, 2, -30f, 0));
            Assert.Equal(W.GainCap, Terms(table, 1, bonanza).Total, 2);
        }

        [Fact]
        public void Sensitivity_ScalesEveryCause()
        {
            var table = Table(new[] { Group() });
            var record = Record(Budget(BudgetKind.Roads, -10f));
            float normal = Terms(table, 0, record).Total;
            record.Sensitivity = 0.5f;
            Assert.Equal(normal / 2f, Terms(table, 0, record).Total, 4);
        }

        [Fact]
        public void LosingApprovalPoints_CostsVotes_LikeLosingHappiness()
        {
            var voter = new Position(0.1f, 0f);
            float[] unhappy = new float[2], blamed = new float[2];
            VoteModel.Shares(voter, 25f, TestCity.TwoParties, 0, Cfg, unhappy, 0f, out var sad);
            VoteModel.Shares(voter, 50f, TestCity.TwoParties, 0, Cfg, blamed, 25f / 50f * Cfg.IncumbentWeight, out var angry);
            Assert.Equal(unhappy[0], blamed[0], 5);
            Assert.Equal(sad.Governing, angry.Governing, 5);
        }

        [Fact]
        public void APoll_ShowsTheCauses_AndAnElectionFollowsThem()
        {
            var table = Table(new[] { Group(0), Group(1, wealth: 3) });
            var bad = Record(new GovernmentAction(ActionKind.ResidentialTax, 2, 5f, 0));

            var before = ElectionModel.RunPoll(table, TestCity.TwoParties, "left", Cfg);
            var after = ElectionModel.RunPoll(table, TestCity.TwoParties, "left", Cfg, record: bad);
            Assert.Equal(before.Approval + after.Terms.Total, after.Approval, 2);
            Assert.True(after.Terms.Tax < 0f);
            Assert.True(after.Districts[1].Terms.Tax < after.Districts[0].Terms.Tax, "the rich district feels the tax more");
            Assert.True(after.Intention[0] < before.Intention[0]);

            float Left(ApprovalContext record) => ElectionModel.RunElection(table, TestCity.TwoParties, "left", GoverningRule.PopularVote,
                TurnoutPreset.UsGeneral, Cfg, 7, record: record).Shares[0];
            var good = Record(new GovernmentAction(ActionKind.ResidentialTax, 2, -5f, 0));
            Assert.True(Left(bad) < Left(null) && Left(null) < Left(good));
        }

        [Fact]
        public void TheCensusSums_BecomeAveragesPerGroup()
        {
            var slots = new GroupSums[GroupKey.SlotsPerDistrict];
            int key = GroupKey.Encode(0, AgeBand.Adult, 2, 1, JobSector.Office);
            for (int i = 0; i < 4; i++) slots[key].Add(50, 0f, false, 0f, false);
            var sums = new float[slots.Length * ApprovalRow.Stride];
            sums[key * ApprovalRow.Stride + ApprovalRow.WithChildren] = 3f;

            var table = GroupTable.FromSlots(1, slots, null, sums, 12.5);
            Assert.Equal(0.75f, table.Approval[0, ApprovalRow.WithChildren]);
            Assert.Equal(12.5, table.Approval.Time);
            Assert.Same(table.Approval, table.WithProfiles(null).Approval);
        }
    }
}
