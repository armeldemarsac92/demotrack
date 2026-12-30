using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class JorfCabinetTests
{
    private const string Title = "Arrêté du 26 octobre 2026 portant nomination au cabinet de la ministre des sports, de la jeunesse et de la vie associative";

    // La forme est celle du Journal officiel, les noms sont changés.
    [Theory]
    [InlineData(Title, "<p>Fait le 26 octobre 2026.</p><p>Marine EXEMPLE</p>", "Marine EXEMPLE", "ministre des sports, de la jeunesse et de la vie associative")]
    [InlineData("Arrêté du 19 avril 2024 portant fin de fonctions et nomination au cabinet du garde des sceaux, ministre de la justice", "Fait le 19 avril 2024 Eric Dupont-Témoin", "Eric Dupont-Témoin", "garde des sceaux, ministre de la justice")]
    [InlineData("Arrêté du 21 mai 2022 relatif à la composition du cabinet de la Première ministre", "Fait le 21 mai 2022.\nÉlise de La Fiction", "Élise de La Fiction", "Première ministre")]
    [InlineData("Arrêté du 24 juin 2009 portant nomination au cabinet du ministre", "Fait à Paris, le 24 juin 2009. Paul Test", "Paul Test", null)]
    // Signé par délégation, par plusieurs personnes, ou pour le cabinet d'un préfet : aucun ministre n'est désigné.
    [InlineData(Title, "Fait le 26 octobre 2026. Pour la ministre et par délégation : Le directeur du cabinet, Jean Exemple", null, null)]
    [InlineData("Décret du 2 mai 2025 portant nomination de la directrice de cabinet du préfet du Cher", "Fait le 2 mai 2025. Paul Test", null, null)]
    public void TheMinisterSignsTheirOwnCabinet(string title, string signature, string? name, string? office)
    {
        var minister = JorfCabinet.Signature(XElement.Parse(Version(title, signature)))?.Minister;
        Assert.Equal((name, office), (minister?.RawName, minister?.Attributes.GetValueOrDefault("qualité")));
    }

    [Fact]
    public void TheSignatureSaysTheOfficeAndItsMinistry()
    {
        var held = JorfCabinet.Signature(XElement.Parse(Version("Arrêté du 2 mai 2025 portant nomination au cabinet de la ministre de la culture", "Fait le 2 mai 2025. Marine EXEMPLE")))!.Value.Minister.Attributes;
        Assert.Equal(("ministre de la culture", "Ministère de la culture"), (held[Demotrack.Core.Build.Candidate.HeldOffice], held[Demotrack.Core.Build.Candidate.HeldAt]));
    }

    // « Cabinet du ministre » : la fiche du texte dit de quel ministère, comme celle de l'arrêté du 19 juillet 1999 (ECOP9900448A).
    [Fact]
    public void AShortTitleTakesItsMinistryFromTheRecord()
    {
        var version = Version("Arrêté du 19 juillet 1999 portant nomination au cabinet du ministre", "Fait à Paris, le 19 juillet 1999. Paul Test")
            .Replace("<META_SPEC>", "<META_SPEC><META_TEXTE_CHRONICLE><NOR>ECOP9900448A</NOR></META_TEXTE_CHRONICLE>", StringComparison.Ordinal)
            .Replace("</TITREFULL>", "</TITREFULL><MINISTERE>MINISTERE DE L'ECONOMIE, DES FINANCES ET DE L'INDUSTRIE</MINISTERE>", StringComparison.Ordinal);
        var held = JorfCabinet.Signature(XElement.Parse(version))!.Value.Minister.Attributes;
        Assert.Equal((null, "MINISTERE DE L'ECONOMIE, DES FINANCES ET DE L'INDUSTRIE", "ECO"),
            (held.GetValueOrDefault(Demotrack.Core.Build.Candidate.HeldOffice), held[Demotrack.Core.Build.Candidate.HeldAt], held["ministère"]));
    }

    [Fact]
    public void AnAdviserWorksForTheMinisterWhoSigned()
    {
        using var file = new MemoryStream();
        using (var gzip = new GZipStream(file, CompressionMode.Compress, leaveOpen: true))
        using (var tar = new TarWriter(gzip))
            foreach (var (path, content) in new[] { ("texte/version", Version(Title, "Fait le 26 octobre 2026. Marine EXEMPLE")), ("article", $"""
                <ARTICLE><META><META_COMMUN><ID>JORFARTI1</ID></META_COMMUN></META><CONTEXTE><TEXTE cid="JORFTEXT1" nature="ARRETE" date_publi="2026-10-27" date_signature="2026-10-26"><TITRE_TXT id_txt="JORFTEXT1">{Title}</TITRE_TXT></TEXTE></CONTEXTE>
                <BLOC_TEXTUEL><CONTENU><p>Mme Alix Fictive est nommée conseillère presse au cabinet de la ministre.</p><p>M. Jean Test est nommé chef de cabinet de la ministre.</p></CONTENU></BLOC_TEXTUEL></ARTICLE>
                """) })
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"jorf/{path}/a.xml") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) });
        file.Position = 0;
        var text = Assert.Single(new Jorf().Read(file, new("JORF", "https://exemple.test", new(2026, 10, 27))).OfType<ToRead>());
        Assert.Equal("Marine EXEMPLE", Assert.Single(text.Meanwhile.OfType<Claim>().Select(c => c.OtherPerson).Distinct())!.RawName);
        var rows = JorfRows.Write(new("A", "T", Title, null, null, "2026-10-27", ["Il est mis fin aux fonctions de Mme Alix Fictive."]) { Minister = new("A:signataire", "T", "", "Marine EXEMPLE", "Marine", "EXEMPLE") },
            [new(0, true, "Mme", "Alix", "Fictive", null, "conseillère presse", null, false, null, null, null)]).ToArray();
        // Une fin de fonctions peut être signée par le successeur : elle ne dit pas auprès de qui la personne travaillait.
        Assert.Null(Assert.Single(rows.OfType<Claim>()).OtherPerson);
        Assert.Single(rows.OfType<PersonMention>());
    }

    private static string Version(string title, string signature) =>
        $"<TEXTE_VERSION><META><META_COMMUN><ID>JORFTEXT1</ID></META_COMMUN><META_SPEC><META_TEXTE_VERSION><TITREFULL>{title}</TITREFULL></META_TEXTE_VERSION></META_SPEC></META><SIGNATAIRES><CONTENU>{signature}</CONTENU></SIGNATAIRES></TEXTE_VERSION>";
}
