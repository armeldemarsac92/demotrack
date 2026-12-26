using System.IO.Compression;
using System.Text;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class SenatTests
{
    private static readonly Row[] Rows = [.. new Senat().Read(Extrait.Zip("export_sens.sql"), new("export_sens", "https://exemple.test", new(2026, 12, 24)))];

    [Fact]
    public void TheChamberCarriesItsDirectoryNumber() =>
        Assert.Equal([Dila.Senate], Rows.OfType<Claim>().First(c => c.Kind == "mandat" && c.Org!.Key == "senat").Org!.Identifiers);

    [Fact]
    public void ASenatorWhoBecameMinisterKeepsOneNumberAndBothOffices()
    {
        var senator = Assert.Single(Rows.OfType<PersonMention>());
        Assert.Equal([new("senat", "04008A"), new("hatvp:page", "daubresse-marc-philippe")], senator.Identifiers);
        Assert.Equal("https://www.senat.fr/senateur/daubresse_marc_philippe04008a.html", senator.Attributes["page"]);
        var claims = Rows.OfType<Claim>().ToArray();
        Assert.All(claims.Where(c => c.Key.StartsWith("04008A", StringComparison.Ordinal)), c => Assert.Equal(senator, c.Person));
        Assert.Contains(claims, c => c.Kind == "mandat" && c.Org!.Label == "Sénat" && c.Attributes["circonscription"] == "Nord" && c.Ends is null);
        Assert.Contains(claims, c => c.Kind == "fonction gouvernementale" && c.Title == "Ministre de la jeunesse et des solidarités actives"
            && c.Starts == new SourceDate("2010-03-22", new(2010, 3, 22), "day"));
        Assert.Contains(claims, c => c.Kind == "mandat" && c.Org!.Label == "Assemblée nationale");
    }

    // L'export n'a pas toujours les libellés des causes : sans eux, le mandat se lit quand même.
    [Fact]
    public void AMandateSaysWhyItStartsAndEnds()
    {
        Assert.Contains(Rows.OfType<Claim>(), c => c.Excerpt.EndsWith("Sénateur, Sénat, Nord, depuis 2017-10-02 (election), jusqu'à 2023-10-01 (fin de mandat)", StringComparison.Ordinal));
        var text = Encoding.UTF8.GetString(Extrait.Bytes("export_sens.sql"));
        var replaced = Read(text[..text.IndexOf("COPY etadebman", StringComparison.Ordinal)].Replace("ANCIEN\t\\N\tNouveau\t\\N", "ANCIEN\t\\N\tNouveau\tEn remplacement de M. Fictif, démissionnaire", StringComparison.Ordinal));
        Assert.Contains(replaced.OfType<Claim>(), c => c.Excerpt.EndsWith("depuis 2017-10-02 (en remplacement de M. Fictif, démissionnaire), jusqu'à 2023-10-01", StringComparison.Ordinal));

        static Row[] Read(string sql)
        {
            var file = new MemoryStream();
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create, true))
            using (var writer = new StreamWriter(zip.CreateEntry("export_sens.sql").Open()))
                writer.Write(sql);
            file.Position = 0;
            return [.. new Senat().Read(file, new("export_sens", "https://exemple.test", new(2026, 12, 24)))];
        }
    }

    [Fact]
    public void ABirthDateIsOnlyKeptForMatching()
    {
        Assert.Equal("1900-01-01", Assert.Single(Rows.OfType<PersonMention>()).Birth);
        Assert.All(Rows, r => Assert.DoesNotContain("1900-01-01", r.Excerpt + r.Key + r.Locator));
    }

    [Fact]
    public void EveryLocatorOpensItsLineInTheSourceFile()
    {
        var lines = Encoding.UTF8.GetString(Extrait.Bytes("export_sens.sql")).Split('\n');
        foreach (var claim in Rows.OfType<Claim>())
            Assert.Contains(claim.Key.Split(':')[^1], lines[int.Parse(claim.Locator.Split("#L")[1]) - 1].Split('\t'));
    }
}
