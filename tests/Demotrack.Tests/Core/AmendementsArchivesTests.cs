using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class AmendementsArchivesTests
{
    private static readonly Row[] Rows = [.. new AmendementsArchives().Read(new MemoryStream(Extrait.Bytes("amendements-archives.csv")), new("14", "https://exemple.test", new(2026, 12, 28)))];
    private static Activity Amendment(string number) => Rows.OfType<Activity>().Single(a => a.Title == $"Amendement n° {number}");
    private static Participation[] Signers(string number) => [.. Rows.OfType<Participation>().Where(p => p.Activity.Key == Amendment(number).Key)];

    [Fact]
    public void AnAmendmentNamesItsAuthorItsBillAndItsOutcome()
    {
        var amendment = Amendment("CD48");
        Assert.Equal(("Adopté", new DateOnly(2017, 9, 22), "PRJLANR5L15B0155"), (amendment.Status, amendment.Starts?.Value, amendment.Details[AmendementsAssemblee.BillKey]));
        var author = Assert.Single(Signers("CD48"));
        Assert.Equal((AmendementsAssemblee.Author, new Identifier("assemblee", "PA720892")), (author.Role, Assert.Single(author.Person!.Identifiers)));
    }

    // Les noms de colonnes changent le 4 janvier 2027, d'après https://eutyn.fr/donnees-ouvertes/correspondance.
    [Fact]
    public void BothFormsOfTheFileGiveTheSameAmendments()
    {
        var former = System.Text.Encoding.UTF8.GetString(Extrait.Bytes("amendements-archives.csv"));
        var header = former[..former.IndexOf('\n', StringComparison.Ordinal)];
        const string Next = "id_eutyn,id_amendement,legislature,numero_amendement,numero_amendement_fin,numero_rectification,depose_par_gouvernement,id_depute_premier_signataire,type_auteur,id_groupe_auteur,id_gouvernement_auteur,signataires,id_texte_legislatif,id_examen,organe_examen,etape_examen,type_division,titre_division,division_rattachement,designation_article,position_division,article_additionnel,code_etat,libelle_etat,code_sous_etat,libelle_sous_etat,sort_amendement,soumis_article_40,id_discussion_commune,rang_discussion_commune,id_discussion_identique,rang_discussion_identique,id_seance,code_juridique_modifie,division_code_juridique,mission_budgetaire,id_mission_budgetaire,code_mission_minefi,etat_legislatif_annexe,type_loi_finances,solde_autorisations_engagement,solde_credits_paiement,date_depot,date_publication,date_sort,id_amendement_parent,id_amendement_remplacement";
        // La colonne « status » disparaît des nouveaux fichiers. Ici elle reste, sans être lue.
        var status = header.Split(',').ToList().IndexOf("status");
        var names = Next.Split(',').ToList();
        names.Insert(status, "status");
        Assert.Equal(header.Trim().Split(',').Length, names.Count);
        var renamed = string.Join(',', names) + former[header.Length..];
        Row[] rows = [.. new AmendementsArchives().Read(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(renamed)), new("14", "https://exemple.test", new(2026, 12, 28)))];
        Assert.Equal(Rows.OfType<Activity>().Select(Told), rows.OfType<Activity>().Select(Told));
        Assert.Equal(Rows.OfType<Participation>().Select(p => p.Key), rows.OfType<Participation>().Select(p => p.Key));

        static string Told(Activity a) => $"{a.Key} {a.Title} {a.Starts} {a.Status} {string.Join(' ', a.Details)}";
    }

    // Les cosignataires n'ont qu'un nom de famille : ils ne sont pas devinés.
    [Fact]
    public void OnlyTheAuthorIsLinked() => Assert.Single(Signers("10"));

    [Fact]
    public void AnAmendmentOfTheGovernmentIsNobodys() => Assert.Empty(Signers("AC93"));

    // Adresses vérifiées sur le site de l'Assemblée le 28 décembre 2026.
    [Theory]
    [InlineData("AC93", "https://www.assemblee-nationale.fr/14/amendements/1114/CION-CEDU/AC93.asp")]
    [InlineData("CD48", "https://www.assemblee-nationale.fr/dyn/15/amendements/0155/CION-DVP/CD48")]
    [InlineData("II-CF2509", "https://www.assemblee-nationale.fr/dyn/16/amendements/1680C/CION_FIN/CF2509")]
    // L'adresse d'une commission spéciale de la XIVe législature n'est pas connue.
    [InlineData("10", null)]
    public void TheOfficialPageIsGivenWhenItIsKnown(string number, string? page) => Assert.Equal(page, Amendment(number).Details.GetValueOrDefault("page"));
}
