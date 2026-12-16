using System;

namespace ElectionAtlas.Model
{
    /// <summary>
    /// Every tunable number in the model. Defaults are starting values for playtesting, not real-world data.
    /// Public fields so the mod can fill them from a JSON file without a rebuild.
    /// </summary>
    public sealed class ModelConfig
    {
        public LeanWeights Lean = new LeanWeights();
        public TurnoutWeights Turnout = new TurnoutWeights();
        public MapTint Map = new MapTint();

        /// <summary>How strongly voters stick to the nearest party (k in the vote-share formula).</summary>
        public float DistanceWeight = 3f;

        /// <summary>
        /// Directional voting (D): each party also gets D x (voter · party), the dot product of the two positions measured
        /// from the centre of the axes. Voters are drawn to parties on their own side, more so the further out the party
        /// is in their direction. A centrist gets nothing from it, so it keeps the middle, while a far party can win the
        /// voters who are clearly on its side, not only those beyond it. 0: nearest party only.
        /// 1 was signed off by the owner (2026-11-24): a mild pull that keeps a district within about 1.4 points of its
        /// precincts. Much more (about 8) lets a far-left party win a dense core against a centrist, but steepens the vote
        /// so mixed districts stop matching their precincts; raise it once votes are counted per precinct.
        /// </summary>
        public float DirectionWeight = 1f;

        /// <summary>Incumbent bonus at 100 happiness (and penalty at 0): (happiness - 50) / 50 x this.</summary>
        public float IncumbentWeight = 0.8f;

        /// <summary>Approval points added when a group clearly prefers the governing party, or removed when it never would vote for it.</summary>
        public float ApprovalAlignmentPoints = 15f;

        /// <summary>Largest random shift of an election's citywide turnout, as a fraction (0.03 = 3 points).</summary>
        public float TurnoutVariation = 0.03f;

        // Government shutdown and low City Hall efficiency (see GovernmentCondition).
        public float ShutdownApprovalPerMonth = 4f;
        public float ShutdownApprovalCap = 30f;
        public float LowEfficiencyApprovalPoints = 10f;
        public float ShutdownIncumbentPerMonth = 0.15f;
        public float ShutdownIncumbentCap = 1.2f;
        public float LowEfficiencyIncumbent = 0.3f;

        /// <summary>How voters punish a failing government: every district alike (Uniform), or unevenly by loyalty.</summary>
        public FailureWeights Failure = new FailureWeights();

        /// <summary>How the government's decisions and the state of the city move approval (see ApprovalModel).</summary>
        public Approval.ApprovalWeights Approval = new Approval.ApprovalWeights();

        // Approximate real-world averages; check against official sources before release.
        public TurnoutPresetData UsMunicipal = new TurnoutPresetData(0.25f, 1.2f);
        public TurnoutPresetData UsGeneral = new TurnoutPresetData(0.65f, 1.0f);
        public TurnoutPresetData UkGeneral = new TurnoutPresetData(0.67f, 0.7f);
        public TurnoutPresetData Nordic = new TurnoutPresetData(0.80f, 0.4f);

        /// <summary>The same model for a place-effects setting: as is when on, without the place terms when off.</summary>
        public ModelConfig For(PlaceEffects placeEffects)
        {
            if (placeEffects == PlaceEffects.On) return this;
            var copy = (ModelConfig)MemberwiseClone();
            copy.Lean = Lean.WithoutPlaceEffects();
            return copy;
        }

        public TurnoutPresetData GetPreset(TurnoutPreset preset)
        {
            switch (preset)
            {
                case TurnoutPreset.UsMunicipal: return UsMunicipal;
                case TurnoutPreset.UsGeneral: return UsGeneral;
                case TurnoutPreset.UkGeneral: return UkGeneral;
                case TurnoutPreset.Nordic: return Nordic;
                default: throw new ArgumentOutOfRangeException(nameof(preset));
            }
        }
    }

    /// <summary>How each trait moves a voter group on the two axes. Wealth and education are interpolated across their bands.</summary>
    public sealed class LeanWeights
    {
        public float WealthEconomicPoorest = -0.4f;
        public float WealthEconomicRichest = 0.4f;

        public float EducationEconomicNone = 0.1f;
        public float EducationEconomicTop = -0.1f;
        public float EducationSocialNone = 0.3f;
        public float EducationSocialTop = -0.4f;

        public float AdultSocial = 0f;
        public float ElderlySocial = 0.3f;

        public float CommercialEconomic = 0.05f;
        public float CommercialSocial = 0f;
        public float IndustrialEconomic = -0.15f;
        public float IndustrialSocial = 0.2f;   // industrial workers more traditional (was 0.1; signed off 2026-11-24)
        public float OfficeEconomic = 0.1f;
        public float OfficeSocial = -0.2f;      // professionals more progressive (was -0.1)
        public float UnemployedEconomic = -0.2f;
        public float UnemployedSocial = 0f;
        public float RetiredEconomic = 0f;
        public float RetiredSocial = 0f;
        public float StudentEconomic = -0.1f;
        public float StudentSocial = -0.1f;

        // Where a group lives, as its difference from a centre (see LeanModel): weight x soft(ln(group / centre) / scale),
        // where soft(x) = x / sqrt(1 + x^2) rises from -1 to +1. A group at the centre gets nothing, and so does a group
        // without the measurement (CSVs exported before these columns).
        // The centre is the city's own typical value, so the terms draw the city's geography without tilting the city.
        // The city's inferred culture moves it part of the way toward a typical city (HousingCenter, RegionalCenter): a
        // city denser or bigger than that leans left as a whole, a sparser or smaller one right, by the *Culture share of
        // the difference. It's worked out from the city at each census; nothing is set or saved.
        // Values signed off by the owner on 2026-11-24, calibrated per kind of neighbourhood so they hold for precincts
        // (a mixed district and its precincts agree within about 1 point). The player setting PlaceEffects.Off zeroes
        // the weights (WithoutPlaceEffects).

        /// <summary>Homes per lot cell. Negative weights: denser homes lean left (and progressive).</summary>
        public float HousingEconomic = -0.35f;
        public float HousingSocial = -0.28f;

        /// <summary>
        /// The log-ratio to the centre at which the housing terms reach 71% of their weight. Wide (ln 1000), so the term is
        /// close to linear in log density over the game's range, and a district gives the same answer as its precincts.
        /// </summary>
        public float HousingScale = 6.9f;

        /// <summary>A typical city's homes per lot cell, which the inferred culture measures cities against (most voters live in towers). 0: no culture from housing.</summary>
        public float HousingCenter = 1f;

        /// <summary>How much of the city's difference from <see cref="HousingCenter"/> tilts the whole city, 0 to 1 (1: the centre is fixed).</summary>
        public float HousingCulture = 0.3f;

        /// <summary>Residents within about 5 km. Negative weights: a smaller regional population leans right (and traditional).</summary>
        public float RegionalEconomic = -0.08f;
        public float RegionalSocial = -0.13f;

        /// <summary>The log-ratio to the centre at which the regional terms reach 71% of their weight (ln 16).</summary>
        public float RegionalScale = 2.77f;

        /// <summary>A typical city's residents within about 5 km, which the inferred culture measures cities against. 0: no culture from size.</summary>
        public float RegionalCenter = 100000f;

        /// <summary>How much of the city's difference from <see cref="RegionalCenter"/> tilts the whole city, 0 to 1 (1: the centre is fixed).</summary>
        public float RegionalCulture = 0.3f;

        // District-profile residual: a small lean for the kind of place a district is, on top of who lives there.
        // Suburbs get none by design; their lean comes from their residents. Towns get none (the regional term already
        // measures remoteness), and Agricultural districts take Rural's. Unknown districts and residents outside every
        // district get none either. ProfileStrength multiplies every offset: 0 turns the residual off.
        public float ProfileStrength = 0f;
        public float ProfileUrbanCoreEconomic = -0.10f;
        public float ProfileUrbanCoreSocial = -0.05f;
        public float ProfileUrbanEconomic = -0.05f;
        public float ProfileUrbanSocial = -0.03f;
        public float ProfileRuralEconomic = 0.06f;
        public float ProfileRuralSocial = 0.10f;
        public float ProfileIndustrialEconomic = 0f;
        public float ProfileIndustrialSocial = 0.05f;
        public float ProfileBusinessEconomic = 0.05f;
        public float ProfileBusinessSocial = 0f;

        /// <summary>A copy with every place effect off (housing, regional population and the profile residual): only who voters are counts.</summary>
        public LeanWeights WithoutPlaceEffects()
        {
            var copy = (LeanWeights)MemberwiseClone();
            copy.HousingEconomic = copy.HousingSocial = 0f;
            copy.RegionalEconomic = copy.RegionalSocial = 0f;
            copy.ProfileStrength = 0f;
            return copy;
        }
    }

    /// <summary>Terms of the turnout curve, in log-odds. The intercept is solved per election to hit the preset's target.</summary>
    public sealed class TurnoutWeights
    {
        public float PerEducationLevel = 0.25f;
        public float PerWealthBand = 0.2f;

        /// <summary>Applied to (happiness - 50) / 50: unhappy voters stay home a little more.</summary>
        public float Happiness = 0.5f;

        public float Unemployed = -0.3f;
    }

    public sealed class TurnoutPresetData
    {
        public TurnoutPresetData(float target, float elderlyBoost)
        {
            Target = target;
            ElderlyBoost = elderlyBoost;
        }

        /// <summary>Citywide average turnout the curve is calibrated to, 0 to 1.</summary>
        public float Target;

        /// <summary>Extra log-odds of voting for the Elderly band: the age gap.</summary>
        public float ElderlyBoost;
    }
}
