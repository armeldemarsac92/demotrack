using System.IO.Compression;
using System.Text;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class TravauxEuropeensTests
{
    private const string Url = "https://data.europarl.europa.eu/distribution/reds_iPlRp_Amd/A-10-2026-0316-AM-084-092/A-10-2026-0316-AM-084-092_fr.docx";

    [Fact]
    public void AReportNamesItsRapporteurAndNotTheShadowOnes()
    {
        var rows = Read(new TextesEuropeens(), "textes-2025-1", """
            {"data":[{"id":"eli/dl/doc/A-10-2025-0001","work_type":"def/ep-document-types/REPORT_PLENARY","identifier":"A-10-2025-0001","label":"A10-0001/2025","document_date":"2025-01-17","title_dcterms":{"fr":"RAPPORT sur la TVA"},
              "creator":["person/1","org/ECON"],"workHadParticipation":[{"had_participant_person":["person/1"],"participation_role":"def/ep-roles/RAPPORTEUR"},{"had_participant_person":["person/2"],"participation_role":"def/ep-roles/RAPPORTEUR_SHADOW"}]},
             {"id":"eli/dl/doc/TRAN-AD-1","work_type":"def/ep-document-types/OPINION_PARLIAMENTARY_COMMITTEE","identifier":"TRAN-AD-1","label":"AD-PE1","title_dcterms":{"fr":"AVIS"},
              "workHadParticipation":[{"had_participant_person":["person/2"],"participation_role":["def/ep-roles/RAPPORTEUR_OPINION"]},{"had_participant_person":["person/1"],"participation_role":["def/ep-roles/RAPPORTEUR_SHADOW_OPINION"]}]}]}
            """, "1", "2");
        Assert.Equal([("A10-0001/2025", "1", TextesEuropeens.Rapporteur), ("AD-PE1", "2", TextesEuropeens.Opinion)], Taken(rows));
        Assert.Equal("https://www.europarl.europa.eu/doceo/document/A-10-2025-0001_FR.html", rows.OfType<Activity>().First().Details["page"]);
    }

    [Fact]
    public void AQuestionKeepsItsAnswerAndOnlyTheElectedOfFrance()
    {
        var rows = Read(new QuestionsEuropeennes(), "questions-2025-1", """
            {"data":[{"identifier":"E-10-2025-000001","document_date":"2025-01-01","work_type":"def/ep-document-types/QUESTION_WRITTEN","creator":["person/9","person/1"],"title_dcterms":{"fr":"Pêche"},
              "workHadParticipation":[{"had_participant_organization":["org/COM"],"participation_role":"def/ep-roles/ADDRESSEE"}],"inverse_answers_to":[{"document_date":"2025-02-24"}]},
             {"identifier":"E-10-2025-000002","document_date":"2025-01-02","work_type":"def/ep-document-types/QUESTION_WRITTEN","creator":["person/1"],"title_dcterms":{"fr":"Rail"}},
             {"identifier":"P-9-2020-000005","document_date":"2020-01-05","work_type":"def/ep-document-types/QUESTION_WRITTEN_PRIORITY","creator":["person/1"],"title_dcterms":{"fr":"Gaz"},"inverse_answers_to":[{"id":"eli/dl/doc/P-9-2020-000005-ASW"}]},
             {"identifier":"O-10-2025-000003","document_date":"2025-01-03","work_type":"def/ep-document-types/QUESTION_ORAL","creator":["person/1"],"title_dcterms":{"fr":"Acier"}},
             {"identifier":"E-10-2025-000004","document_date":"2025-01-04","work_type":"def/ep-document-types/QUESTION_WRITTEN","creator":["person/9"],"title_dcterms":{"fr":"Autre"}}]}
            """, "1");
        var questions = rows.OfType<Activity>().ToArray();
        Assert.Equal([("E-000001/2025", QuestionsAssemblee.Answered), ("E-000002/2025", QuestionsAssemblee.Waiting),
            ("P-000005/2020", QuestionsAssemblee.Answered), ("O-000003/2025", null)], questions.Select(q => (q.Details["numéro"], q.Status)));
        Assert.Equal(("Commission européenne", "2025-02-24"), (questions[0].Details["ministre"], questions[0].Ends!.Raw));
        Assert.All(rows.OfType<Participation>(), p => Assert.Equal(("1", QuestionsAssemblee.Asker), (p.Person!.Key, p.Role)));
    }

    [Fact]
    public void ASpeechOpensItsPageInTheOfficialRecord()
    {
        var rows = Read(new InterventionsEuropeennes(), "interventions-2025-10-08", """
            {"data":[{"activity_id":"MTG-PL-2025-10-08-OTH-20","activity_date":"2025-10-08","activity_label":{"fr":"Automobile (débat)"},"had_activity_type":"def/ep-activities/PLENARY_DEBATE_SPEECH","had_participation":{"had_participant_person":["person/1"]},
              "recorded_in_a_realization_of":[{"number":"3-0236-0000","identifier":"CRE-10-2025-10-08-OTH-20"}]},
             {"activity_id":"MTG-PL-2025-10-08-OTH-21","activity_date":"2025-10-08","activity_label":{"fr":"Présidence"},"had_activity_type":"def/ep-activities/MEETING_NAME_CHAIR","had_participation":{"had_participant_person":["person/1"]}}]}
            """, "1");
        var speech = Assert.Single(rows.OfType<Activity>());
        Assert.Equal("https://www.europarl.europa.eu/doceo/document/CRE-10-2025-10-08-INT-3-0236-0000_FR.html", speech.Details["page"]);
        Assert.Equal([(speech.Key, "1", InterventionsEuropeennes.Speaker)], Taken(rows));
    }

    // Le Parlement rend mille interventions au plus : ce qui dépasse est signalé, jamais perdu en silence.
    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    public void ADayThatDoesNotFitIsReported(int total, int rejected) =>
        Assert.Equal(rejected, Read(new InterventionsEuropeennes(), "interventions-2025-10-08", $$"""{"meta":{"total":{{total}}},"data":[{"activity_id":"a"}]}""", "1").OfType<Rejection>().Count());

    // Le premier signataire est l'auteur : un élu de France qui signe après un autre cosigne. Le nom du rapporteur n'est pas celui d'un signataire.
    [Fact]
    public void ThePlenaryListGivesEachAmendmentItsOwnSigners()
    {
        var rows = Amendments("A-10-2026-0316-AM-084-092_fr", Paragraphs(
            "<Amend><Date>{09/12/2026}9.12.2026</Date><NumAm>84</NumAm>", "<RepeatBlock-By><By><Members>Anne‑Sophie Frigout, Viktória Ferenc</Members>", "<AuNomDe>{PfE}au nom du groupe PfE</AuNomDe>",
            "<Rapporteur>François Kalfon</Rapporteur>", "<Titre>Véhicules d’entreprise propres</Titre>", "<Article>Considérant 14 bis (nouveau)</Article>",
            "<Amend><Date>{09/12/2026}9.12.2026</Date><NumAm>85</NumAm>", "<Members>Viktória Ferenc</Members>", "<Members>Anne-Sophie FRIGOUT</Members>", "<Titre>Véhicules d’entreprise propres</Titre>", "<Article>Article 1</Article>", "<Article2>Article 21</Article2>",
            "<Amend><NumAm>86</NumAm>", "<Members>Viktória Ferenc</Members>"));
        var bill = rows.OfType<Activity>().Single(a => a.Kind == AmendementsAssemblee.Bill);
        Assert.Equal(("A-10-2026-0316", "Véhicules d’entreprise propres", "A10-0316/2026"), (bill.Key, bill.Title, bill.Details["numéro"]));
        Assert.Equal([("A-10-2026-0316-AM-084-092:84", "1", AmendementsAssemblee.Author), ("A-10-2026-0316-AM-084-092:85", "1", AmendementsAssemblee.Cosigner)], Taken(rows));
        // La pièce ne donne que le nom : l'extrait ne cite pas un numéro qu'elle ne contient pas.
        Assert.Equal(["Anne-Sophie Frigout : auteur", "Anne-Sophie FRIGOUT : cosignataire"], rows.OfType<Participation>().Select(p => p.Excerpt));
        var second = rows.OfType<Activity>().Last();
        Assert.Equal(("Article 1, Article 21", new DateOnly(2026, 12, 9), bill.Key), (second.Details["article"], second.Starts!.Value, second.Details[AmendementsAssemblee.BillKey]));
        Assert.EndsWith("A-10-2026-0316-AM-084-092_fr.pdf", second.Details["page"]);
    }

    [Fact]
    public void TheCommitteeListTakesItsDateAndProcedureFromTheHeader()
    {
        var rows = Amendments("ENVI-AM-776926_fr", Paragraphs("<RefProc>2025/0524</RefProc><RefTypeProc>(COD)</RefTypeProc>", "<Date>{09/09/2025}9.9.2025</Date>", "<Titre>Neutralité climatique</Titre>",
            "<RepeatBlock-AmendA><AmendA>Amendement<NumAmA>1</NumAmA>", "<Members>François Kalfon</Members>", "<Article>—</Article>"));
        Assert.Equal(("2025/0524(COD)", "2025/0524(COD)"), (rows.OfType<Activity>().First().Key, rows.OfType<Activity>().First().Details["numéro"]));
        var amendment = rows.OfType<Activity>().Last();
        Assert.Equal((new DateOnly(2025, 9, 9), false), (amendment.Starts!.Value, amendment.Details.ContainsKey("article")));
        Assert.Equal([("ENVI-AM-776926:1", "2", AmendementsAssemblee.Author)], Taken(rows));
    }

    // Deux élus de même nom : le document ne dit pas lequel a signé.
    [Fact]
    public void ANameSharedByTwoMembersIsNotRead() =>
        Assert.Empty(Amendments("ENVI-AM-1_fr", Paragraphs("<Titre>Texte</Titre>", "<Amend><NumAm>1</NumAm>", "<Members>Jean Martin</Members>"), "3|Jean MARTIN", "4|Jean Martin"));

    private static (string, string, string)[] Taken(Row[] rows) => [.. rows.OfType<Participation>().Select(p => (p.Activity.Key, p.Person!.Identifiers.Single().Value, p.Role))];

    private static Row[] Read(Source source, string file, string json, params string[] kept) => [.. source.Read(new MemoryStream(Encoding.UTF8.GetBytes(json)), new(file, Url, new(2026, 12, 27)) { Kept = kept.ToHashSet() })];

    private static Row[] Amendments(string file, string xml, params string[] kept)
    {
        var content = new MemoryStream();
        using (var zip = new ZipArchive(content, ZipArchiveMode.Create, true))
        using (var part = zip.CreateEntry("word/document.xml").Open())
            part.Write(Encoding.UTF8.GetBytes(xml));
        content.Position = 0;
        return [.. new AmendementsEuropeens().Read(content, new(file, Url, new(2026, 12, 27)) { Kept = (kept.Length > 0 ? kept : ["1|Anne-Sophie FRIGOUT", "2|François KALFON"]).ToHashSet() })];
    }

    // Un tiret insécable est un élément à part, comme dans les documents du Parlement.
    private static string Paragraphs(params string[] lines) =>
        $"<w:document xmlns:w=\"w\">{string.Concat(lines.Select(l => $"<w:p><w:t>{l.Replace("<", "&lt;").Replace(">", "&gt;").Replace("‑", "</w:t><w:noBreakHyphen/><w:t>")}</w:t></w:p>"))}</w:document>";
}
