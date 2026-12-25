using System.Text.Json;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class JorfReadingTests
{
    private const string Title = "Décret du 7 mars 2003 portant nomination d'un préfet";

    [Theory]
    [InlineData("M. Fictif (Alix), né le 12 mars 1960 à Lyon (Rhône), est nommé préfet du Lot.", "M. Fictif (Alix), est nommé préfet du Lot.")]
    [InlineData("Mme Fictive (née le 1er avril 1971), attachée", "Mme Fictive, attachée")]
    [InlineData("Alix Fictif, date de naissance : 12/03/1960, directeur", "Alix Fictif, directeur")]
    [InlineData("M. Fictif, né le 12 mars 1960 à Lyon est nommé préfet", "M. Fictif est nommé préfet")]
    [InlineData("Mme Fictive, née Durand, est nommée préfète.", "Mme Fictive, née Durand, est nommée préfète.")]
    [InlineData("à compter du 12 mars 2003", "à compter du 12 mars 2003")]
    public void ADateOfBirthIsNeverSent(string line, string sent)
    {
        var input = Assert.Single(JorfReading.Ask(Title, [line])).Input;
        Assert.Equal($"Titre : {Title}\n1| {sent}", input);
    }

    [Fact]
    public void AColumnOfBirthDatesIsEmptied() =>
        Assert.Equal($"Titre : {Title}\n1| NOM\n2| Date de naissance\n3| M. Alix Fictif\n4| ", Assert.Single(JorfReading.Ask(Title, ["NOM", "Date de naissance", "M. Alix Fictif", "12/03/1960"])).Input);

    [Fact]
    public void ALongListIsCutAndKeepsItsHeadingAndLineNumbers()
    {
        var questions = JorfReading.Ask(Title, ["Sont nommés conseillers :", .. Enumerable.Range(1, 60).Select(i => $"M. Fictif numéro {i} ;")]);
        Assert.Equal(2, questions.Count);
        Assert.Contains("Intertitre : Sont nommés conseillers :\n41| M. Fictif numéro 40 ;", questions[1].Input);
        // Une question ne dépend que du texte : relire l'article redonne la même.
        Assert.Equal(questions[1].Sha256, JorfReading.Ask(Title, ["Sont nommés conseillers :", .. Enumerable.Range(1, 60).Select(i => $"M. Fictif numéro {i} ;")])[1].Sha256);
    }

    [Fact]
    public void AValueAbsentFromTheTextIsErasedAndTheRestIsKept()
    {
        var measure = Assert.Single(Check(["M. Alix Fictif, préfet du Lot, est nommé préfet de l’Oise, à compter du 1er avril 2003."],
            ("nom", "Fictif"), ("prenoms", "Alix"), ("civilite", "M."), ("fonction", "préfet de l'Oise"), ("qualite", "préfet du Lot"), ("lieu", "Beauvais"), ("date", "1er avril 2003"), ("organisme_deduit", "Préfecture de l'Oise")));
        Assert.True(measure.Complete);
        Assert.Equal(("Fictif", "Alix", "préfet de l'Oise", null, "1er avril 2003"), (measure.Family, measure.Given, measure.Title, measure.Place, measure.Date));
        Assert.Equal(("Préfecture de l'Oise", true), (measure.Organization, measure.Deduced));
        // Un organisme déduit d'un lieu que le texte ne cite pas est effacé.
        Assert.Null(Assert.Single(Check(["M. Alix Fictif est nommé préfet."], ("nom", "Fictif"), ("fonction", "préfet"), ("organisme_deduit", "Préfecture du Lot"))).Organization);
    }

    [Fact]
    public void ANameFromAnotherLineIsErased() =>
        Assert.False(Assert.Single(Check(["Est nommé préfet :", "M. Alix Fictif."], ("nom", "Fictif"), ("fonction", "préfet"))).Complete);

    private static JorfMeasure[] Check(string[] lines, params (string Name, string Value)[] values)
    {
        string[] names = ["civilite", "prenoms", "nom", "qualite", "fonction", "organisme", "organisme_deduit", "lieu", "date", "fonction_precedente"];
        var item = names.ToDictionary(n => n, n => (object?)values.FirstOrDefault(v => v.Name == n).Value);
        (item["ligne"], item["mesure"]) = (1, "nomination");
        return [.. JorfReading.Check(Title, lines, JsonSerializer.SerializeToElement(new { mesures = new[] { item } }))];
    }
}
