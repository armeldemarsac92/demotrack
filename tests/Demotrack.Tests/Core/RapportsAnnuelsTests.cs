using System.Text;
using System.Text.Json;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class RapportsAnnuelsTests
{
    // La forme réelle d'une notice, au nom changé : une phrase coupée en deux lignes, une image dans la page, une date de naissance dans sa case.
    private const string Page = """
        <html><body><img src="data:image/png;base64,AAAA1960"/><div>Alix <span>Fictive</span></div><div>Âge :</div><div>53 ans</div><div>DATE DE NAISSANCE :</div><div>16 décembre</div><div>1972</div>
        <div>Née le 16/12/1972, de nationalité française.</div><div>68</div><div>Mandats et fonctions en cours</div><div>• Administratrice d'Essai Énergie</div>
        <div>Mandats expirés au cours des cinq dernières années</div><div>• Présidente de l'Office d'essai de mai 2021 à</div><div>octobre 2023</div><div>• Membre du conseil de Fictif SA</div></body></html>
        """;

    [Fact]
    public void AReportKeepsItsTextWithoutBirthNorAge() =>
        Assert.Equal("Alix Fictive|Âge :|DATE DE NAISSANCE :|Née le , de nationalité française.|Mandats et fonctions en cours|• Administratrice d'Essai Énergie|" +
            "Mandats expirés au cours des cinq dernières années|• Présidente de l'Office d'essai de mai 2021 à|octobre 2023|• Membre du conseil de Fictif SA", string.Join('|', RapportsAnnuels.Extract(Page, 2026)));

    [Theory]
    [InlineData("Né en\n1960 à Lyon", "Né en\n à Lyon")]
    [InlineData("Date de naissance\n3 mars 1965", "Date de naissance\n")]
    [InlineData("Alix Fictif\n12 mars 1960\nPremière nomination : 3 mai 2016", "Alix Fictif\n\nPremière nomination : 3 mai 2016")]
    [InlineData("Alix Fictif (64 ans), nommé pour 4 ans", "Alix Fictif , nommé pour 4 ans")]
    public void NoAgeIsLeft(string text, string kept) => Assert.Equal(kept, RapportsAnnuels.WithoutAge(text, 2026));

    // Les notices tiennent ensemble. Une résolution d'assemblée générale emploie les mêmes mots, dans de longues lignes.
    [Fact]
    public void TheNoticesAreFoundAmongOtherPages()
    {
        var other = Enumerable.Repeat("Le chiffre d'affaires progresse.", 600);
        var resolutions = Enumerable.Repeat("Administrateurs : " + new string('x', 300) + " nés, mandats expirés", 300);
        var notices = Enumerable.Range(0, 60).SelectMany(_ => new[] { "Mandats en cours", "Administratrice de Fictif SA", "Son parcours." }).ToArray();
        Assert.Equal(notices, RapportsAnnuels.Notices([.. other, .. notices, .. other, .. resolutions]));
    }

    [Fact]
    public void APassageKeepsLineNumbersAndSharesItsEndWithTheNext()
    {
        var questions = Read(string.Join('\n', Enumerable.Range(0, 300).Select(i => $"Mandats en cours {new string('x', 80)} {i}"))).Questions;
        Assert.True(questions.Count > 1);
        Assert.All(questions, q => Assert.StartsWith("1| Rapport annuel de FICTIF SA\n", q.Input));
        // La dernière ligne d'un passage est aussi dans le suivant.
        Assert.All(questions.Zip(questions.Skip(1)), pair => Assert.Contains(pair.First.Input.Split('\n')[^1], pair.Second.Input));
        Assert.EndsWith(" 299", questions[^1].Input);
    }

    [Fact]
    public void AnExpiredOfficeIsOverEvenWithoutADate()
    {
        var text = string.Join('\n', RapportsAnnuels.Extract(Page, 2026).Concat(Enumerable.Repeat("Mandats", 3)));
        var answer = JsonElement.Parse("""
            {"fonctions":[
              {"ligne":5,"civilite":null,"prenoms":"Alix","nom":"Fictive","fonction":"Administratrice","organisme":"Essai Énergie","organisme_deduit":null,"debut":null,"fin":null},
              {"ligne":7,"civilite":null,"prenoms":"Alix","nom":"Fictive","fonction":"Présidente","organisme":"Office d'essai","organisme_deduit":null,"debut":"mai 2021","fin":"octobre 2023"},
              {"ligne":9,"civilite":null,"prenoms":"Alix","nom":"Fictive","fonction":"Membre du conseil","organisme":"Fictif SA","organisme_deduit":null,"debut":null,"fin":"expirés"}]}
            """);
        // Deux passages qui se recouvrent rendent deux fois la même fonction : elle n'est gardée qu'une fois.
        var rows = Read(text).Rows([answer, answer]).ToArray();
        Assert.Single(rows.OfType<PersonMention>());
        // L'extrait dit de qui parle une ligne qui ne la nomme pas.
        Assert.Equal("Rapport annuel de FICTIF SA, Alix Fictive : • Administratrice d'Essai Énergie", rows.OfType<Claim>().First().Excerpt);
        Assert.Equal([("Administratrice", null, null, null), ("Présidente", "mai 2021", "octobre 2023", null), ("Membre du conseil", null, "expirés", "fin de fonctions")],
            rows.OfType<Claim>().Select(c => (c.Title, c.Starts?.Raw, c.Ends?.Raw, c.Attributes.GetValueOrDefault("mesure"))));
    }

    // « Sous-préfète dans l'Isère et dans le Nord » : deux fonctions. Le passage suivant, qui écrit l'organisme autrement, n'en ajoute pas.
    [Fact]
    public void OneOfficeInTwoBodiesIsTwoOffices()
    {
        static JsonElement Answer(params string[] bodies) => JsonSerializer.SerializeToElement(new { fonctions = bodies.Select(b =>
            new { ligne = 2, civilite = "Mme", prenoms = "Alix", nom = "Fictive", fonction = "Administratrice", organisme = b, organisme_deduit = (string?)null, debut = "2021", fin = (string?)null }) });
        var rows = Read("Mandats en cours de Mme Alix Fictive : administratrice d'Essai Énergie et de Fictif Santé depuis 2021\nMandats en cours")
            .Rows([Answer("Essai Énergie", "Fictif Santé", "Fictif Santé"), Answer("Énergie")]);
        Assert.Equal(["Essai Énergie", "Fictif Santé"], rows.OfType<Claim>().Select(c => c.Org?.Label));
    }

    private static ToRead Read(string text) => Assert.IsType<ToRead>(Assert.Single(new RapportsAnnuels().Read(new MemoryStream(Encoding.UTF8.GetBytes(text)),
        new Edition("FICTIF SA 2026", "https://exemple.test/rapport.zip", new DateOnly(2026, 3, 12)))));
}
