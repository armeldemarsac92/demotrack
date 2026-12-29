using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class OperateursTests
{
    private static Row[] Read(string file, string extract)
    {
        using var content = new MemoryStream(Extrait.Bytes(extract));
        return [.. new Operateurs().Read(content, new(file, "https://exemple.test", new(2026, 1, 13)))];
    }

    [Fact]
    public void EachOperatorIsLinkedToItsProgramme()
    {
        var rows = Read("liste-2026", "operateurs-2026.csv");
        var links = rows.OfType<Claim>().Where(c => c.OtherOrg!.Kind == Operateurs.Kind).ToDictionary(c => c.Org!.Label, c => c.OtherOrg!.Label);
        Assert.Equal("Programme 172 – Recherches scientifiques et technologiques pluridisciplinaires", links["Centre national de la recherche scientifique (CNRS)"]);
        Assert.Equal("Programme 150 – Formations supérieures et recherche universitaire", links["UNIVERSITE DU HAVRE"]);
        Assert.Contains("Météo-France", links.Keys);
        Assert.Equal("catégorie sans opérateur", Assert.Single(rows.OfType<Rejection>()).Reason);
        var university = rows.OfType<OrgMention>().Single(o => o.Label == "UNIVERSITE DU HAVRE");
        Assert.Equal(("EPSCP", "Universités et assimilés"), (university.Attributes["statut"], university.Attributes["categorie"]));
    }

    [Fact]
    public void EachProgrammeIsLinkedToItsMinistryAndAnOperatorToItsSiren()
    {
        var rows = Read("budgets-2027", "operateurs-budgets.json").Concat(Read("subventions-2027", "operateurs-subventions.json")).ToArray();
        Assert.Contains(rows.OfType<Claim>(), c => c.Org!.Label.StartsWith("Programme 172", StringComparison.Ordinal) && c.OtherOrg!.Label == "Ministère Enseignement supérieur, recherche et espace");
        var agency = rows.OfType<OrgMention>().Single(o => o.Label.EndsWith("(ADEME)", StringComparison.Ordinal));
        Assert.Equal([new("siren", "385290309")], agency.Identifiers);
        Assert.Contains(rows.OfType<Claim>(), c => c.Org!.Label == "Universités et assimilés" && c.OtherOrg!.Label == "Ministère Enseignement supérieur, recherche et espace");
        // Une catégorie n'a pas de SIREN.
        Assert.Single(rows.OfType<OrgMention>(), o => o.Identifiers.Any(i => i.Authority == "siren"));
    }

    // SIRENE donne le même nom aux 26 Crous : seule la commune du siège les distingue. Un nom isolé reste entier.
    [Fact]
    public void ANameRepeatedInSeveralTownsKeepsItsTownAside()
    {
        string Line(string name) => $"Réseau;{name};EPA;\"Mission\n231 – Vie étudiante\"\n";
        var text = "Opérateur;Membre;Statut;Programme\n" + Line("CENTRE REGIONAL OEUVRES - LYON") + Line("CENTRE REGIONAL OEUVRES - NANCY - METZ") + Line("CENTRE REGIONAL OEUVRES - CLERMONT FERRAND")
            + Line("INSTITUT D'ETUDES - BORDEAUX") + Line("UNIVERSITE DE L'ESSAI - établissement exéprimental");
        using var content = new MemoryStream(System.Text.CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetBytes(text));
        var names = new Operateurs().Read(content, new("liste-2026", "https://exemple.test", new(2026, 1, 13))).OfType<OrgMention>().Where(o => o.Attributes.ContainsKey("statut")).Select(o => o.Label);
        Assert.Equal(["CENTRE REGIONAL OEUVRES (Lyon)", "CENTRE REGIONAL OEUVRES (Nancy - Metz)", "CENTRE REGIONAL OEUVRES (Clermont Ferrand)", "INSTITUT D'ETUDES - BORDEAUX", "UNIVERSITE DE L'ESSAI"], names);
    }
}
