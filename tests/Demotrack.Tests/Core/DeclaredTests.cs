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
        Assert.Empty(shown.Single(e => e.Id == official.Id).Overruled);
        Assert.Equal(overruled ? act : null, shown.Single(e => e.Id == declared.Id).Overruled.SingleOrDefault()?.Act.On.ToString("yyyy-MM-dd"));
        Assert.Equal(overruled ? official.Id : declared.Id, shown[0].Id);
    }

    [Fact]
    public void AnActIsNeverOverruled()
    {
        var acts = new[] { Episode("directrice", "2018-01-01", "day", null, "jorf"), Episode("directrice", "2018-06-01", "day", null, "jorf") };
        Assert.Equal(acts, Declared.Settle(acts));
    }

    [Theory]
    // Le début déclaré, au mois près, puis la signature d'une nomination sans date d'effet.
    [InlineData("2018-03-01", "2019-01-10", true)]
    [InlineData("2018-03-01", "2018-04-20", false)]
    // Signé bien avant : la prise de fonctions a pu attendre.
    [InlineData("2018-03-01", "2017-10-10", false)]
    public void AnActWithoutEffectiveDatePrevailsByItsSignature(string start, string signed, bool overruled)
    {
        var undated = Proof("jorf", "fonction") with { StartSigned = DateOnly.Parse(signed) };

        // L'acte et le parcours attestent la même fonction : la date déclarée quitte la période, et reste dite.
        var joined = Episode("chef de cabinet", start, "month", null, "bercy-biographies");
        joined = joined with { Situations = [Declared.Situation], Proofs = [.. joined.Proofs, undated] };
        var shown = Assert.Single(Declared.Settle([joined]));
        Assert.Equal(overruled ? null : joined.Start, shown.Start);
        Assert.Equal(overruled ? [] : [Declared.Situation], shown.Situations);
        Assert.Equal(overruled ? [new("début", new(null, DateOnly.Parse(signed), "day"), true, joined.Start)] : [], shown.Overruled);

        // Deux fonctions distinctes : l'acte passe devant.
        var declared = Episode("chef de cabinet", start, "month", null, "bercy-biographies");
        var official = Episode("chef de cabinet", start, "month", null, "jorf") with { Start = null, Proofs = [undated] };
        var both = Declared.Settle([declared, official]);
        Assert.Equal(overruled ? [official.Id, declared.Id] : [declared.Id, official.Id], both.Select(e => e.Id));
        Assert.Equal(overruled, both.Single(e => e.Id == declared.Id).Overruled is [{ Signed: true, Declared: null }]);
    }

    [Theory]
    // La fin déclarée, au mois près, puis celle de l'acte.
    [InlineData("2021-12-01", "2020-06-30", false, true)]
    [InlineData("2020-06-01", "2020-06-30", false, false)]
    // Une fin de fonctions sans date d'effet : sa signature, à un mois près.
    [InlineData("2021-12-01", "2020-06-30", true, true)]
    [InlineData("2020-06-01", "2020-07-20", true, false)]
    public void AnOfficialEndPrevailsOverADeclaredOne(string end, string act, bool signed, bool overruled)
    {
        var declared = Episode("chef de cabinet", "2018-03-01", "month", end, "bercy-biographies", "début", "fin");
        var official = Episode("chef de cabinet", "2018-03-01", "day", act, "jorf", "début", "fin");
        if (signed)
            official = official with { End = null, Proofs = [.. official.Proofs.Select(p => p with { EndSigned = DateOnly.Parse(act) })] };
        else
            official = official with { End = official.End! with { Precision = "day" } };
        var shown = Declared.Settle([declared, official]);
        Assert.Equal(overruled ? [official.Id, declared.Id] : [declared.Id, official.Id], shown.Select(e => e.Id));
        Assert.Equal(overruled ? [new("fin", new(null, DateOnly.Parse(act), "day"), signed, null)] : [], shown.Single(e => e.Id == declared.Id).Overruled);

        // Un autre acte reprend la même fonction ensuite : le parcours réunit les deux passages.
        var next = Episode("chef de cabinet", "2020-08-01", "day", null, "jorf");
        Assert.DoesNotContain(Declared.Settle([declared, official, next]).SelectMany(e => e.Overruled), o => o.Side == Declared.Ending);
    }

    private static EpisodeShown Episode(string title, string start, string precision, string? end, string source, params string[] dated) =>
        new(Guid.NewGuid(), "fonction", title, new(Guid.Empty, "Alix Fictive"), null, null, new(null, DateOnly.Parse(start), precision),
            end is null ? null : new(null, DateOnly.Parse(end), "month"), "fin inconnue", default, default, "établi",
            // Une audition montre la fonction, sans la dater.
            [Proof(source, ["fonction", .. dated is [] ? ["début"] : dated]), Proof("assemblee-reunions", "fonction")]);

    private static ProofShown Proof(string source, params string[] proves) => new(Guid.NewGuid(), source, "", true, "", null, default, "", "", proves, "établi");
}
