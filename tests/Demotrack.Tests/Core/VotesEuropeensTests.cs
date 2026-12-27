using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

// Extrait réel du jeu d'exemple : la séance du 28 novembre 2019, avec Nathalie Loiseau (197494).
public sealed class VotesEuropeensTests
{
    private const string Api = VotesEuropeens.Api, Loiseau = "197494";
    private static readonly string Folder = Path.Combine(SchemaTests.Root(), "backend", "Exemple", "data.europarl.europa.eu", "api", "v2");
    private static readonly string[] Titles = [.. new TextesEuropeens().Read(File.OpenRead(Path.Combine(Folder, "plenary-documents", "A-9-2019-0037,A-9-2019-0038")), Edition("textes-2019-1")).Cast<Activity>().Select(a => $"{a.Key}|{a.Title}")];
    private static readonly Row[] Votes = Read("MTG-PL-2019-11-28", File.ReadAllText(Path.Combine(Folder, "meetings", "MTG-PL-2019-11-28", "decisions")), Loiseau);

    [Fact]
    public void ABallotKeepsTheOfficialCountAndNamesOnlyTheFrench()
    {
        var ballots = Votes.OfType<Activity>().ToArray();
        // Le vote à main levée n'est pas nominatif.
        Assert.Equal(["MTG-PL-2019-11-28-DEC-110244", "MTG-PL-2019-11-28-DEC-110574"], ballots.Select(b => b.Key));
        Assert.All(ballots, b => Assert.All(new[] { "pour", "contre", "abstention" }, p => Assert.Equal(b.Details[p], b.Details[VotesEuropeens.Counted + p])));
        Assert.Equal(("457", "140", "71", "110244"), (ballots[0].Details["pour"], ballots[0].Details["contre"], ballots[0].Details["abstention"], ballots[0].Details["numéro"]));
        Assert.StartsWith("RECOMMANDATION sur le projet de décision du Conseil", ballots[0].Title);
        Assert.EndsWith("(A9-0038/2019 - Bernd Lange - procédure d'approbation)", ballots[0].Title);
        Assert.Equal("https://www.europarl.europa.eu/doceo/document/PV-9-2019-11-28-RCV_FR.html", ballots[0].Details["page"]);
        Assert.Equal([("pour", Loiseau), ("contre", Loiseau)], Votes.OfType<Participation>().Select(p => (p.Value!, p.Person!.Identifiers.Single().Value)));
        Assert.All(Votes.OfType<PersonMention>(), p => Assert.Equal("", p.FamilyName));
    }

    // Un écart entre le nombre publié et la liste n'est pas corrigé : les deux restent. Une intention déclarée après coup ne change pas le vote.
    [Fact]
    public void AGapAndACorrectedIntentionAreKept()
    {
        var rows = Read("MTG-PL-2026-01-20", """
            {"data":[{"activity_id":"MTG-PL-2026-01-20-DEC-7","activity_date":"2026-01-20","activity_label":{"fr":"B10-0001/2026 - § 1"},"decision_method":"def/ep-decision-methods/VOTE_ELECTRONIC_ROLLCALL",
              "decision_outcome":"def/ep-statuses/REJECTED","number_of_votes_favor":3,"number_of_votes_against":1,"notation_votingId":"7",
              "had_voter_favor":["person/1","person/9"],"had_voter_against":["person/2"],"had_voter_intended_against":["person/1","person/3"],"had_voter_intended_abstention":["person/2"]}]}
            """, "1", "2", "3");
        var ballot = Assert.Single(rows.OfType<Activity>());
        Assert.Equal(("3", "2", "rejeté", "B10-0001/2026 - § 1"), (ballot.Details["pour"], ballot.Details[VotesEuropeens.Counted + "pour"], ballot.Status, ballot.Title));
        Assert.Equal(["1 pour, a déclaré avoir voulu voter contre", "2 contre, a déclaré avoir voulu s'abstenir", "3 non-votant, a déclaré avoir voulu voter contre"],
            rows.OfType<Participation>().Select(p => $"{p.Person!.Key} {p.Value}"));
    }

    // L'intitulé de 558 votes réels n'existe pas en français.
    [Fact]
    public void AVoteWithoutAFrenchLabelKeepsTheEnglishOne() =>
        Assert.Equal("Amendment 1", Assert.Single(Read("MTG-PL-2021-12-15", """
            {"data":[{"activity_id":"MTG-PL-2021-12-15-DEC-1","activity_date":"2021-12-15","activity_label":{"bg":"x","en":"Amendment 1"},"decision_method":"def/ep-decision-methods/VOTE_ELECTRONIC_ROLLCALL","number_of_votes_favor":1,"had_voter_favor":["person/1"]}]}
            """, "1").OfType<Activity>()).Title);

    // Début 2019, la liste publiée est « person/ ». Un amendement devenu caduc n'a ni nombre ni votant.
    [Fact]
    public void AnEmptyListNamesNobodyAndAnUnvotedTextIsNotABallot()
    {
        var rows = Read("MTG-PL-2019-03-14", """
            {"data":[{"activity_id":"MTG-PL-2019-03-14-DEC-1","activity_date":"2019-03-14","activity_label":{"fr":"Am 13"},"decision_method":"def/ep-decision-methods/VOTE_ELECTRONIC_ROLLCALL",
              "number_of_votes_favor":96,"had_voter_favor":["person/"]},
             {"activity_id":"MTG-PL-2019-03-14-DEC-2","activity_date":"2019-03-14","activity_label":{"fr":"§ 88"},"decision_method":"def/ep-decision-methods/VOTE_ELECTRONIC_ROLLCALL","decision_outcome":"def/ep-statuses/LAPSED"}]}
            """, "1");
        Assert.Equal(("96", "0"), (Assert.Single(rows.OfType<Activity>()).Details["pour"], Assert.Single(rows.OfType<Activity>()).Details[VotesEuropeens.Counted + "pour"]));
        Assert.Equal("MTG-PL-2019-03-14-DEC-2", Assert.Single(rows.OfType<Rejection>()).Key);
        Assert.Empty(rows.OfType<Participation>());
    }

    [Fact]
    public void AttendanceIsReadOnlyWhenTheListIsPublished()
    {
        var rows = Read("seances-2019", """
            {"data":[{"activity_id":"MTG-PL-2019-01-14","eli-dl:activity_date":{"@value":"2019-01-14T00:00:00+01:00","type":"xsd:dateTime"},"activity_label":{"fr":"Lundi 14 janvier 2019"}},
              {"activity_id":"MTG-PL-2019-07-02","activity_date":"2019-07-02","activity_label":{"fr":"Mardi 2 juillet 2019"},"had_participant_person":["person/1","person/9"],"had_excused_person":["person/2"]}]}
            """, "1", "2");
        Assert.Equal([false, true], rows.OfType<Activity>().Select(a => a.Details.ContainsKey(ReunionsAssemblee.List)));
        Assert.Equal([new DateOnly(2019, 1, 14), new(2019, 7, 2)], rows.OfType<Activity>().Select(a => a.Starts!.Value!.Value));
        Assert.Equal([("1", Participation.Present), ("2", Participation.Excused)], rows.OfType<Participation>().Where(p => p.Person is not null).Select(p => (p.Person!.Key, p.Role)));
        Assert.All(rows.OfType<Participation>().Where(p => p.Org is not null), p => Assert.Equal(Dila.EuropeanParliament, p.Org!.Identifiers.Single()));
    }

    [Fact]
    public async Task OnlySittingsWithNamedVotesAreFetched()
    {
        var web = new FakeWeb();
        for (var year = 2019; year <= DateTime.UtcNow.Year; year++)
            web.Pages[$"{Api}meetings{VotesEuropeens.Format}&year={year}&offset=0&limit=20000"] = """{"data":[]}""";
        web.Pages[$"{Api}meetings{VotesEuropeens.Format}&year=2020&offset=0&limit=20000"] = """
            {"data":[{"activity_id":"MTG-PL-2020-01-13","recorded_in_a_realization_of":["eli/dl/doc/PV-9-2020-01-13"]},{"activity_id":"MTG-PL-2020-01-14","recorded_in_a_realization_of":["eli/dl/doc/PV-9-2020-01-14-RCV"]}]}
            """;
        var files = await new VotesEuropeens().ListAsync(new HttpClient(web), default);
        Assert.Equal(["seances-2020", "MTG-PL-2020-01-14"], files.Select(f => f.ExternalId));
        Assert.Equal($"{Api}meetings/MTG-PL-2020-01-14/decisions{VotesEuropeens.Format}&offset=0&limit=5000", files[1].Url);

        // Les interventions sont demandées jour par jour, et une année passée sans réponse est une panne.
        web.Pages[$"{Api}meetings{VotesEuropeens.Format}&year=2022&offset=0&limit=20000"] = """{"data":[{"activity_id":"MTG-PL-2022-01-18","recorded_in_a_realization_of":["eli/dl/doc/CRE-9-2022-01-18"]},{"activity_id":"MTG-PL-2022-01-17","recorded_in_a_realization_of":["eli/dl/doc/CRE-9-2022-01-17"]},{"activity_id":"MTG-PL-2022-01-19","recorded_in_a_realization_of":["eli/dl/doc/PV-9-2022-01-19"]}]}""";
        Assert.Equal(["interventions-2022-01-17", "interventions-2022-01-18"], (await new InterventionsEuropeennes().ListAsync(new HttpClient(web), default)).Select(f => f.ExternalId));
        web.Pages[$"{Api}meetings{VotesEuropeens.Format}&year=2021&offset=0&limit=20000"] = "";
        await Assert.ThrowsAsync<InvalidDataException>(() => new InterventionsEuropeennes().ListAsync(new HttpClient(web), default));
    }

    [Theory]
    [InlineData("""{"identifier":"RC-9-2023-0123","title_dcterms":{"fr":"Résolution commune"}}""", "RC-B9-0123/2023")]
    [InlineData("""{"identifier":"B-9-2023-0100","label":"B9-0100/2023","title_dcterms":{"fr":"Résolution"}}""", "B9-0100/2023")]
    [InlineData("""{"identifier":"B-9-2023-0101","label":"B9-0101/2023","title_dcterms":{"en":"Motion"}}""", null)]
    public void ATextIsKnownByTheNumberThatVotesCite(string document, string? number) =>
        Assert.Equal(number, new TextesEuropeens().Read(Json($$"""{"data":[{{document}}]}"""), Edition("textes-2023-1")).OfType<Activity>().SingleOrDefault()?.Key);

    private static Row[] Read(string file, string json, params string[] kept) => [.. new VotesEuropeens().Read(Json(json), Edition(file) with { Kept = kept.Concat(Titles).ToHashSet() })];

    private static MemoryStream Json(string text) => new(System.Text.Encoding.UTF8.GetBytes(text));

    private static Edition Edition(string file) => new(file, "https://exemple.test", new(2026, 12, 26));
}
