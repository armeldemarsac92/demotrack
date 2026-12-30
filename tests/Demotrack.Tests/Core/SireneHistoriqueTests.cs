using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

// Extraits des fichiers Parquet de l'Insee du 1er décembre 2026.
public sealed class SireneHistoriqueTests
{
    private const string CreditDuNord = "456504851", SocieteGenerale = "552120222";

    [Theory]
    [InlineData("380129866", "FRANCE TELECOM", "2013-06-30")]
    [InlineData("542107651", "GDF SUEZ", "2015-08-03")]
    [InlineData("542107651", "GAZ DE FRANCE", "2008-07-21")]
    [InlineData("441133808", "DCNS", "2017-09-13")]
    [InlineData("444608442", "ELECTRICITE RESEAU DISTRIBUTION FRANCE", "2016-05-31")]
    [InlineData("542051180", "TOTAL SE", "2021-05-27")]
    [InlineData("130005481", "POLE EMPLOI", "2023-12-31")]
    [InlineData("552032534", "GROUPE DANONE", "2009-04-22")]
    [InlineData("343059564", "VIVENDI TELECOM INTERNATIONAL", "2007-06-30")]
    [InlineData("403210032", "VIVENDI ENVIRONNEMENT", "2002-12-31")]
    public void AFormerNameEndsOnItsDate(string siren, string name, string until) =>
        Assert.Contains(Read("noms", siren).OfType<Claim>(), c => c is { Kind: Claim.Renaming, Title: var title, Ends.Raw: var end } && title == name && end == until);

    // D'autres changements (siège, activité) découpent les périodes. Une écriture différente n'est pas un nouveau nom.
    [Fact]
    public void OnlyARealChangeOfNameCounts()
    {
        Assert.Empty(Read("noms", "572015246"));
        Assert.Single(Read("noms", "441133808").OfType<Claim>(), c => c.Title!.Replace(" ", "") == "DCNS");
    }

    [Fact]
    public void OnlyTheAskedNumbersAreRead() =>
        Assert.All(Read("noms", "380129866").OfType<Claim>(), c => Assert.Equal("380129866", c.Attributes["siren"]));

    [Fact]
    public void AClosedCompanyIsReplacedByTheOneThatTakesItsSeat()
    {
        var facts = new[] { "noms", "successions" }.SelectMany(file => Read(file, CreditDuNord, SocieteGenerale)).Cast<Claim>().Select(Fact).ToArray();
        var cards = new Dictionary<string, Guid> { [CreditDuNord] = Guid.NewGuid(), [SocieteGenerale] = Guid.NewGuid() };
        var edge = Assert.Single(Edges.Build([], [], facts, id => id, siren => cards[siren]));
        Assert.Equal(("succession", cards[SocieteGenerale], cards[CreditDuNord], new DateOnly(2023, 1, 1)), (edge.Kind, edge.From, edge.To, edge.Start));
        // Sans cessation, la vente d'établissements ne relie rien.
        Assert.Empty(Edges.Build([], [], facts.Where(f => f.Kind != Claim.Closing), id => id, siren => cards[siren]));
    }

    // Gaz de France était un établissement public ; Orange est une société depuis que le répertoire la connaît (#788).
    [Fact]
    public void AFormerSectorEndsWithTheLegalForm()
    {
        var past = Assert.Single(Read("noms", "542107651", "380129866").OfType<Claim>(), c => c.Kind == Claim.FormerSector);
        Assert.Equal(("542107651", "public", "2004-12-24"), (past.Attributes["siren"], past.Title, past.Ends?.Raw));
    }

    // L'exemple livré avec le programme garde sa propre copie des fichiers : elle suit le lecteur (#830).
    [Fact]
    public void TheShippedSampleIsStillReadable()
    {
        var folder = Path.Combine(SchemaTests.Root(), "backend", "Exemple", "static.data.gouv.fr");
        var files = Directory.GetFiles(folder, "*.parquet", SearchOption.AllDirectories);
        Assert.Equal(2, files.Length);
        foreach (var file in files)
        {
            using var content = File.OpenRead(file);
            var edition = new Edition(file.Contains("succession", StringComparison.Ordinal) ? "successions" : "noms", "", default) { Kept = new HashSet<string> { CreditDuNord, SocieteGenerale, "542107651" } };
            Assert.NotEmpty(new SireneHistorique().Read(content, edition));
        }
    }

    // L'annuaire donne à un service du ministère de la Justice le SIREN de l'Inspection.
    [Theory]
    [InlineData("Département Numérique, données et intelligence artificielle", false)]
    [InlineData("Inspection générale de la justice", true)]
    public void AServiceWithTheNumberOfAnotherHasNotItsHistory(string label, bool shared) =>
        Assert.Equal(shared, OrgNames.Shares([label], ["INSP GENERALE DES SERVICES JUDICIAIRES", "INSPECTION GENERALE DE LA JUSTICE"]));

    private static Fact Fact(Claim c) => new(c.Id("sirene-historique"), "sirene-historique", c.Key, c.Kind, null, null, null, null, c.Title,
        c.Starts?.Raw, c.Starts?.Value, c.Starts?.Precision, c.Ends?.Raw, c.Ends?.Value, c.Ends?.Precision, c.Attributes, default, default);

    private static Row[] Read(string file, params string[] kept) =>
        [.. new SireneHistorique().Read(new MemoryStream(Extrait.Bytes($"sirene-{file}.parquet")), new Edition(file, "", default) { Kept = kept.ToHashSet() })];
}
