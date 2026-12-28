using System.IO.Compression;
using System.Text;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class InterventionsTests
{
    private static readonly string Long = string.Concat(Enumerable.Repeat("un argument de plus ", 30)).Trim();

    [Fact]
    public void ADeputySpeaksOnceByTopicWithTheirLongestSpeech()
    {
        var rows = ReadAssembly($"""
            <point id_syceron="10" nivpoint="1"><texte>Simplification</texte>
              <point id_syceron="11" nivpoint="2"><texte>Discussion générale</texte>
                {Turn("1", "100", "PA1", "Mme la présidente", Long)}
                {Turn("1", "101", "PA2", "M. Paul Fictif (GRP)", "Très bien !")}
                {Turn("1", "102", "PA2", "M. Paul Fictif (GRP)", Long, "rapporteur")}
                {Turn("1", "103", "PA3", "Mme Anne Essai", "Non !")}
                {Turn("1", "104", "PA4", "Plusieurs députés", Long)}
              </point>
            </point>
            """);
        var speech = Assert.Single(rows.OfType<Activity>());
        Assert.Equal(("Simplification de la vie économique", "Discussion générale", "2", "2026-12-14"), (speech.Title, speech.Details["partie"], speech.Details["prises_de_parole"], speech.Starts!.Raw));
        Assert.Equal("https://www.assemblee-nationale.fr/dyn/17/comptes-rendus/seance/CRSAN1#102", speech.Details["page"]);
        Assert.StartsWith("un argument de plus", speech.Excerpt);
        Assert.True(speech.Excerpt.Length <= 402);
        var person = Assert.Single(rows.OfType<PersonMention>());
        Assert.Equal(("Paul", "Fictif", "M.", new Identifier("assemblee", "PA2")), (person.GivenNames, person.FamilyName, person.Civility, person.Identifiers.Single()));
        Assert.Equal((Speeches.Speaker, "rapporteur"), (rows.OfType<Participation>().Single().Role, rows.OfType<Participation>().Single().Value));
    }

    // La qualité d'un orateur est parfois écrite dans une seconde entrée. Deux vrais orateurs restent sans réponse.
    [Theory]
    [InlineData("PA2", "suppléante de la rapporteure", 1)]
    [InlineData("PA3", "", 0)]
    [InlineData("PA2", "M. Paul Fictif", 0)]
    public void ASecondEntryOfTheSameSpeakerDoesNotHideTheSpeech(string id, string name, int read)
    {
        var turn = Turn("1", "101", "PA2", "Mme Anne Essai", Long).Replace("</orateurs>", $"<orateur><nom>{name}</nom><id>{id[2..]}</id></orateur></orateurs>").Replace("</nom><qualite>", "</nom><id>2</id><qualite>");
        Assert.Equal(read, ReadAssembly($"""<point id_syceron="10"><texte>Simplification</texte>{turn}</point>""").OfType<Activity>().Count());
    }

    [Fact]
    public void AMinisterAnswersEachQuestionOnItsOwnSubject()
    {
        var rows = ReadAssembly($"""
            <point id_syceron="20"><texte>Questions au Gouvernement</texte>
              <point id_syceron="21"><texte>Prix du lait</texte>{Turn("2", "201", "PA5", "Mme Anne Essai", Long, "ministre")}</point>
              <point id_syceron="22"><texte>Fermeture d'une école</texte>{Turn("2", "202", "PA5", "Mme Anne Essai", Long, "ministre")}</point>
            </point>
            """);
        Assert.Equal(["Prix du lait", "Fermeture d'une école"], rows.OfType<Activity>().Select(a => a.Title));
        Assert.Single(rows.OfType<PersonMention>());
    }

    [Fact]
    public void ASenatorIsReadWithTheAnchorOfTheOfficialPage()
    {
        var sitting = $"""
            <cri:titreS1 parid="par_2" libelle="Droits voisins"><p>Droits voisins</p></cri:titreS1><cri:titreS2 parid="par_3"><p>Discussion générale</p></cri:titreS2>
            <cri:intervenant id="int_1" parid="par_4" mat="86034E" nom="Paul FICTIF" civ="M." qua="président de séance"><p>{Long}</p></cri:intervenant>
            <cri:titreS1 parid="par_9" libelle="PRÉSIDENCE DE M. Paul Fictif"></cri:titreS1>
            <cri:intervenant id="int_2" parid="par_10" mat="19593H" nom="Anne d&#8217;ESSAI" civ="Mme" qua=""><p><span class="orateur_nom">Mme Anne d'Essai.</span> {Long} <span class="info_entre_parentheses">(Applaudissements.)</span></p></cri:intervenant>
            """;
        var rows = new InterventionsSenat().Read(new MemoryStream(Encoding.Latin1.GetBytes(sitting)), new("20261216", "", new(2026, 12, 16))).ToArray();
        var speech = Assert.Single(rows.OfType<Activity>());
        Assert.Equal(("Droits voisins", "Discussion générale", "https://www.senat.fr/seances/s202612/s20261216/s20261216_mono.html#int10"), (speech.Title, speech.Details["partie"], speech.Details["page"]));
        Assert.StartsWith("un argument de plus", speech.Excerpt);
        Assert.DoesNotContain("Applaudissements", speech.Excerpt);
        Assert.Equal(new Identifier("senat", "19593H"), rows.OfType<PersonMention>().Single().Identifiers.Single());
    }

    [Fact]
    public void AMinisterAnswersEachQuestionOfTheSenateOnItsOwnSubject()
    {
        string Answer(string paragraph) => $"""<cri:intervenant parid="{paragraph}" mat="19265T" nom="Anne ESSAI" civ="Mme" qua="ministre"><p>{Long}</p></cri:intervenant>""";
        var sitting = $"""
            <cri:titreS1 parid="par_2" libelle="Questions orales"></cri:titreS1>
            <cri:titreS2 parid="par_3"><p>prix du lait</p></cri:titreS2>{Answer("par_4")}<cri:titreS2 parid="par_5"><p>fermeture d'une école</p></cri:titreS2>{Answer("par_6")}
            """;
        var rows = new InterventionsSenat().Read(new MemoryStream(Encoding.Latin1.GetBytes(sitting)), new("20261216", "", new(2026, 12, 16))).ToArray();
        Assert.Equal(["prix du lait", "fermeture d'une école"], rows.OfType<Activity>().Select(a => a.Title));
        Assert.All(rows.OfType<Activity>(), a => Assert.Equal("Questions orales", a.Details["partie"]));
    }

    // Les comptes rendus anciens sont en UTF-8. Leur libellé manque, ou n'est qu'un code sans accents.
    [Theory]
    [InlineData("")]
    [InlineData("""libelle="debat_general" """)]
    public void AnOldSittingKeepsItsAccents(string label)
    {
        var sitting = $"""
            <cri:titreS1 parid="par_2" {label}><p>DÉbat gÉnÉral</p></cri:titreS1>
            <cri:titreS1 parid="par_3" {label.Replace("debat_general", "presidence_de_m._paul_fictif")}><p>PRÉSIDENCE DE M. Paul Fictif</p></cri:titreS1>
            <cri:intervenant parid="par_4" mat="19593H" nom="Zoé ESSAI" civ="Mme" qua=""><p>{Long}</p></cri:intervenant>
            """;
        foreach (var encoding in new[] { Encoding.UTF8, Encoding.Latin1 })
        {
            var rows = new InterventionsSenat().Read(new MemoryStream(encoding.GetBytes(sitting)), new("20041116", "", new(2004, 11, 16))).ToArray();
            Assert.Equal(("débat général", "Zoé"), (Assert.Single(rows.OfType<Activity>()).Title, Assert.Single(rows.OfType<PersonMention>()).GivenNames));
        }
    }

    // L'archive du Sénat fait 550 Mo : une séance en est tirée sans la télécharger en entier.
    [Fact]
    public async Task ASittingIsTakenOutOfTheArchive()
    {
        var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, text) in new[] { ("index.html", "liste"), ("cri/d20040304.xml", "trop ancien"), ("cri/d20261216.xml", Long), ("cri/d20180102.xml", "séance de 2018") })
            {
                await using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                await writer.WriteAsync(text);
            }
        var web = new FakeWeb();
        web.Files["https://data.senat.fr/data/debats/cri.zip"] = archive.ToArray();
        var (client, source) = (new HttpClient(web), new InterventionsSenat());
        var files = await source.ListAsync(client, default);
        Assert.Equal(["20180102", "20261216"], files.Select(f => f.ExternalId));
        using var reader = new StreamReader(await source.OpenAsync(client, files[1], default));
        Assert.Equal(Long, await reader.ReadToEndAsync());
    }

    private static string Turn(string topic, string anchor, string actor, string name, string text, string? quality = null) => $"""
        <paragraphe valeur_ptsodj="{topic}" id_acteur="{actor}" id_syceron="{anchor}"><orateurs><orateur><nom>{name}</nom><qualite>{quality}</qualite></orateur></orateurs><texte>{text}</texte></paragraphe>
        """;

    private static Row[] ReadAssembly(string points)
    {
        var file = new MemoryStream();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry("CRSAN1.xml").Open()))
            writer.Write($"""
                <compteRendu xmlns="http://schemas.assemblee-nationale.fr/referentiel"><uid>CRSAN1</uid>
                <metadonnees><dateSeance>20261214160000000</dateSeance><sommaire>
                <sommaire1 valeur_pts_odj="1"><titreStruct><intitule>Simplification de la vie économique</intitule></titreStruct></sommaire1>
                <sommaire1 valeur_pts_odj="2"><titreStruct><intitule>Questions au Gouvernement</intitule></titreStruct></sommaire1>
                </sommaire></metadonnees><contenu>{points}</contenu></compteRendu>
                """);
        file.Position = 0;
        return [.. new InterventionsAssemblee().Read(file, new("17", "", new(2026, 12, 27)))];
    }
}
