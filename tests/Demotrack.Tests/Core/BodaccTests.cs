using Demotrack.Core.Build;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class BodaccTests
{
    private const string Siren = "388286056";
    private static readonly Guid Person = Guid.NewGuid(), Company = Guid.NewGuid();
    private static readonly Row[] Rows = [.. new Bodacc().Read(new MemoryStream(Extrait.Bytes("bodacc.json")), new(Siren, "", default))];

    // Trois annonces réelles. Celle de 2017 est mal encodée par la source.
    [Fact]
    public void ANoticeNeverMentionsAPerson()
    {
        Assert.Equal(2, Rows.OfType<Claim>().Count());
        Assert.Equal("texte mal encodé par la source", Assert.Single(Rows.OfType<Rejection>()).Reason);
        Assert.Empty(Rows.OfType<PersonMention>());
        Assert.All(Rows.OfType<Claim>(), c => Assert.Null(c.Person));
    }

    [Fact]
    public void ADeclaredMandateIsConfirmedByTheFirstAndLastNotices()
    {
        var episode = Confirm("Pierre", "BIHL", null, null);
        Assert.Equal(["CONSEIL GENERAL DU HAUT-RHIN représenté par BIHL (Pierre)", "CONSEIL DEPARTEMENTAL DU HAUT-RHIN (AFJ) représenté par BIHL Pierre"],
            episode.Proofs.Select(p => p.Fact.Excerpt[p.Fact.Excerpt.IndexOf("CONSEIL ", StringComparison.Ordinal)..]).ToArray());
        Assert.All(episode.Proofs, p => Assert.StartsWith("https://", p.Fact.Attributes["page"], StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Jean", "DIRINGER", null, null)]        // L'annonce cite Jean-Paul.
    [InlineData("Paul", "BIHL", null, null)]            // Un autre prénom.
    [InlineData("Pierre", "BIHL", null, 2010)]          // Mandat fini depuis longtemps.
    [InlineData("Pierre", "BIHL", 2025, null)]          // Mandat pas encore commencé.
    public void ANamesakeOrAnotherPeriodConfirmsNothing(string given, string family, int? start, int? end) => Assert.Empty(Confirm(given, family, start, end).Proofs);

    [Fact]
    public void AnotherCompanyConfirmsNothing() => Assert.Empty(Confirm("Pierre", "BIHL", null, null, "111111118").Proofs);

    // Tournures réelles, avec des personnes et des adresses fictives.
    [Theory]
    [InlineData("Membre du conseil : Fictif Paul né(e) le 01/02/1903 à Pau de nationalité Française demeurant 1 rue du Président Exemple 99999 Essai France ; Administrateur : ESSAI Anne", "Membre du conseil : Fictif Paul ; Administrateur : ESSAI Anne")]
    [InlineData("Administrateur : X REPRESENTE PAR FICTIF PAUL NE(E) LE 01/02/1903 A ESSAI DE NATIONALITE FRANCAISE 1 CHE DE L'EXEMPLE 99999 ESSAI, modification de l'Administrateur ESSAI Anne", "Administrateur : X REPRESENTE PAR FICTIF PAUL , modification de l'Administrateur ESSAI Anne")]
    [InlineData("Administrateur : FICTIF PAUL, NE LE 01/ 02/1903 A ESSAI (99), DEMEURANT : 1 RUE DE L'ESSAI 99999 ESSAI, FRANCAIS. ", "Administrateur : FICTIF PAUL")]
    [InlineData("Fictif Paul Adresse : 1 avenue Exemple 99999 Essai Commissaire aux comptes titulaire : ESSAI Anne", "Fictif Paul  Commissaire aux comptes titulaire : ESSAI Anne")]
    [InlineData("Administrateur : FICTIF Paul demeurant 1 rue Exemple en fonction le 3 mars 2020", "Administrateur : FICTIF Paul  en fonction le 3 mars 2020")]
    [InlineData("Présidente : FICTIF (Anne) née LE CORRE ; Membre : ESSAI Paul", "Présidente : FICTIF (Anne) née LE CORRE ; Membre : ESSAI Paul")]
    [InlineData("Département Exemple, représenté par FICTIF (Paul) 12 bd Eugène Exemple 99999 Essai", "Département Exemple, représenté par FICTIF (Paul)")]
    [InlineData("Administrateur : SAS RUE EXEMPLE représenté par FICTIF Paul en fonction le 3 mars 2020", "Administrateur : SAS RUE EXEMPLE représenté par FICTIF Paul en fonction le 3 mars 2020")]
    public void ABirthOrAPrivateAddressIsNeverKept(string written, string kept) => Assert.Equal(kept, Bodacc.Private().Replace(written, " ").Trim());

    // Les trois écritures du bulletin, avec des personnes fictives.
    [Theory]
    [InlineData("nomination de l'Administrateur : FICTIF, Paul Jean ; nomination du Directeur général délégué : ESSAI, Anne", "Administrateur|FICTIF Paul Jean", "Directeur général délégué|ESSAI Anne")]
    [InlineData("Président du conseil d'administration : FICTIF Paul Jean Administrateur : ESSAI Anne nom d'usage : EXEMPLE Commissaire aux comptes titulaire : AUTRE Luc", "Président du conseil d'administration|FICTIF Paul Jean", "Administrateur|ESSAI Anne")]
    [InlineData("Administrateur partant : FICTIF (Paul), Gérant : ESSAI Anne en fonction le 3 mars 2020", "Administrateur|FICTIF (Paul)|fin", "Gérant|ESSAI Anne")]
    public void AnOfficeIsReadWithItsHolder(string board, params string[] expected) =>
        Assert.Equal(expected, MandatsBodacc.Read(board).Select(o => $"{o.Title}|{o.Name}{(o.Leaving ? "|fin" : "")}"));

    [Fact]
    public void OnlySomeoneAlreadyTiedToTheCompanyGetsAnOffice()
    {
        const string board = "Administrateur : FICTIF Paul Jean ; Président : ESSAI Anne ; Gérant : SOCIETE EXEMPLE représenté par FICTIF Paul ; Administrateur : FICTIF Pauline";
        var linked = MandatsBodacc.Load(new HashSet<string> { $"{Siren}|Paul, Luc|Fictif", "111111118|Anne|Essai" })[Siren];
        var rows = MandatsBodacc.Write("A1", "$", Siren, "SOCIETE EXEMPLE", board, new Dictionary<string, string>(), linked).ToArray();
        var claim = Assert.Single(rows.OfType<Claim>());
        Assert.Equal(("direction", "Administrateur", "Fictif", "Paul Jean", Siren), (claim.Kind, claim.Title, claim.Person!.FamilyName, claim.Person.GivenNames, claim.Org!.Identifiers.Single().Value));
    }

    private static Episode Confirm(string given, string family, int? start, int? end, string siren = Siren)
    {
        var episode = new Episode(Guid.NewGuid(), Person, Company, null, "direction", "Administrateur", Year(start), Year(end), default, default, true, []);
        var facts = Rows.OfType<Claim>().Select(c => new Fact(Guid.NewGuid(), "bodacc", c.Key, c.Kind, null, null, null, null, null, null, null, null, null, null, null,
            c.Attributes, default, default) { Excerpt = c.Excerpt });
        return Assert.Single(Notices.Confirm([episode], facts, _ => siren, _ => [(given, family)]));
    }

    private static When? Year(int? year) => year is { } y ? new(null, new(y, 1, 1), "year") : null;
}
