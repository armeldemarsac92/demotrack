using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class DebatsAssembleeTests
{
    private static readonly string Long = string.Concat(Enumerable.Repeat("un argument de plus ", 30)).Trim();

    private static Row[] Read(Stream archive) => [.. new DebatsAssemblee().Read(archive, new("AN_2019071", "https://exemple.test/AN_2019071.taz", new(2019, 6, 15)))];

    [Fact]
    public void ARealSittingGivesItsSpeechesAndTheOfficialNumberOfEachSpeaker()
    {
        var rows = Read(new MemoryStream(Extrait.Bytes("debats-2019.tar")));
        var said = rows.OfType<Participation>().First(p => p.Person!.FamilyName == "Panot");
        Assert.Equal(new Identifier("assemblee", "PA720892"), said.Person!.Identifiers.Single());
        Assert.Equal(("Mobilités", "Article 36", "2019-06-14"), (said.Activity.Title, said.Activity.Details["partie"], said.Activity.Starts!.Raw));
        Assert.StartsWith("https://www.assemblee-nationale.fr/15/cri/2018-2019/2019027", said.Activity.Details["page"]);
        Assert.StartsWith("Nous demandons la suppression de l’article", said.Excerpt);
        Assert.DoesNotContain('\u0080', said.Excerpt);
        Assert.DoesNotContain(rows.OfType<PersonMention>(), p => p.FamilyName.Contains("président", StringComparison.Ordinal));
    }

    [Fact]
    public void ASpeakerWithoutANumberTakesTheOneOfTheSameNameInTheSameFile()
    {
        var rows = Read(Archive("14", "2013-06-24", "281", "Session ordinaire 2012-2013",
            Turn("PA10", "M. Paul Fictif.", "Oui.") + Turn(null, "M. Paul Fictif,", Long, "rapporteur")
            + Turn("PA11", "Mme Anne Essai.", "Non.") + Turn("PA12", "Mme Anne Essai.", "Si.") + Turn(null, "Mme Anne Essai.", Long)
            + Turn(null, "M. Luc Ministre,", Long, "ministre") + Turn(null, "Plusieurs députés du groupe LR.", Long)));
        var said = Assert.Single(rows.OfType<Participation>());
        Assert.Equal(("PA10", "rapporteur"), (said.Person!.Identifiers.Single().Value, said.Value));
        // Un nom à deux numéros, ou sans aucun numéro : rien ne dit qui parle.
        Assert.Equal(2, rows.OfType<Rejection>().Count(r => r.Reason == "orateur sans numéro officiel"));
    }

    [Theory]
    [InlineData("2012-07-31", "18e séance de la première session extraordinaire 2011‑2012", "14/cri/2011-2012-extra/20121018")]
    [InlineData("2012-09-11", "1re séance de la deuxième session extraordinaire 2011-2012", "14/cri/2011-2012-extra2/20122001")]
    [InlineData("2011-10-19", "18e séance de la session ordinaire 2011-2012", "13/cri/2011-2012/20120018")]
    public void ThePageFollowsTheSessionAndTheRankOfTheSitting(string day, string session, string page)
    {
        var said = Read(Archive(null, day, null, session, Turn("PA10", "M. Paul Fictif.", Long))).OfType<Activity>().Single();
        Assert.Equal($"https://www.assemblee-nationale.fr/{page}.asp#t1", said.Details["page"]);
    }

    // La suite se lit chez l'Assemblée : une même intervention n'est pas lue deux fois.
    [Fact]
    public void TheSixteenthLegislatureIsLeftToTheAssembly() =>
        Assert.Empty(Read(Archive("16", "2022-07-11", "2", "Première session extraordinaire 2022", Turn("PA10", "M. Paul Fictif.", Long))));

    [Fact]
    public void AnUnixCompressedFileIsExpanded()
    {
        var expanded = Lzw.Expand(Extrait.Bytes("compress.taz"));
        Assert.Equal("457a81cbdd90921a744fd8e97a240770920e2d22b4ad60b0ddb0c29a8fa7cd19", Convert.ToHexStringLower(SHA256.HashData(expanded)));
        Assert.Throws<InvalidDataException>(() => Lzw.Expand([1, 2, 3]));
    }

    private static string Turn(string? id, string name, string text, string? quality = null) =>
        $"""<Para Ident="t1"><Orateur href="{(id is null ? "" : $"http://www.assemblee-nationale.fr/14/tribun/fiches_id/{id[2..]}.asp")}"><Nom>{name}</Nom></Orateur> {(quality is null ? "" : $"<QualiteMouvement>{quality}</QualiteMouvement>.")} {text}</Para>""";

    private static MemoryStream Archive(string? term, string day, string? number, string session, string turns)
    {
        var own = number is null ? "" : $"<Metadonnees><dateSeance>{day}</dateSeance><numSeance>{number}</numSeance></Metadonnees>";
        var xml = $"""
            <PublicationDANBlanc><Metadonnees><dateSeance>{day}+02:00</dateSeance><LegislatureNumero>{term}</LegislatureNumero></Metadonnees><ContenuDANBlanc><CompteRendu>{own}
            <Contenu><Quantiemes><Session>{session}</Session></Quantiemes><Section><TitreStruct Ident="s1"><Intitule>Sujet</Intitule></TitreStruct>{turns}</Section></Contenu></CompteRendu></ContenuDANBlanc></PublicationDANBlanc>
            """;
        var output = new MemoryStream();
        using (var tar = new TarWriter(output, leaveOpen: true))
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "CRI_1.xml") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(xml)) });
        output.Position = 0;
        return output;
    }
}
