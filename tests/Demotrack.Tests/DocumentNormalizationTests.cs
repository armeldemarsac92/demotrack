using Demotrack.Canonical.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class DocumentNormalizationTests
{
    [Fact]
    public void NormalizationUsesOnlyTheCitationsOfTheReferencedFact()
    {
        RawFact[] raw =
        [
            new("Nomination de Camille Exemple", [new(1, "Camille Exemple, présidente"), new(2, "au Conseil des Arts")]),
            new("Autre mandat", [new(3, "vice-présidente du Comité du Livre depuis le 14 mars 2020")])
        ];
        var proposed = new NormalizedFact(1, "nomination", "affirme", "Camille Exemple", "vice-présidente",
            "Conseil des Arts", new("14 mars 2020", "2020-03-14"));

        var fact = Assert.Single(DocumentNormalization.Check([proposed], raw));

        Assert.Equal(proposed with { Fonction = null, Date = null }, fact);
    }

    [Fact]
    public void LineWrappingDoesNotSplitAFieldButDistinctCitationsDo()
    {
        const string quote = "directrice\n  générale depuis le 14\nmars 2020 au Conseil";
        RawFact[] raw = [new("Fonction", [new(1, quote), new(1, "des Arts")])];
        var proposed = new NormalizedFact(1, Fonction: "directrice générale", Organisme: "Conseil des Arts",
            Debut: new("14 mars 2020", "2020-03-14"));

        Assert.Equal(proposed with { Organisme = null }, Assert.Single(DocumentNormalization.Check([proposed], raw)));
        Assert.Equal(quote, raw[0].Citations[0].Quote);
    }

    [Fact]
    public void AQuoteCannotCutOffADigitOrPartOfARole()
    {
        RawFact[] raw = [new("Fonction", [new(1, "vice-présidente le 14 mars 2020")])];
        var cut = new NormalizedFact(1, Fonction: "présidente", Date: new("4 mars 2020", "2020-03-04"));

        Assert.Equal(new(1), Assert.Single(DocumentNormalization.Check([cut], raw)));
    }

    [Fact]
    public void InvalidFieldsDoNotEraseValidFieldsAndDistinctVariantsRemain()
    {
        RawFact[] raw = [new("Mention isolée", [new(1, "présidente")])];
        var proposed = new NormalizedFact(1, "autre", "incertain", " ", "présidente");
        var variant = proposed with { Modalite = "nie" };
        var incomplete = new NormalizedFact(1, "inconnue", "inconnue", Fonction: "Présidente", Organisme: "Comité");

        var facts = DocumentNormalization.Check([new(0), proposed, proposed, variant, incomplete, new(2)], raw);

        Assert.Equal([proposed with { Titulaire = null }, variant with { Titulaire = null }, new(1)], facts);
    }

    [Fact]
    public void DatesMustBeLiteralValidAndMatchTheCitedPrecision()
    {
        RawFact[] raw =
        [
            new("Dates citées",
                [new(1, "à compter du 1er mai 2024, depuis février 2024, 2025, de janvier 2019 à septembre 2020, 29/02/2024, 2024-06-30, 31 avril 2024.")])
        ];
        var french = new NormalizedFact(1, Date: new("à compter du 1er mai 2024", "2024-05-01"),
            Debut: new("depuis février 2024", "2024-02"), Fin: new("2025", "2025"));
        var range = new NormalizedFact(1, Debut: new("de janvier 2019", "2019-01"), Fin: new("à septembre 2020", "2020-09"));
        var numeric = new NormalizedFact(1, Date: new("29/02/2024", "2024-02-29"),
            Debut: new("2024-06-30", "2024-06-30"), Fin: new("31 avril 2024", "2024-04-30"));
        var invalid = new NormalizedFact(1, Date: new("février 2024", "2024-02-01"),
            Debut: new("1er mai 2024", "2024-05-02"), Fin: new("2024-06-30", "2024-06"));

        var facts = DocumentNormalization.Check([french, range, numeric, invalid], raw);

        Assert.Equal([french, range, numeric with { Fin = null }, new(1)], facts);
    }
}
