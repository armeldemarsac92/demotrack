using Demotrack.Core.Build;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class OrganizationsTests
{
    private static readonly Overrides None = new([], []);

    [Fact]
    public void AMinistryOfTheDirectoryMeetsTheSameMinistryNamedElsewhere()
    {
        var card = Assert.Single(Build(Mention("Ministère de la Culture", "service", ("dila", "a")), Mention("MINISTERE DE LA CULTURE"), Mention("Ministère de la culture")));
        Assert.Equal(("Ministère de la Culture", "service", true), (card.Name, card.Kind, card.Identified));
        Assert.Equal([(true, "même libellé"), (false, "même libellé"), (false, "même libellé")],
            card.Members.Select(m => (m.Established, m.Reasons.Single())).OrderByDescending(m => m.Established));
    }

    [Fact]
    public void ADifferentLabelStaysUnidentified()
    {
        var cards = Build(Mention("Ministère de la Culture", "service", ("dila", "a")), Mention("Ministère de la Culture et du Patrimoine"));
        Assert.Equal(["Ministère de la Culture et du Patrimoine"], cards.Where(c => !c.Identified).Select(c => c.Name));
    }

    [Fact]
    public void TwoServicesWithTheSameLabelOrSirenStayApart()
    {
        // « Bureau du personnel », cité sans autre précision, ne désigne aucun des deux.
        var cards = Build(Mention("Bureau du personnel", "service", ("dila", "a"), ("siren", "110000015")), Mention("Bureau du personnel", "service", ("dila", "b"), ("siren", "110000015")),
            Mention("Bureau du personnel"), Mention("bureau du personnel"));
        Assert.Equal([(true, 1, "110000015"), (true, 1, "110000015"), (false, 2, null)], cards.OrderByDescending(c => c.Identified).Select(c => (c.Identified, c.Members.Length, c.Siren)));
    }

    [Fact]
    public void AGenericNameInTheActsOfSeveralMinistriesIsSeveralBodies()
    {
        static Organization Of(string label, string? ministry) => Mention(label) with { Attributes = ministry is null ? new Dictionary<string, string>() : new() { ["ministère"] = ministry } };
        Assert.Equal([2, 1, 1], Build(Of("cabinet du ministre", "INT"), Of("Cabinet du ministre", "INT"), Of("cabinet du ministre", "TRA"), Of("cabinet du ministre", null)).Select(c => c.Members.Length).OrderDescending());
        Assert.Single(Build(Of("commission d'agrément", "INT"), Of("commission d'agrément", null)));
        // Un répertoire connaît ce nom : un seul organisme.
        Assert.Single(Build(Of("Office national des forêts", "AGR"), Of("Office national des forêts", "DEV"), Mention("Office national des forêts", "service", ("dila", "a"))));
    }

    // Le lieu entre parenthèses, ou après un tiret : le même nom, si un répertoire le porte ainsi.
    [Fact]
    public void APlaceInBracketsIsPartOfAnOfficialName()
    {
        var bastia = Mention("Institut régional d'administration - Bastia", "service", ("dila", "a"));
        var cards = Build(bastia, Mention("INSTITUT REGIONAL D'ADMINISTRATION (Bastia)"), Mention("Institut régional d'administration (Lyon)"), Mention("Institut régional d'administration"));
        Assert.Equal([2, 1, 1], cards.Select(c => c.Members.Length).OrderDescending());
        Assert.Equal(2, Assert.Single(cards, c => c.Identified).Members.Length);
        // Sans répertoire, rien ne dit que ces deux noms n'en font qu'un.
        Assert.Equal(2, Build(Mention("Institut régional d'administration - Bastia"), Mention("Institut régional d'administration (Bastia)")).Length);
    }

    // « L'arme du train » n'est pas la société LE TRAIN, mais « La Poste » écrite une fois sans majuscule reste La Poste.
    [Fact]
    public void AWordTheActsWriteWithoutACapitalNamesNoCompany()
    {
        static Organization Act(string label) => Mention(label) with { Attributes = new Dictionary<string, string> { ["ministère"] = "ARM" } };
        var cards = Build(Mention("LE TRAIN", null, ("siren", "881964241")), Act("train"), Act("TRAIN"), Mention("Spl des territoires"), Act("territoires"),
            Mention("LA POSTE", null, ("siren", "356000000")), Act("La Poste"), Act("la Poste"), Act("poste"));
        Assert.Equal(["LA POSTE 4 False", "LE TRAIN 1 False", "Spl des territoires 1 False", "TRAIN 2 True", "territoires 1 True"],
            cards.Select(c => $"{c.Name} {c.Members.Length} {c.Common}").Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("SDIS 01", "SDIS 02", 2)]
    [InlineData("Commission mixte paritaire : loi de finances pour 2025", "Commission mixte paritaire : loi de finances pour 2026", 2)]
    [InlineData("S.D.I.S. 01", "S D I S  01", 1)]
    public void ANumberIsPartOfTheLabel(string first, string second, int cards) => Assert.Equal(cards, Build(Mention(first), Mention(second)).Length);

    [Fact]
    public void ARenumberedServiceKeepsOneCardAndItsLastName()
    {
        // Deux numéros du même répertoire, réunis par une mention qui porte les deux.
        var before = Mention("Centre national du livre", "service", ("dila", "185")) with { LastSeen = new(2019, 1, 2) };
        var after = Mention("Centre national du livre (CNL)", "service", ("dila", "a"), ("dila", "185"), ("siren", "110000015")) with { LastSeen = new(2026, 12, 1) };
        var last = Mention("Centre national du livre et de la lecture (CNL)", "service", ("dila", "a"), ("siren", "110000015")) with { LastSeen = new(2026, 12, 24) };
        var card = Assert.Single(Build(before, after, last, Mention("CNL")));
        Assert.Equal(("Centre national du livre et de la lecture (CNL)", 4), (card.Name, card.Members.Length));
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("180043036", 1)]
    [InlineData("110000015", 2)]
    public void AServiceMeetsTheLegalUnitOfTheSameName(string? siren, int cards) =>
        Assert.Equal(cards, Build(Mention("Météo-France", "service", siren is null ? [("dila", "a")] : [("dila", "a"), ("siren", siren)]), Mention("Météo-France", null, ("siren", "180043036"))).Length);

    [Theory]
    [InlineData(2019, 3)]
    [InlineData(2025, 2)]
    public void AServiceGoneBeforeThePieceIsNotTheOneItCites(int year, int cards) =>
        Assert.Equal(cards, Build(Mention("Commission européenne", "service", ("dila", "a")) with { LastSeen = new(2020, 3, 1) },
            Mention("Commission européenne", "service", ("dila", "b")) with { LastSeen = new(2026, 12, 1) }, Mention("COMMISSION EUROPEENNE") with { FirstSeen = new(year, 1, 1) }).Length);

    [Fact]
    public void ADirectoryPageReusedForAnotherServiceMakesTwoCards()
    {
        // Cas réels : l'annuaire garde le numéro de la page, pas celui du service.
        var card = Build(Mention("Sous-direction des administrations de l'Etat", "service", ("dila", "a")), Mention("Sous-direction des aléas et des ouvrages hydrauliques", "service", ("dila", "a")));
        Assert.Equal(2, card.Length);
        Assert.Equal(2, Build(Mention("Bureau 2A. Couverture maladie universelle", "service", ("dila", "a")), Mention("Bureau 2A. Accès aux soins", "service", ("dila", "a"))).Length);
        Assert.Single(Build(Mention("Mission Relations internationales", "service", ("dila", "a")), Mention("Mission Relations européennes et internationales", "service", ("dila", "a"))));
    }

    [Fact]
    public void TheNameShownIsTheOneThatWasWritten() =>
        Assert.Equal("SEM Haute-Marne Immobail", Assert.Single(Build(Mention("SEM Haute-Marne Immobail"), Mention("SEM Haute-Marne Immobail"), Mention("HAUTE-MARNE IMMOBAIL"))).Name);

    // Un organe cité par son seul numéro prend le nom de ses autres pièces, et le dernier s'il en a changé.
    [Fact]
    public void TheLatestDatedNameIsShownAndABareNumberFollows()
    {
        Organization Named(string number, string name, string since) => Mention(name, "organe parlementaire", ("europarl:organe", number), ("europarl:organe", "REGI")) with { Attributes = new Dictionary<string, string> { ["depuis"] = since } };
        var card = Assert.Single(Build(Named("3", "Commission de la politique régionale", "1999-07-21"),
            Named("5", "Commission de la politique régionale", "2002-01-17"), Named("4", "Commission du développement régional", "2024-07-16")));
        Assert.Equal("Commission du développement régional", card.Name);
        var bare = new[] { Mention("", null, ("europarl:organe", "4")), Mention("", null, ("europarl:organe", "9")) };
        Assert.Equal([(bare[0], 0)], OrganizationCard.Follow([card], bare).Select(f => (f.Mention, f.Card)));
    }

    [Theory]
    [InlineData("AIRBUS SE", "Airbus", 1)]
    [InlineData("GETLINK S.E.", "Getlink SE", 1)]
    [InlineData("Decathlon (SE)", "Decathlon", 1)]
    [InlineData("EXEMPLE SE", "EXEMPLE SAS", 2)]
    [InlineData("SE LOGER", "Loger", 2)]
    public void AEuropeanCompanyKeepsItsName(string first, string second, int cards) => Assert.Equal(cards, Build(Mention(first), Mention(second)).Length);

    [Fact]
    public void ANameWithTwoLegalFormsIsNotJoined() => Assert.Equal(3, Build(Mention("GIP DU CAMPUS"), Mention("SPL Le Campus"), Mention("Campus")).Length);

    [Fact]
    public void ASirenAloneMakesOneCard() => Assert.Single(Build(Mention("Exemple SA", null, ("siren", "552100554")), Mention("EXEMPLE", null, ("siren", "552100554"))));

    [Fact]
    public void AMinistryRenumberedAtEachLegislatureIsOneCard() =>
        Assert.Single(Build(Mention("Ministère de la justice", "ministère", ("assemblee:organe", "PO1")), Mention("Ministère de la justice", "ministère", ("assemblee:organe", "PO2"))));

    [Fact]
    public void TheCommissionsOfTheTwoAssembliesStayApart() =>
        Assert.Equal(2, Build(Mention("Commission des affaires sociales", "organe parlementaire", ("assemblee:organe", "PO1")),
            Mention("Commission des affaires sociales", "organe parlementaire", ("senat:organe", "7"))).Length);

    [Fact]
    public void AManualDecisionWinsAndTheOrderDoesNotMatter()
    {
        var (a, b, c) = (Mention("Agence A"), Mention("Agence A"), Mention("Agence du même nom"));
        Assert.Equal(2, Organizations.Build([a, b], new([], [(a.Id, b.Id)])).Length);
        var card = Assert.Single(Organizations.Build([a, b, c], new([(a.Id, c.Id)], [])));
        Assert.Equal(3, card.Members.Length);
        Assert.Equal(card.Members.Select(m => m.Mention.Id), Assert.Single(Organizations.Build([c, b, a], new([(a.Id, c.Id)], []))).Members.Select(m => m.Mention.Id));
    }

    private static OrganizationCard[] Build(params Organization[] mentions) => Organizations.Build(mentions, None);

    private static Organization Mention(string label, string? kind = null, params (string Authority, string Value)[] identifiers) =>
        new(Guid.NewGuid(), "source", Guid.NewGuid().ToString(), label, kind, [.. identifiers.Select(i => new MentionIdentifier(i.Authority, i.Value))], new Dictionary<string, string>());
}
