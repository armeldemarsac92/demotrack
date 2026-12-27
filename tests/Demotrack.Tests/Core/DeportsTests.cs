using System.Text;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class DeportsTests
{
    private const string Suite = "pris en application de l’article 2-1 du décret n° 59-178 du 22 janvier 1959 relatif aux attributions des ministres";

    // Trois entrées réelles du registre, aux noms changés : un décret, son abrogation, et une entrée vide.
    [Fact]
    public void ARepealEndsTheDecreeItNames()
    {
        var rows = Read(Minister("La ministre des solidarités et de la santé", "Anne FICTIVE",
            ($"Décret n° 2017-1088 du 29 mai 2017 {Suite}", "La ministre ne connaît pas des actes relatifs à un institut."),
            ($"Décret n° 2018-876 du 10 octobre 2018 abrogeant le décret n° 2017-1088 du 29 mai 2017 {Suite}", "Le décret n° 2017-1088 du 29 mai 2017 pris en application du décret n° 59-178 du 22 janvier 1959 est abrogé."),
            ("", "")));

        var decree = Assert.Single(rows.OfType<Activity>(), a => a.Kind == Deports.Kind);
        // Le décret qui abroge reste une pièce, et n'écarte personne.
        Assert.Equal((Deports.Repeal, decree.Details["abrogé_par"]), Assert.Single(rows.OfType<Activity>(), a => a != decree) is var repeal ? (repeal.Kind, repeal.Key) : default);
        Assert.Equal(("2017-1088", "abrogé"), (decree.Key, decree.Status));
        Assert.Equal((new DateOnly(2017, 5, 29), new DateOnly(2018, 10, 10)), (decree.Starts!.Value!.Value, decree.Ends!.Value!.Value));
        var claim = Assert.Single(rows.OfType<Claim>());
        Assert.Equal(("ministre des solidarités et de la santé", "Ministère des solidarités et de la santé", "2017-05-29"), (claim.Title, claim.Org!.Label, claim.Attributes["signé_le"]));
        Assert.Equal(("Anne", "FICTIVE"), (claim.Person!.GivenNames, claim.Person.FamilyName));
        Assert.Equal("ministre écarté", Assert.Single(rows.OfType<Participation>()).Role);
        Assert.Single(rows.OfType<Rejection>());
    }

    [Fact]
    public void ADecreeGivesItsArticleOrSaysItIsMissing()
    {
        var file = Minister("ministre des sports", "Paul Fictif", ($"Décret n° 2019-524 du 27 mai 2019 {Suite}", "Le ministre ne connaît pas des actes relatifs à un club."));
        var found = Assert.Single(Read(file, "2019-524|https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI1").OfType<Activity>());
        Assert.Equal("https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI1", found.Details["page"]);
        Assert.False(found.Details.ContainsKey("sans_article"));
        var missing = Assert.Single(Read(file).OfType<Activity>());
        Assert.Equal("https://registre.example/decret", missing.Details["page"]);
        Assert.NotEmpty(missing.Details["sans_article"]);
    }

    [Theory]
    [InlineData($"Décret n° 2017-1257 du 9 août 2017 {Suite}", "2017-1257")]
    [InlineData("Décret n° 2018-890 du 16 octobre 2018 abrogeant des décrets pris en application du décret n° 59-178 du 22 janvier 1959 relatif aux attributions des ministres", "2018-890")]
    [InlineData("Décret n° 2017-1070 du 24 mai 2017 relatif aux attributions du ministre de l'action et des comptes publics", null)]
    public void OnlyARecusalDecreeIsKept(string title, string? number) => Assert.Equal(number, Deports.Number(title));

    private static Row[] Read(string xml, params string[] articles) =>
        [.. new Deports().Read(new MemoryStream(Encoding.UTF8.GetBytes(xml)), new("registre", "https://registre.example", new DateOnly(2026, 9, 24)) { Kept = articles.ToHashSet() })];

    private static string Minister(string office, string name, params (string Title, string Text)[] decrees) =>
        $"<Gouvernements><Gouvernement><Ministere><Ministre><Fonction>{office}\n</Fonction><Signataire>{name}\n</Signataire>{string.Concat(decrees.Select(d => $"<Decret_conflit_2_1><Titre_decret>{d.Title}</Titre_decret><Url_decret>https://registre.example/decret</Url_decret><Contenu_Decret>{d.Text}</Contenu_Decret></Decret_conflit_2_1>"))}<Decret_conflit_2_2/></Ministre></Ministere></Gouvernement></Gouvernements>";
}
