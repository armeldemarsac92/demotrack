using System.Text;
using Demotrack.Core.Build;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class ConseillersRegionauxTests
{
    private static Row[] Read(string file, string edition) => ReadText(Encoding.UTF8.GetString(Extrait.Bytes(file)), edition);
    private static Row[] ReadText(string text, string edition) => [.. new ConseillersRegionaux().Read(new MemoryStream(Encoding.UTF8.GetBytes(text)), new(edition, "https://exemple.test", new(2026, 11, 20)))];
    private static readonly Row[] Register = Read("conseillers-rne.csv", "rne");
    private static readonly Row[] Region = Read("conseillers-idf.json", "ile-de-france");

    [Fact]
    public void ACouncillorHasAMandateAndAnExecutiveOffice()
    {
        var president = Register.OfType<Claim>().Where(c => c.Person!.FamilyName == "PÉCRESSE").ToArray();
        Assert.Equal([("mandat", "Conseiller régional", "2021-07-02"), ("fonction exécutive", "Président du conseil régional", "2021-07-02")], president.Select(c => (c.Kind, c.Title!, c.Starts!.Raw)));
        Assert.Equal([new Identifier("insee:REG", "11")], president[0].Org!.Identifiers);
        Assert.Contains(Register.OfType<OrgMention>(), o => o.Label == "Conseil régional Pays de la Loire");
    }

    // La date de naissance sert au calcul : ni l'extrait, ni la clé, ni le repère ne la montrent.
    [Fact]
    public void TheBirthDateIsKeptOutOfEverythingShown()
    {
        var lines = Encoding.UTF8.GetString(Extrait.Bytes("conseillers-rne.csv")).Split('\n');
        var cells = lines[1].Split(';');
        cells[Array.IndexOf(lines[0].Split(';'), "Date de naissance")] = "1901-02-03";
        var rows = ReadText($"{lines[0]}\n{string.Join(';', cells)}\n{string.Join(';', cells)}\n", "rne");
        // Deux homonymes de la même région restent deux mentions.
        Assert.Equal(["1901-02-03", "1901-02-03"], rows.OfType<PersonMention>().DistinctBy(p => p.Key).Select(p => p.Birth));
        Assert.DoesNotContain(rows, r => $"{r.Key} {r.Locator} {r.Excerpt}".Contains("1901", StringComparison.Ordinal));
        Assert.DoesNotContain(rows.OfType<Claim>(), c => c.AttributesJson.Contains("1901", StringComparison.Ordinal));
    }

    // Le même conseil porte le même numéro de région dans les deux listes : c'est ce qui réunit leurs élus.
    [Fact]
    public void BothListsNameTheSameCouncil() => Assert.Equal(Assert.Single(Region.OfType<OrgMention>()).Identifiers,
        Register.OfType<OrgMention>().Single(o => o.Key == "region:11").Identifiers);

    [Fact]
    public void AMissingColumnIsRefused() => Assert.Throws<InvalidDataException>(() => ReadText("Nom de l'élu;Prénom de l'élu\nEXEMPLE;Alix\n", "rne"));
}
