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
    [InlineData("Mme Fictive, née Durand, est nommée à compter du 12 mars 2003.", "Mme Fictive, née Durand, est nommée à compter du 12 mars 2003.")]
    [InlineData("à compter du 12 mars 2003", "à compter du 12 mars 2003")]
    [InlineData("Mme Fictive, né(e) le 12 mars 1960", "Mme Fictive")]
    [InlineData("Mme Fictive (Alix), née Durand le 12 mars 1960 à Lyon", "Mme Fictive (Alix), née Durand le  à Lyon")]
    [InlineData("nés les 12 mars 1960 et 3 avril 1962", "nés les  et ")]
    // Un décret peut donner la date de naissance sans le dire.
    [InlineData("Fictif (Alix), 1er mars 1923, capitaine. Officier du 7 juillet 1996.", "Fictif (Alix), , capitaine. Officier du 7 juillet 1996.")]
    [InlineData("Fictif (Alix), 12.03.60, capitaine", "Fictif (Alix), , capitaine")]
    [InlineData("Fictif (Alix, Bo) (3 juin 66).", "Fictif (Alix, Bo) ().")]
    [InlineData("Fictif (Alix) (1960), capitaine", "Fictif (Alix) (), capitaine")]
    // Quand rien n'est sûr, la ligne n'est pas envoyée.
    [InlineData("Mme Fictive, née à Lyon, année 1960, est nommée préfète.", "")]
    public void ADateOfBirthIsNeverSent(string line, string sent)
    {
        var input = Assert.Single(JorfReading.Ask(Title, [line, "M. Jean Martin."], 2003)).Input;
        Assert.Equal($"Titre : {Title}\n1| {sent}\n2| M. Jean Martin.", input);
    }

    [Fact]
    public void AColumnOfBirthDatesIsEmptied() =>
        Assert.Equal($"Titre : {Title}\n1| NOM\n2| Date de naissance\n3| M. Alix Fictif\n4| ", Assert.Single(JorfReading.Ask(Title, ["NOM", "Date de naissance", "M. Alix Fictif", "12/03/1960"], 2003)).Input);

    [Fact]
    public void APieceThatNamesNobodyIsNotSent()
    {
        var questions = JorfReading.Ask(Title, [.. Enumerable.Range(1, 80).Select(i => $"{i} % du tarif ;"), "M. Fictif est nommé directeur."], 2003);
        Assert.Contains("\n81| M. Fictif", Assert.Single(questions).Input, StringComparison.Ordinal);
    }

    [Fact]
    public void ALongListIsCutAndKeepsItsHeadingAndLineNumbers()
    {
        var questions = JorfReading.Ask(Title, ["Sont nommés conseillers :", .. Enumerable.Range(1, 60).Select(i => $"M. Fictif numéro {i} ;")], 2003);
        Assert.Equal(2, questions.Count);
        Assert.Contains("Intertitre : Sont nommés conseillers :\n41| M. Fictif numéro 40 ;", questions[1].Input);
        // Une question ne dépend que du texte : relire l'article redonne la même.
        Assert.Equal(questions[1].Sha256, JorfReading.Ask(Title, ["Sont nommés conseillers :", .. Enumerable.Range(1, 60).Select(i => $"M. Fictif numéro {i} ;")], 2003)[1].Sha256);
    }

    // La forme de l'arrêté du 30 juillet 2025 (JORFTEXT000052010121), aux noms changés : le nom, l'administration et la ville, une ligne chacun.
    [Fact]
    public void ARowOfAListIsNeverCutAndEveryPassageOfNamesIsSent()
    {
        var names = Enumerable.Range(0, 100).Select(i => $"FICTIVE Alix{(char)('a' + i % 26)}{(char)('a' + i / 26)}").ToArray();
        var questions = JorfReading.Ask("Arrêté du 30 juillet 2025 portant affectation d'élèves", ["Sont affectés :", .. names.SelectMany(n => new[] { n, "Ministère de l'intérieur", "Paris" })], 2025);
        var sent = questions.Select(q => q.Input.Split('\n').Where(l => l.Contains('|')).Select(l => l.Split("| ")[1]).ToArray()).ToArray();
        Assert.Equal(names, sent.SelectMany(l => l).Where(l => l.StartsWith("FICTIVE", StringComparison.Ordinal)));
        Assert.All(sent.Skip(1), passage => Assert.StartsWith("FICTIVE", passage[0]));
    }

    [Theory]
    [InlineData("FICTIVE Alix", true)]
    [InlineData("DE LA FICTION-TEST Anne-Lise", true)]
    [InlineData("Alix FICTIVE", true)]
    [InlineData("Mme FICTIVE (Alix, Bo)", true)]
    [InlineData("Conseil d'Etat", false)]
    [InlineData("Ministère de la culture", false)]
    [InlineData("Paris", false)]
    [InlineData("MINISTÈRE DE LA CULTURE", false)]
    public void AListIsRecognizedByItsNames(string line, bool name) => Assert.Equal(name, JorfActs.IsOnlyAName(line));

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

    [Theory]
    [InlineData("membre titulaire du conseil d'administration", true)]
    [InlineData("directeur général adjoint", true)]
    // « président » n'est écrit nulle part. Les mots du texte dans un autre ordre ne font pas une fonction.
    [InlineData("président du conseil d'administration", false)]
    [InlineData("administration conseil titulaire générale", false)]
    public void AFunctionIsReadAcrossTheHeadingWhateverItsAgreement(string title, bool kept) =>
        Assert.Equal(kept ? title : null, Assert.Single(Check(["Alix Fictif", "Sont nommés au conseil d'administration, membres titulaires du conseil d'administration :", "Mmes Fictives, directrices générales adjointes."],
            ("nom", "Fictif"), ("fonction", title))).Title);

    // Le modèle a écrit ces noms avec un N grec et un Ç cyrillique (#714).
    [Theory]
    [InlineData("CARE\u039DCO", "Jean-Fran\u04ABois", "CARENCO")]
    [InlineData("CARE\u039DTO", "Jean-Fran\u04ABois", null)]
    public void ALetterOfAnotherAlphabetIsReadInTheText(string family, string given, string? kept)
    {
        var measure = Assert.Single(Check(["M. Jean-François CARENCO, chargé des outre-mer."], ("nom", family), ("prenoms", given), ("fonction", "chargé des outre-mer")));
        Assert.Equal((kept, "Jean-François"), (measure.Family, measure.Given));
    }

    [Fact]
    public void ANameAbsentFromTheArticleIsErased() =>
        Assert.False(Assert.Single(Check(["Est nommé préfet :", "M. Alix Fictif."], ("nom", "Exemple"), ("fonction", "préfet"))).Complete);

    // Un nom coupé n'est pas celui que donne le texte.
    [Theory]
    [InlineData("Amoura", "Mohamed", "11 mai 2003", true)]
    [InlineData("Amour", "Mohamed", "11 mai 2003", false)]
    [InlineData("Amoura", "Moha", "11 mai 2003", false)]
    [InlineData("Amoura", "Mohamed", "1 mai 2003", false)]
    public void AValueIsMadeOfWholeWords(string family, string given, string date, bool whole)
    {
        var measure = Assert.Single(Check(["MM. Mohamed Amoura, préfet du Lot, le 11 mai 2003."], ("civilite", "M."), ("nom", family), ("prenoms", given), ("date", date), ("fonction", "préfet du Lot")));
        Assert.Equal(whole, (measure.Family, measure.Given, measure.Date) == (family, given, date));
        Assert.Equal("M.", measure.Civility);
    }

    // Décret du 21 juin 2017 : la réponse citait la ligne « Est nommé secrétaire d'Etat […] : », le nom est à la suivante.
    [Theory]
    [InlineData("M. Bo Exemple.", "Fictif")]
    [InlineData("M. Alix Fictif, conseiller.", null)] // Deux lignes portent ce nom : rien ne dit laquelle.
    public void AnAnswerThatCitesTheHeadingStillFindsTheOnlyLineWithTheName(string next, string? family) =>
        Assert.Equal(family, Assert.Single(Check(["Est nommé préfet :", "M. Alix Fictif, préfet du Lot.", next], ("nom", "Fictif"), ("prenoms", "Alix"), ("fonction", "préfet"))).Family);

    private static JorfMeasure[] Check(string[] lines, params (string Name, string Value)[] values)
    {
        string[] names = ["civilite", "prenoms", "nom", "qualite", "fonction", "organisme", "organisme_deduit", "lieu", "date", "fonction_precedente"];
        var item = names.ToDictionary(n => n, n => (object?)values.FirstOrDefault(v => v.Name == n).Value);
        (item["ligne"], item["mesure"]) = (1, "nomination");
        return [.. JorfReading.Check(Title, lines, 2003, JsonSerializer.SerializeToElement(new { mesures = new[] { item } }))];
    }
}
