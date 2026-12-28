using Demotrack.Core.Api;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class DeclaredTests
{
    [Theory]
    // Le parcours publié, sa précision et sa fin, puis l'acte et ce que la fiche en dit.
    [InlineData("chef du service des ressources humaines", "2018-01-01", "month", null, "2019-01-12", true)]
    [InlineData("Président de la République", "2007-05-06", "day", null, "2007-05-16", true)]
    // Une année ou un mois où tombe l'acte ne le contredit pas.
    [InlineData("chef du service des ressources humaines", "2019-01-01", "year", null, "2019-01-12", false)]
    [InlineData("chef du service des ressources humaines", "2019-01-01", "month", null, "2019-01-12", false)]
    // Finie avant l'acte, ou bien plus tôt : un passage précédent au même poste.
    [InlineData("chef du service des ressources humaines", "2017-06-01", "month", "2018-06-01", "2019-01-12", false)]
    [InlineData("chef du service des ressources humaines", "2010-01-01", "year", null, "2019-01-12", false)]
    // Une autre fonction.
    [InlineData("conseiller technique", "2018-01-01", "month", null, "2019-01-12", false)]
    public void AnOfficialActPrevailsOverADeclaredDate(string title, string start, string precision, string? end, string act, bool overruled)
    {
        var official = Episode(title.StartsWith("Président", StringComparison.Ordinal) ? "président de la République française" : "Chef du service des ressources humaines", act, "day", null, "jorf");
        var declared = Episode(title, start, precision, end, "bercy-biographies");
        var shown = Declared.Settle([declared, official]);

        // Les deux restent visibles. L'acte passe devant.
        Assert.Equal(2, shown.Length);
        Assert.Null(shown.Single(e => e.Id == official.Id).Overruled);
        Assert.Equal(overruled ? act : null, shown.Single(e => e.Id == declared.Id).Overruled?.On.ToString("yyyy-MM-dd"));
        Assert.Equal(overruled ? official.Id : declared.Id, shown[0].Id);
    }

    [Fact]
    public void AnActIsNeverOverruled()
    {
        var acts = new[] { Episode("directrice", "2018-01-01", "day", null, "jorf"), Episode("directrice", "2018-06-01", "day", null, "jorf") };
        Assert.Equal(acts, Declared.Settle(acts));
    }

    private static EpisodeShown Episode(string title, string start, string precision, string? end, string source) =>
        new(Guid.NewGuid(), "fonction", title, new(Guid.Empty, "Alix Fictive"), null, null, new(null, DateOnly.Parse(start), precision),
            end is null ? null : new(null, DateOnly.Parse(end), "month"), "fin inconnue", default, default, "établi",
            // Une audition montre la fonction, sans la dater.
            [Proof(source, "fonction", "début"), Proof("assemblee-reunions", "fonction")]);

    private static ProofShown Proof(string source, params string[] proves) => new(Guid.NewGuid(), source, "", true, "", null, default, "", "", proves, "établi");
}
