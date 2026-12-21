using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class PositionRelationTests
{
    private const string Holder = "Alix Fictivel";
    private const string Role = "présidente";
    private const string Organization = "Conseil d’Exemple";
    private const string Correction = "Pour le premier exercice, lire 2013 au lieu de 2012.";

    private static readonly PositionRelationCandidate First = new(1, Role, Organization, "2010", "2012",
        [Holder, $"{Role} du {Organization} de 2010 à 2012."]);
    private static readonly PositionRelationCandidate Second = new(2, Role, Organization, "2020", "2022",
        [Holder, $"{Role} du {Organization} de 2020 à 2022."]);
    private static readonly PositionRelationContext Context = new(Holder, [Holder, Correction], [First, Second], []);
    private static readonly PositionRelationJudgment Repair = new(1, null, Holder, true, "rectification", ["fin"],
        "lire 2013 au lieu de 2012", "Pour le premier exercice", null, null, null, new("2013", "2013"),
        new("2010", "2010"), new("2012", "2012"), [new(1, Holder), new(2, Correction)],
        [new(1, Holder), new(2, First.Passages[1])]);

    [Fact]
    public void AmbiguityIsMeasuredPerMentionAcrossTheWholeCareer()
    {
        var history = Enumerable.Range(0, 21).Select(i => new PriorPosition(i, "p" + i, Role, Organization,
            (1990 + i).ToString(), (1991 + i).ToString(), i, "document", "input")).ToArray();
        var vague = new PositionRelationProposal(1, Role, Organization, null, null);
        var dated = new PositionRelationProposal(2, Role, Organization, "2010-06", "2013");
        Assert.Empty(PositionAdmission.Questions(history, [vague]));
        Assert.Equal([dated], PositionAdmission.Questions(history, [vague, dated]));
        Assert.Equal([vague], PositionAdmission.Questions(history[..20], [vague]));
        Assert.True(PositionAdmission.Hold(history[^1], dated, null, available: false));
        Assert.False(PositionAdmission.Hold(history[0], dated, null, available: false));
    }

    [Fact]
    public void MissingEvidenceBlocksOnlyCorrectionsThatCouldApplyToTheUnseenExercise()
    {
        var missing = new PriorPosition(7, "other", Role, Organization, "2011", "2012", 7, "sha", null);
        var repair = Assert.Single(PositionRelation.Check(Context, [Repair], [Repair]));
        var prior = new PriorPosition(6, "first", Role, Organization, "2010", "2012", 6, "sha", null);
        var uncovered = PositionAdmission.Unreviewed([prior, missing], 0, [repair]).ToArray();
        Assert.Equal(missing, Assert.Single(uncovered));
        Assert.Equal(missing, Assert.Single(PositionAdmission.Omitted([prior, missing], 0, [repair])));
        var pending = PositionAdmission.Resolve(repair, [repair], uncovered, []);
        Assert.Null(pending.Rectification);
        Assert.Equal("couverture incomplète", pending.Motif);

        // A corrected end in 2013 cannot apply to an exercise starting in 2020.
        var later = missing with { Start = "2020", End = "2022" };
        Assert.Equal(repair, PositionAdmission.Resolve(repair, [repair], [later], []));
        Assert.Equal(later, Assert.Single(PositionAdmission.Omitted([prior, later], 0, [repair])));
    }

    [Fact]
    public void AnExplicitProposalCannotExcludeACompetingDesignationWithoutAProposal()
    {
        var proposal = new PositionRelationProposal(1, Role, Organization, "2010", "2013");
        var explicitRepair = Repair with { Proposition = 1 };
        var context = Context with { Propositions = [proposal] };
        var identified = Assert.Single(PositionRelation.Check(context, [explicitRepair], [explicitRepair]));
        var missing = new PriorPosition(7, "other", Role, Organization, "2011", "2012", 7, "sha", null);
        Assert.NotNull(identified.Rectification);
        Assert.Null(PositionAdmission.Resolve(identified, [identified], [missing], [proposal]).Rectification);
    }

    [Fact]
    public void AnEllipticalCorrectionCannotRestoreAContradictedProposalFromAnotherBatch()
    {
        var proposed = new PositionRelationProposal(1, Role, Organization, "2010", "2013");
        var context = Context with { Propositions = [proposed] };
        var objection = Repair with
        {
            Candidat = 2,
            Verdict = "contradiction",
            Proposition = 1,
            Portee = [],
            Renvoi = null,
            Fin = null,
            AncienDebut = new("2020", "2020"),
            AncienneFin = new("2022", "2022"),
            PreuvesHistoriques = [new(1, Holder), new(2, Second.Passages[1])]
        };
        var correction = Assert.Single(PositionRelation.Check(context, [Repair], [Repair]));
        var contested = Assert.Single(PositionRelation.Check(context, [objection], [objection]));
        Assert.NotNull(correction.Rectification);
        Assert.Equal("contradiction", contested.Verdict);
        Assert.Null(PositionAdmission.Resolve(correction, [correction, contested], [], [proposed]).Rectification);
        Assert.Null(PositionAdmission.Resolve(correction, [contested, correction], [], [proposed]).Rectification);
    }

    [Fact]
    public void AnEllipticalCorrectionRetainsTheAttributesOfThePreciselyIdentifiedExercise()
    {
        // Cite different literal spans for the relation in the independent response.
        var independent = Repair with
        {
            Lien = Correction.TrimEnd('.'),
            Renvoi = "le premier exercice",
            Preuves = [new(1, Holder), new(2, Correction.TrimEnd('.'))]
        };
        var json = JsonSerializer.Serialize(Repair, JsonSerializerOptions.Web);
        var roundTrip = JsonSerializer.Deserialize<PositionRelationJudgment>(json, JsonSerializerOptions.Web)!;
        var result = Assert.Single(PositionRelation.Check(Context, [roundTrip], [independent]));

        Assert.Equal("rectification", result.Verdict);
        Assert.Null(result.Motif);
        Assert.Equal(1, result.Candidat);
        Assert.Null(result.Proposition);
        Assert.Equal(new PositionRelationReplacement(Role, Organization, "2010", "2013"), result.Rectification);
        Assert.Equal(Repair.Lien, Assert.Single(result.Premiere).Jugement.Lien);
        Assert.Equal(independent.Renvoi, Assert.Single(result.Seconde).Jugement.Renvoi);
    }

    [Fact]
    public void ARepairRequiresIndependentAgreementOnTheTargetAndScope()
    {
        var other = Repair with
        {
            Candidat = 2,
            AncienDebut = new("2020", "2020"),
            AncienneFin = new("2022", "2022"),
            PreuvesHistoriques = [new(1, Holder), new(2, Second.Passages[1])]
        };
        var differentTarget = PositionRelation.Check(Context, [Repair], [other]);
        Assert.Equal(2, differentTarget.Length);
        Assert.All(differentTarget, x => Assert.Null(x.Rectification));
        Assert.All(differentTarget, x => Assert.Equal("lecture absente", x.Motif));

        var differentScope = Repair with { Portee = ["debut"], Debut = new("2012", "2012"), Fin = null };
        var disagreement = Assert.Single(PositionRelation.Check(Context, [Repair], [differentScope]));
        Assert.Null(disagreement.Rectification);
        Assert.Equal("jugements divergents", disagreement.Motif);
        var duplicated = Assert.Single(PositionRelation.Check(Context, [Repair, Repair], [Repair]));
        Assert.Null(duplicated.Rectification);
        Assert.Equal("jugements multiples", duplicated.Motif);
    }

    [Fact]
    public void CompetingIdentificationsOfAProposalPreventReplacement()
    {
        const string correction = "Pour cet exercice, lire 2023 au lieu de la date de fin publiée.";
        var context = Context with { Passages = [Holder, correction], Propositions = [new(1, Role, Organization, null, "2023")] };
        var one = Repair with
        {
            Proposition = 1,
            Lien = correction,
            Renvoi = "Pour cet exercice",
            Fin = new("2023", "2023"),
            Preuves = [new(1, Holder), new(2, correction)]
        };
        var two = one with
        {
            Candidat = 2,
            AncienDebut = new("2020", "2020"),
            AncienneFin = new("2022", "2022"),
            PreuvesHistoriques = [new(1, Holder), new(2, Second.Passages[1])]
        };
        var results = PositionRelation.Check(context, [one, two], [one]);
        var competing = Assert.Single(results, r => r.Candidat == 1);
        Assert.Null(competing.Rectification);
        Assert.Equal("cible concurrente", competing.Motif);
        Assert.Null(Assert.Single(results, r => r.Candidat == 2).Rectification);
    }

    [Fact]
    public void DifferentDatesAloneDoNotDesignateACorrection()
    {
        var publication = $"{Role} du {Organization} de 2010 à 2013.";
        var context = Context with { Passages = [Holder, publication] };
        var dates = Repair with
        {
            Lien = "de 2010 à 2013",
            Renvoi = "2010",
            Preuves = [new(1, Holder), new(2, publication)]
        };
        Assert.Null(Assert.Single(PositionRelation.Check(context, [dates], [dates])).Rectification);
    }

    [Fact]
    public void OverlappingDesignationsOfTheSameCorrectionCannotReferToTwoExercises()
    {
        const string correction = "Pour l’exercice de direction indiqué, lire 2023 au lieu de la date de fin publiée.";
        var context = Context with { Passages = [Holder, correction] };
        var first = Repair with
        {
            Lien = correction,
            Renvoi = "Pour l’exercice de direction",
            Fin = new("2023", "2023"),
            Preuves = [new(1, Holder), new(2, correction)]
        };
        var second = first with
        {
            Candidat = 2,
            Renvoi = "l’exercice de direction indiqué",
            AncienDebut = new("2020", "2020"),
            AncienneFin = new("2022", "2022"),
            PreuvesHistoriques = [new(1, Holder), new(2, Second.Passages[1])]
        };
        var results = PositionRelation.Check(context, [first, second], [first, second]);
        Assert.Equal(2, results.Length);
        Assert.All(results, result =>
        {
            Assert.Null(result.Rectification);
            Assert.Equal("cible concurrente", result.Motif);
        });
    }

    [Fact]
    public void DistinctExplicitCorrectionsCanShareAPassage()
    {
        const string otherCorrection = "Pour le second exercice, lire 2023 au lieu de 2022.";
        var context = Context with { Passages = [Holder, $"{Correction} {otherCorrection}"] };
        var other = Repair with
        {
            Candidat = 2,
            Lien = otherCorrection,
            Renvoi = "Pour le second exercice",
            Fin = new("2023", "2023"),
            AncienDebut = new("2020", "2020"),
            AncienneFin = new("2022", "2022"),
            Preuves = [new(1, Holder), new(2, otherCorrection)],
            PreuvesHistoriques = [new(1, Holder), new(2, Second.Passages[1])]
        };
        var results = PositionRelation.Check(context, [Repair, other], [Repair, other]);
        Assert.Equal(2, results.Length);
        Assert.All(results, result => Assert.NotNull(result.Rectification));
    }

    [Fact]
    public void ACompetingJudgmentWithInvalidEvidenceDoesNotInvalidateAnIndependentCorrection()
    {
        var invalid = Repair with { Candidat = 2 };
        var results = PositionRelation.Check(Context, [Repair, invalid], [Repair, invalid]);
        Assert.NotNull(Assert.Single(results, result => result.Candidat == 1).Rectification);
        var rejected = Assert.Single(results, result => result.Candidat == 2);
        Assert.Null(rejected.Rectification);
        Assert.Equal("preuve non vérifiée", rejected.Motif);
    }

    [Fact]
    public void AnUnchangedHistoricalDateMayBeOmittedByOneReadingWhenBothCiteItsExactPrecision()
    {
        var omitted = Repair with { AncienDebut = null };
        foreach (var readings in new[] { (omitted, Repair), (Repair, omitted) })
        {
            var result = Assert.Single(PositionRelation.Check(Context, [readings.Item1], [readings.Item2]));
            Assert.Equal(new PositionRelationReplacement(Role, Organization, "2010", "2013"), result.Rectification);
        }
        var bothOmit = Assert.Single(PositionRelation.Check(Context, [omitted], [omitted]));
        Assert.Null(bothOmit.Rectification);
        var missingQuote = omitted with
        {
            PreuvesHistoriques = [new(1, Holder), new(2, $"{Role} du {Organization}"), new(2, "2012")]
        };
        Assert.Null(Assert.Single(PositionRelation.Check(Context, [missingQuote], [Repair])).Rectification);
        Assert.Null(Assert.Single(PositionRelation.Check(Context, [Repair with { AncienneFin = null }], [Repair])).Rectification);
        var conflicting = Repair with { AncienDebut = new("2020", "2020") };
        Assert.Null(Assert.Single(PositionRelation.Check(Context, [omitted], [conflicting])).Rectification);
    }

    [Fact]
    public void AnOmittedHistoricalDateCannotBeRecoveredFromALessPreciseCitation()
    {
        var dated = First with
        {
            Debut = "2010-01-08",
            Passages = [Holder, $"{Role} du {Organization} du 8 janvier 2010 à 2012."]
        };
        var context = Context with { Candidats = [dated, Second] };
        var explicitDate = Repair with
        {
            AncienDebut = new("8 janvier 2010", "2010-01-08"),
            PreuvesHistoriques = [new(1, Holder), new(2, dated.Passages[1])]
        };
        var omitted = explicitDate with
        {
            AncienDebut = null,
            PreuvesHistoriques = [new(1, Holder), new(2, $"{Role} du {Organization}"), new(2, "2010 à 2012")]
        };
        Assert.Null(Assert.Single(PositionRelation.Check(context, [omitted], [explicitDate])).Rectification);
    }

    [Fact]
    public void ACorrectionRequiresItsOwnEvidenceAndCoherentDatesAtTheirCitedPrecision()
    {
        PositionRelationJudgment[] rejected =
        [
            Repair with { PreuvesHistoriques = [new(1, Holder), new(2, Second.Passages[1])] },
            Repair with { Preuves = [new(1, Holder), new(2, First.Passages[1])] },
            Repair with { Fin = new("2013", "2013-01-01") },
            Repair with { Lien = "2013" },
            Repair with { Renvoi = null },
            Repair with { AncienDebut = null },
            Repair with { MemeTitulaire = false },
            Repair with { Portee = ["debut"], Debut = new("2013", "2013"), Fin = null }
        ];
        foreach (var judgment in rejected)
        {
            var result = Assert.Single(PositionRelation.Check(Context, [judgment], [judgment]));
            Assert.Null(result.Rectification);
            Assert.NotNull(Assert.Single(result.Premiere).Motif);
        }
        var contradiction = Repair with { Verdict = "contradiction", Portee = [], Fin = null, Renvoi = null };
        var conflict = Assert.Single(PositionRelation.Check(Context, [Repair], [contradiction]));
        Assert.Null(conflict.Rectification);
        Assert.Equal("jugements divergents", conflict.Motif);
    }

    [Theory]
    [InlineData("31 février 2020", "février 2020", "2020-02", false)]
    [InlineData("29 février 2019", "février 2019", "2019-02", false)]
    [InlineData("29 février 2019", "2019", "2019", false)]
    [InlineData("lundi 1er février 2020", "1er février 2020", "2020-02-01", false)]
    [InlineData("samedi 29 février 2020", "29 février 2020", "2020-02-29", true)]
    [InlineData("février 2020", "février 2020", "2020-02", true)]
    [InlineData("2020", "2020", "2020", true)]
    public void ACandidateCannotBeRectifiedUsingAPartOfAnInvalidCalendarDate(string written, string literal,
        string value, bool valid)
    {
        var correction = $"Pour le premier exercice, lire {written} au lieu de 2012.";
        var context = Context with { Passages = [Holder, correction] };
        var judgment = Repair with
        {
            Lien = correction,
            Fin = new(literal, value),
            Preuves = [new(1, Holder), new(2, correction)]
        };

        var result = Assert.Single(PositionRelation.Check(context, [judgment], [judgment]));
        Assert.Equal(valid ? value : null, result.Rectification?.Fin);
        Assert.Equal(valid ? null : "preuve non vérifiée", result.Motif);
    }

    [Fact]
    public void SilenceAndUncertaintyDoNotBecomeContradictionsOrAffectOtherCandidates()
    {
        var uncertainty = Repair with
        {
            Candidat = 2,
            Verdict = "incertitude",
            Portee = [],
            Lien = null,
            Renvoi = null,
            Fin = null,
            AncienDebut = null,
            AncienneFin = null,
            Preuves = [],
            PreuvesHistoriques = []
        };
        var results = PositionRelation.Check(Context, [Repair, uncertainty], [Repair]);

        Assert.NotNull(Assert.Single(results, r => r.Candidat == 1).Rectification);
        var omitted = Assert.Single(results, r => r.Candidat == 2);
        Assert.Null(omitted.Verdict);
        Assert.Equal("lecture absente", omitted.Motif);
        var inconclusive = Assert.Single(PositionRelation.Check(Context, [uncertainty], [uncertainty]));
        Assert.Equal("incertitude", inconclusive.Verdict);
        Assert.Null(inconclusive.Rectification);

        var later = new PriorPosition(7, "other", Role, Organization, "2020", "2022", 7, "sha", null);
        Assert.Equal(later, Assert.Single(PositionAdmission.Omitted([later], 1, [omitted])));
        Assert.Empty(PositionAdmission.Omitted([later], 1, [inconclusive]));
    }

    [Fact]
    public void RepetitionAndNewExerciseAreRelationsWithoutCorrections()
    {
        var context = Context with
        {
            Passages = [Holder, First.Passages[1], Second.Passages[1]],
            Propositions = [new(1, Role, Organization, "2010", "2012"), new(2, Role, Organization, "2020", "2022")]
        };
        var same = Repair with
        {
            Proposition = 1,
            Verdict = "repetition",
            Portee = [],
            Lien = First.Passages[1],
            Renvoi = null,
            Fonction = Role,
            Organisme = Organization,
            Debut = new("2010", "2010"),
            Fin = new("2012", "2012"),
            Preuves = [new(1, Holder), new(2, First.Passages[1])]
        };
        var different = same with
        {
            Proposition = 2,
            Verdict = "nouvel_exercice",
            Lien = Second.Passages[1],
            Debut = new("2020", "2020"),
            Fin = new("2022", "2022"),
            Preuves = [new(1, Holder), new(3, Second.Passages[1])]
        };
        var assessments = PositionRelation.Check(context, [same, different], [same, different]);
        Assert.Equal("repetition", Assert.Single(assessments, a => a.Proposition == 1).Verdict);
        Assert.Equal("nouvel_exercice", Assert.Single(assessments, a => a.Proposition == 2).Verdict);
        Assert.All(assessments, a => Assert.Null(a.Rectification));
    }
}
