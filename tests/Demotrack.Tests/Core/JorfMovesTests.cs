using System.Text.Json;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

// Les textes sont ceux du Journal officiel. Les réponses sont écrites à la main : le modèle n'est pas appelé.
public sealed class JorfMovesTests
{
    private const string Finances = "Décret n° 2008-310 du 3 avril 2008 relatif à la direction générale des finances publiques";
    private static readonly string[] Merger = ["Il est créé au sein du ministère du budget, des comptes publics et de la fonction publique une direction générale des finances publiques, par la fusion de la direction générale des impôts et de la direction générale de la comptabilité publique."];

    [Theory]
    [InlineData(Finances, "Il est créé une direction générale des finances publiques.", true)]
    [InlineData("Décret n° 2008-680 du 9 juillet 2008 portant organisation de l'administration centrale du ministère de l'écologie", "L'administration centrale du ministère comprend :", true)]
    [InlineData(Finances, "La direction générale élabore la législation fiscale.", false)]
    [InlineData("Arrêté du 9 novembre 2026 relatif à la suppression d'un office de notaire", "L'office de notaire est supprimé.", false)]
    [InlineData("Arrêté du 4 mai 2010 portant création d'un traitement automatisé de données à la direction générale", "Il est créé à la direction générale un traitement.", false)]
    [InlineData("Arrêté relatif à la suppression d'un office et à la dissolution de deux sociétés civiles professionnelles", "L'office fictif et la direction fictive sont supprimés.", false)]
    public void OnlyATextThatChangesAServiceIsSent(string title, string line, bool sent) => Assert.Equal(sent, JorfMoves.Concerns(title, [line]));

    [Fact]
    public void AMergerGivesTheNewServiceAndEachOldOne()
    {
        var moves = Check(Finances, Merger, ("créé", "une direction générale des finances publiques", null, null), ("remplace", "direction générale des finances publiques", "direction générale des impôts", null),
            ("remplace", "direction générale des finances publiques", "la direction générale de la comptabilité publique", null));
        Assert.Equal([("création", null), ("remplacement", "Direction générale des impôts"), ("remplacement", "Direction générale de la comptabilité publique")], moves.Select(m => (m.Kind, m.Other)));
        Assert.All(moves, m => Assert.Equal("Direction générale des finances publiques", m.Body));
    }

    [Fact]
    public void ANameTheTextDoesNotSayIsRefused()
    {
        Assert.Empty(Check(Finances, Merger, ("créé", "direction générale du Trésor", null, null), ("remplace", "direction générale des finances publiques", "direction du budget", null),
            ("rattaché", "direction générale des finances publiques", null, null), ("remplace", "direction générale des impôts", "la direction générale des impôts", null)));
        Assert.Null(Assert.Single(Check(Finances, Merger, ("créé", "direction générale des finances publiques", null, "1er janvier 2009"))).Date);
    }

    // Sans date d'effet écrite, la date est celle de la publication, et le fait le dit.
    [Theory]
    [InlineData("Il est créé une direction interministérielle du numérique.", null, "2019-10-27", "non")]
    [InlineData("Il est créé une direction interministérielle du numérique à compter du 1er janvier 2020.", "1er janvier 2020", "2020-01-01", "oui")]
    public void TheDateSaysWhereItComesFrom(string line, string? date, string starts, string written)
    {
        var article = new JorfArticle("JORFARTI1", "JORFTEXT1", "Décret relatif à la direction interministérielle du numérique", null, null, "2019-10-27", [line]);
        var rows = JorfMoves.Write(article, Check(article.Title, article.Lines, ("créé", "direction interministérielle du numérique", null, date))).ToArray();
        var claim = Assert.Single(rows.OfType<Claim>());
        Assert.Equal((DateOnly.Parse(starts), written), (claim.Starts!.Value, claim.Attributes[JorfMoves.Written]));
        Assert.Same(claim.Org, rows[0]);
    }

    private static JorfMove[] Check(string title, string[] lines, params (string Kind, string Service, string? Other, string? Date)[] answers) =>
        [.. JorfMoves.Check(title, lines, 2008, JsonSerializer.SerializeToElement(new { changements = answers.Select(a => new { ligne = 1, relation = a.Kind, service = a.Service, autre = a.Other, date = a.Date }) }))];
}
