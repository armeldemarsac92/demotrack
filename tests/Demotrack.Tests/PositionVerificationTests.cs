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
