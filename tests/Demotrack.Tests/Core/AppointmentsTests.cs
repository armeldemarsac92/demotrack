using System.Text.RegularExpressions;
using Demotrack.Core.Build;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed partial class AppointmentsTests
{
    private static readonly string Text = File.ReadAllText(Path.Combine(SchemaTests.Root(), "tests", "golden", "nominations.csv"));

    [Fact]
    public void TheFileCoversTenIssues()
    {
        var all = Appointments.Parse(Text);
        Assert.Equal(10, all.Select(a => a.Issue).Distinct().Count());
        Assert.All(all, a => Assert.Matches(Article(), a.Article));
        Assert.All(all, a => Assert.False(string.IsNullOrWhiteSpace(a.Person) || string.IsNullOrWhiteSpace(a.Job)));
        Assert.All(Text.TrimEnd().Split('\n').Skip(1), l => Assert.Matches("^[^;]+;[^;]+;[^;]+;(nomination|fin);[^;]+;https:[^;]+$", l));
    }

    [Fact]
    public void AReadingCountsOnceForTheSameArticleMeasureAndName()
    {
        var expected = Appointments.Parse("""
            numéro;article;personne;mesure;fonction
            2000-01-01;A;Hepp (André, Paul);nomination;conseiller
            2000-01-01;A;Hepp (André, Paul);nomination;président
            2000-01-01;A;Martin (Anne);fin;directrice
            2000-01-02;B;Marion Audoly;nomination;conservatrice
            2000-01-02;B;Jean Dupont;nomination;conservateur
            """);
        var measured = Appointments.Measure(expected,
            [("A", "André HEPP", false), ("A", "Anne MARTIN", false), ("B", "Marion Audoly", false), ("C", "Jean Dupont", false), ("B", "Dupont", false)]);
        // Une seule lecture d'André Hepp pour deux fonctions ; Anne Martin lue avec la mauvaise mesure ; Jean Dupont dans un autre acte ou sans prénom.
        Assert.Equal((5, 2, 0.4), (measured.Expected, measured.Found, measured.Recall));
        Assert.Equal([("2000-01-01", 0.333), ("2000-01-02", 0.5)], measured.ByIssue.Select(i => (i.Key, i.Value)));
    }

    [GeneratedRegex("^JORFARTI[0-9]{12}$")]
    private static partial Regex Article();
}
