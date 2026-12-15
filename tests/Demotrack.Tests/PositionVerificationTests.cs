using Demotrack.Canonical.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class PositionVerificationTests
{
    private const string Holder = "Alix Fictivel";
    private const string Title = "présidente";
    private const string Organization = "Conseil d’Exemple";

    [Fact]
    public void ApprovalRequiresTheExactPositionAndAnchoredPassagesOfTheSelectedFact()
    {
        string[] passages = [$"Entretien avec {Holder}, {Title}.", $"Au {Organization}.", "Autre article."];
        RawFact[] raw = [new("Fonction", [new(1, $"{Holder}, {Title}"), new(2, Organization)])];
        NormalizedFact[] facts = [new(1, "autre"), new(1, "exercice", "affirme", Holder, Title, Organization)];
        var approval = new PositionVerification(2, [2, 1], "exercice", Title, Organization);

        Assert.True(approval.Matches(Holder, "assertion", facts, raw, passages));
        Assert.False(approval.Matches("Alix", "assertion", facts, raw, passages));
        Assert.False((approval with { Index = 1 }).Matches(Holder, "assertion", facts, raw, passages));
        Assert.False((approval with { Passages = [1] }).Matches(Holder, "assertion", facts, raw, passages));
        Assert.False((approval with { Passages = [1, 2, 2] }).Matches(Holder, "assertion", facts, raw, passages));
        Assert.False(approval.Matches(Holder, "assertion", facts, raw, [passages[0], passages[2]]));
    }

    [Fact]
    public void ASharedHeadingCanDocumentTheOrganizationAndDateButCannotSupplyAnotherHolder()
    {
        string[] lines = [$"Nominations au {Organization} à compter du 14 mars 2024.", $"{Holder}, {Title}.",
            "Camille Témoin, secrétaire."];
        RawFact[] raw = lines.Select((line, i) => new RawFact(line, [new(i + 1, line)])).ToArray();
        var proposal = new NormalizedFact(2, "nomination", "affirme", Holder, Title, Organization,
            new("14 mars 2024", "2024-03-14"), Appuis: [1]);
        var approval = new PositionVerification(1, [1, 2], "nomination", Title, Organization, "2024-03-14");
        var facts = DocumentNormalization.Check([proposal, proposal with { Appuis = [1, 1, 2] }], raw);

        Assert.Single(facts);
        Assert.True(approval.Matches(Holder, "official_decision", facts, raw, lines));
        Assert.False((approval with { Passages = [2] }).Matches(Holder, "official_decision", facts, raw, lines));
        var unrelated = proposal with { Appuis = [1, 3], Titulaire = "Camille Témoin", Fonction = "secrétaire", Debut = proposal.Date, Fin = proposal.Date };
        var checkedFact = Assert.Single(DocumentNormalization.Check([unrelated], raw));
        Assert.Null(checkedFact.Titulaire);
        Assert.Null(checkedFact.Fonction);
        Assert.Null(checkedFact.Debut);
        Assert.Null(checkedFact.Fin);
        Assert.Empty(DocumentNormalization.Check([proposal with { Appuis = [4] }], raw));
    }

    [Fact]
    public void ApprovedDatesMustUseTheBoundsOfTheAssertionAndMatchADayInTheQuote()
    {
        var quote = $"{Holder}, {Title} du {Organization}. Effet le 14 mars 2024. Exercice du 15 mars 2024 au 30 avril 2024.";
        RawFact[] raw = [new("Fonction", [new(1, quote)])];
        var fact = new NormalizedFact(1, "nomination", "affirme", Holder, Title, Organization,
            new("14 mars 2024", "2024-03-14"), new("15 mars 2024", "2024-03-15"), new("30 avril 2024", "2024-04-30"));
        var approval = new PositionVerification(1, [1], "nomination", Title, Organization, StartsOn: "2024-03-14");

        Assert.True(approval.Matches(Holder, "official_decision", [fact], raw, [quote]));
        Assert.False((approval with { StartsOn = "2024-03-15" }).Matches(Holder, "official_decision", [fact], raw, [quote]));
        Assert.False((approval with { EndsOn = "2024-04-30" }).Matches(Holder, "official_decision", [fact], raw, [quote]));
        var inventedDay = fact with { Date = new("14 mars 2024", "2024-03-01") };
        Assert.False((approval with { StartsOn = "2024-03-01" }).Matches(Holder, "official_decision", [inventedDay], raw, [quote]));
        Assert.True((approval with { StartsOn = null }).Matches(Holder, "official_decision", [inventedDay], raw, [quote]));

        var exercise = fact with { Nature = "exercice" };
        var period = approval with { Nature = "exercice", StartsOn = "2024-03-15", EndsOn = "2024-04-30" };
        Assert.True(period.Matches(Holder, "official_record", [exercise], raw, [quote]));
        Assert.False((period with { StartsOn = "2024-03-14" }).Matches(Holder, "official_record", [exercise], raw, [quote]));
        Assert.False((period with { StartsOn = "2024-04-30", EndsOn = "2024-03-15" }).Matches(Holder, "official_record",
            [exercise with { Debut = fact.Fin, Fin = fact.Debut }], raw, [quote]));
    }

    [Fact]
    public void AnEmployerInASeparateFieldNeedsTheApprovedLinkAndTheExactLabel()
    {
        RawFact[] raw = [new(Title, [new(1, Title)])];
        var fact = new NormalizedFact(1, "exercice", "affirme", Fonction: Title);
        var approval = new PositionVerification(1, [1], "exercice", Title, Organization);

        Assert.False(approval.Matches(Holder, "declaration", [fact], raw, [Title, Organization], true));
        var linked = approval with { AdditionalField = "/ligne/employeur" };
        Assert.True(linked.Matches(Holder, "declaration", [fact], raw, [Title, Organization], true));
        Assert.False(linked.Matches(Holder, "declaration", [fact], raw, [Title, "Autre organisme"], true));
    }

    [Fact]
    public void AnElidedArticleMustReferToTheSameLiteralSpan()
    {
        var quote = new RawCitation(1, "Présidente de l’Atelier");
        var review = new PositionReview("Présidente", "l’Atelier", null, null, true, true, [quote]);

        Assert.True(review.Confirms("Atelier", [quote]));
        Assert.False(review.Confirms("Atelier", [new(2, quote.Quote)]));
        Assert.False(review.Confirms("Atelier public", [quote]));
    }

    [Fact]
    public void HearingListKeepsTheProfessionWithoutInventingAnEmployerOrAStartDate()
    {
        const string quote = $"{Holder}, économiste.";
        var row = new RawFact("Profession", [new(1, quote)]);
        var fact = new NormalizedFact(1, "exercice", "affirme", Holder, "économiste");
        var approval = new PositionVerification(1, [1], "exercice", "économiste", null, PositionKind: "professional_affiliation");
        var page = new ReportPage(12, new string('a', 64), "https://example.test/rapport.html#rubrique", [7, 8]);

        Assert.True(page.Identifies(page.HtmlUrl + "@7", row, Holder, approval.Title));
        Assert.False(page.Identifies(page.HtmlUrl + "@8", row, Holder, approval.Title));
        var combined = new RawFact("Deux lignes", [new(1, quote), new(2, "Un autre intervenant, juriste.")]);
        Assert.False(page.Identifies(page.HtmlUrl + "@7", combined, Holder, "juriste"));
        Assert.True(approval.Matches(Holder, "hearing_list", [fact], [row], [quote]));
        Assert.False((approval with { Organization = Organization }).Matches(Holder, "hearing_list", [fact], [row], [quote]));
        Assert.False((approval with { StartsOn = "2024-01-01" }).Matches(Holder, "hearing_list", [fact], [row], [quote]));
        Assert.False(approval.Matches(Holder, "official_record", [fact], [row], [quote]));
    }

    [Fact]
    public void ProjectsAndDenialsAreRefusedAndDeclaredPositionsRequireDeclarationEvidence()
    {
        var quote = $"{Holder} se dit {Title} du {Organization}.";
        RawFact[] raw = [new("Fonction déclarée", [new(1, quote)])];
        var fact = new NormalizedFact(1, "declaration", "affirme", Holder, Title, Organization);
        var approval = new PositionVerification(1, [1], "declaration", Title, Organization);

        Assert.True(approval.Matches(Holder, "declaration", [fact], raw, [quote]));
        Assert.False(approval.Matches(Holder, "assertion", [fact], raw, [quote]));
        Assert.False(approval.Matches(Holder, "declaration", [fact with { Modalite = "nie" }], raw, [quote]));
        var project = fact with { Nature = "projet" };
        Assert.False((approval with { Nature = "projet" }).Matches(Holder, "declaration", [project], raw, [quote]));
    }
}
