using System.Text;
using System.Text.Json;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;
using Notice = Demotrack.Core.Reading.ToRead;

namespace Demotrack.Tests.Core;

public sealed class BiographiesTests
{
    // La forme réelle d'une notice de ministre, au nom changé.
    private const string Minister = """
        <html><body><dialog><h1>Paramètres d'affichage</h1></dialog><main><p>Publié le 13 octobre 2025</p><p> Mis à jour le 09 décembre 2026</p>
        <h1><span>Alix Fictive</span> <br><span class="fr-text--lead"> Ministre de l'Essai</span></h1><a href="/x">Suivre sur Linkedin</a>
        <h2>Biographie</h2><p>Né(e) le 22 août 1956 à Safi (Maroc).</p><h3>Parcours professionnel</h3>
        <ul><li>Maire de Laval (2008 – juin 2017)</li><li>Présidente de l'Office d'essai (depuis octobre 2025).</li></ul><h2>Agenda</h2><p>Lundi : entretien avec M. Paul Témoin</p></main></body></html>
        """;

    [Fact]
    public void AMinisterNoticeIsSentWithoutBirthNorAgenda() =>
        Assert.Equal("1| Alix Fictive\n2| Parcours professionnel\n3| Maire de Laval (2008 – juin 2017)\n4| Présidente de l'Office d'essai (depuis octobre 2025).", Assert.Single(Open(new BiographiesEcologie(), Minister).Questions).Input);

    [Fact]
    public void EveryValueMustBeInTheNotice()
    {
        var rows = Open(new BiographiesEcologie(), Minister).Rows([JsonElement.Parse("""
            {"fonctions":[
              {"ligne":3,"civilite":null,"prenoms":"Alix","nom":"Fictive","fonction":"Maire de Laval","organisme":null,"organisme_deduit":"Commune de Laval","debut":"2008","fin":"juin 2017"},
              {"ligne":4,"civilite":null,"prenoms":"Alix","nom":"Fictive","fonction":"Présidente","organisme":"Office d'essai","organisme_deduit":null,"debut":"octobre 2025","fin":"2026"},
              {"ligne":4,"civilite":null,"prenoms":"Paul","nom":"Témoin","fonction":"Présidente","organisme":null,"organisme_deduit":null,"debut":null,"fin":null},
              {"ligne":3,"civilite":null,"prenoms":"Alix","nom":"Fictive","fonction":"Ambassadrice","organisme":null,"organisme_deduit":null,"debut":null,"fin":null}]}
            """)]).ToArray();
        // Une seule mention pour toute la carrière : la notice ne parle que d'une personne.
        var person = Assert.Single(rows.OfType<PersonMention>());
        var claims = rows.OfType<Claim>().ToArray();
        Assert.All(claims, c => Assert.Same(person, c.Person));
        Assert.Equal([("Maire de Laval", "Commune de Laval", "2008", "year", "juin 2017", "month"), ("Présidente", "Office d'essai", "octobre 2025", "month", null, null)],
            claims.Select(c => (c.Title!, c.Org!.Label, c.Starts!.Raw, c.Starts.Precision!, c.Ends?.Raw, c.Ends?.Precision)));
        Assert.Equal(("alix-fictive, ligne 3", "Alix Fictive : Maire de Laval (2008 – juin 2017)", "https://exemple.test/alix-fictive", "2026-12-09"),
            (claims[0].Locator, claims[0].Excerpt, claims[0].Attributes["page"], claims[0].Attributes["publié_le"]));
    }

    [Fact]
    public void AFeedGivesOneNoticePerNomination()
    {
        const string feed = """
            <rss xmlns:content="http://purl.org/rss/1.0/modules/content/"><channel>
            <item><title>Nomination d&#8217;Alix Fictive au poste de directrice de l&#8217;Office</title><link>https://exemple.test/nomination-alix/</link><pubDate>Fri, 03 May 2024 08:00:00 +0000</pubDate>
            <content:encoded><![CDATA[<p>Paris, le 3 mai 2024</p><p><strong>Alix</strong> Fictive (44 ans) est nommée directrice de l&#8217;Office. Elle prendra ses fonctions le 13 mai.</p><p>Contact presse :</p><p>01 00 00 00 00</p>]]></content:encoded></item>
            <item><title>Appel à candidatures : présidence de l&#8217;Autorité</title><link>https://exemple.test/appel/</link></item>
            <item><title>Retrait de produits</title><link>https://exemple.test/retrait/</link></item></channel></rss>
            """;
        var notice = Open(new BiographiesBercy(), feed);
        Assert.Equal(("nomination-alix", 2024), (notice.Key, notice.Year));
        Assert.Equal("1| Nomination d’Alix Fictive au poste de directrice de l’Office\n2| Paris, le 3 mai 2024\n3| Alix Fictive est nommée directrice de l’Office. Elle prendra ses fonctions le 13 mai.", Assert.Single(notice.Questions).Input);
    }

    [Fact]
    public void APresidentKeepsOnlyHisNameAsTitle() =>
        Assert.Equal("1| Alix Fictif\n2| 1983 : Directeur de cabinet", Assert.Single(Open(new BiographiesElysee(),
            "<html><body><h1><span class=\"pre-title\">Mandat en cours</span> Alix Fictif</h1><main><p>1983</p><p>Directeur de cabinet</p></main></body></html>").Questions).Input);

    [Theory]
    [InlineData("12 août 1954|Naissance à Rouen. Il étudie à Paris.|1979", "Il étudie à Paris.|1979")]
    [InlineData("Alix Fictif|1988-1993 puis de 1997- 2012|Député du Lot|1er mai 2012 |Maire|En 2014, il part.", "Alix Fictif|1988-1993 puis de 1997- 2012 : Député du Lot|1er mai 2012  : Maire|En 2014, il part.")]
    [InlineData("Né en décembre 1977 à Amiens, il étudie la philosophie.|Maire (1981 – 1984)", "Maire (1981 – 1984)")]
    [InlineData("Alix Fictif, 52 ans, préfet, âgé de 52 ans.", "Alix Fictif, préfet.")]
    [InlineData("Directeur pendant 10 ans", "Directeur pendant 10 ans")]
    public void NeitherBirthNorAgeIsKept(string lines, string kept) => Assert.Equal(kept, string.Join('|', Biographies.WithoutBirth(lines.Split('|'))));

    [Theory]
    [InlineData("1er juin 2024", "2024-06-01", "day")]
    [InlineData("août 2020", "2020-08-01", "month")]
    [InlineData("2012", "2012-01-01", "year")]
    [InlineData("13 mai", null, null)]
    [InlineData("2013 à 2016", null, null)]
    public void ADateKeepsItsWordsAndPrecision(string raw, string? value, string? precision) =>
        Assert.Equal(new SourceDate(raw, value is null ? null : DateOnly.Parse(value), precision), Biographies.Date(raw));

    private static Notice Open(Source source, string content) =>
        Assert.IsType<Notice>(Assert.Single(source.Read(new MemoryStream(Encoding.UTF8.GetBytes(content)), new("alix-fictive", "https://exemple.test/alix-fictive", new DateOnly(2026, 12, 27)))));
}
