using System.Text;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

// Extrait réel : les mesures individuelles du Conseil des ministres du 17 décembre 2026.
public sealed class ConseilDesMinistresTests
{
    private static readonly string Report = File.ReadAllText(Path.Combine(SchemaTests.Root(), "backend/Exemple/www.elysee.fr/emmanuel-macron/2026/12/17/compte-rendu-du-conseil-des-ministres-du-17-decembre-2026"));

    [Fact]
    public void EachMeasureGivesAPersonAnOfficeAndADate()
    {
        var claims = Read(Report).OfType<Claim>().ToArray();
        Assert.Equal(["TIRELOQUE", "DEFER", "BAROUH", "GUILLUY", "GIRARDOT", "JOURNÈS", "CHAMBON"], claims.Select(c => c.Person!.FamilyName));
        var (first, engineer, last) = (claims[0], claims[2], claims[^1]);
        Assert.Equal(("directeur des services actifs de la police nationale, directeur général adjoint de la police nationale", new DateOnly(2026, 12, 21)), (first.Title, first.Starts!.Value));
        Assert.Equal(("M.", "Philippe", "directeur des services actifs de la police nationale, directeur national de la sécurité publique"),
            (first.Person!.Civility, first.Person.GivenNames, first.Person.Attributes["qualité"]));
        // Un titre écrit avant le nom ne fait pas partie du nom.
        Assert.Equal(("Alexandre", "directeur de l’immobilier et de l’infrastructure de défense", null), (engineer.Person!.GivenNames, engineer.Title, engineer.Starts));
        Assert.Equal(("Mme", "Gwenola", "nomination", "oui", "2026-12-17"), (last.Person!.Civility, last.Person.GivenNames, last.Attributes["mesure"], last.Attributes[ConseilDesMinistres.Announced], last.Attributes["signé_le"]));
        Assert.All(claims, c => Assert.Null(c.Org));
    }

    [Theory]
    [InlineData("- Il est mis fin aux fonctions de préfet de la région Guyane, préfet de la Guyane, exercées par M. Antoine POUSSIER ;", "Antoine", "POUSSIER", "préfet de la région Guyane, préfet de la Guyane", true)]
    [InlineData("M. le général de corps d’armée FrançoisXavier MABIN est nommé gouverneur militaire de Paris, à compter du 1er octobre 2026 ;", "François-Xavier", "MABIN", "gouverneur militaire de Paris", false)]
    [InlineData("Mme MarieChristine LE GAL, inspectrice générale de santé publique vétérinaire, est nommée directrice générale de l’alimentation.", "Marie-Christine", "LE GAL", "directrice générale de l’alimentation", false)]
    [InlineData("- M. le général de corps d’armée Jacques LANGLADE de MONTGROS est nommé chef d'état-major de l’armée de terre à compter du 26 juillet 2026 et est élevé aux rang et appellation de général d’armée ;", "Jacques", "LANGLADE de MONTGROS", "chef d'état-major de l’armée de terre", false)]
    [InlineData("- M. Michel CADOT, préfet, est maintenu dans l’emploi de délégué interministériel aux jeux Olympiques et Paralympiques 2024, jusqu’au 31 décembre 2024 ;", "Michel", "CADOT", "délégué interministériel aux jeux Olympiques et Paralympiques 2024", false)]
    public void MeasuresAreWrittenInSeveralWays(string line, string given, string family, string office, bool ends)
    {
        var claim = Assert.Single(Read($"<h1>Compte rendu du Conseil des ministres du 17 décembre 2026.</h1><p>{line}</p><div>{line}</div>").OfType<Claim>());
        Assert.Equal((given, family, office, ends ? "fin de fonctions" : "nomination"), (claim.Person!.GivenNames, claim.Person.FamilyName, claim.Title, claim.Attributes["mesure"]));
    }

    [Fact]
    public void AnUnclearMeasureIsRejectedAndAChangedPageIsRefused()
    {
        Assert.IsType<Rejection>(Assert.Single(Read("<h1>Compte rendu du Conseil des ministres du 17 décembre 2026.</h1><p>M. Pascal MAILHOS, coordonnateur national, est maintenu dans ses fonctions jusqu’au 13 mai 2027 ;</p>")));
        Assert.Throws<InvalidDataException>(() => Read("<h1>Actualités</h1>"));
    }

    private static Row[] Read(string page) => [.. new ConseilDesMinistres().Read(new MemoryStream(Encoding.UTF8.GetBytes(page)), new Edition("2026-12-17", "https://exemple.test", new(2026, 12, 17)))];
}
