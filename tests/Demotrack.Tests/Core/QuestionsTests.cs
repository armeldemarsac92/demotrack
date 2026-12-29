using Dapper;
using Demotrack.Core.Api;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class QuestionsTests
{
    private static readonly Edition On = new("17", "https://exemple.test", new(2026, 12, 25));
    private static readonly Row[] Assembly = [.. new QuestionsAssemblee().Read(Extrait.ZipFolder("questions"), On)];
    private static readonly Row[] Senate = [.. new QuestionsSenat().Read(Extrait.Zip("questions.sql"), On)];
    private static Activity Question(string key) => Assembly.Concat(Senate).OfType<Activity>().Single(a => a.Key == key);

    [Theory]
    [InlineData("QANR5L17QE12867", "Avec réponse", true)]
    [InlineData("QANR5L17QE17324", "Sans réponse", false)]
    [InlineData("QANR5L17QE10339", "Retrait à l'initiative de l'auteur", true)]
    [InlineData("senat-SEQ150114640", "Avec réponse", true)]
    [InlineData("senat-SEQ150415573", "Caduque", true)]
    public void AQuestionSaysWhetherItWasAnswered(string key, string status, bool closed)
    {
        var question = Question(key);
        Assert.Equal((status, closed), (question.Status, question.Ends?.Value is not null));
        Assert.True(question.Starts?.Value is not null);
        Assert.All(new[] { "numéro", "type", "thème", "ministre", "page" }, detail => Assert.Contains(detail, question.Details.Keys));
    }

    // Posée et répondue en séance : le fichier ne donne que la date de la réponse.
    [Fact]
    public void AQuestionToTheGovernmentIsAskedAndAnsweredTheSameDay()
    {
        var question = Question("QANR5L17QG1206");
        Assert.Equal((question.Starts!.Value, "question au Gouvernement"), (question.Ends!.Value, question.Details["type"]));
    }

    // De 2012 à 2017, un seul fichier réunit toutes les questions.
    [Fact]
    public void TheQuestionsOfTheFourteenthTermAreInOneFile()
    {
        const string list = """{ "questionsGvt": { "question": [{ "uid": "QANR5L14QG2449", "identifiant": { "numero": "2449", "legislature": "14" }, "type": "QG", "indexationAN": { "rubrique": "ville", "analyses": { "analyse": ["a", "b"] } }, "auteur": { "identite": { "acteurRef": "PA590034" } }, "textesReponse": { "texteReponse": { "infoJO": { "dateJO": "2014-12-10" } } } }] } }""";
        var rows = new QuestionsAssemblee().Read(Extrait.ZipOf("Questions_gouvernement_XIV.json", list), On).ToArray();
        Assert.Equal(("QANR5L14QG2449", "a, b", new DateOnly(2014, 12, 10)), rows.OfType<Activity>().Select(a => (a.Key, a.Title, a.Starts!.Value!.Value)).Single());
        Assert.Equal("PA590034", Assert.Single(rows.OfType<Participation>()).Person!.Key);
    }

    // De 2017 à 2022, le fichier écrit « ANALYSE » et des dates « 19/05/2020 ».
    [Fact]
    public void TheOlderFormatIsReadToo()
    {
        var question = Question("QANR5L15QOSD1029");
        Assert.Equal(("Plans d'accompagnement personnalisé aux examens et disparités académiques", new DateOnly(2020, 5, 19), new DateOnly(2020, 12, 9)), (question.Title, question.Starts!.Value!.Value, question.Ends!.Value!.Value));
    }

    [Fact]
    public void AnAskerIsKnownOnlyByTheOfficialIdentifier()
    {
        Assert.Equal(new Identifier("assemblee", "PA2940"), Asker("QANR5L17QE12867"));
        Assert.Equal(new Identifier("senat", "04033B"), Asker("senat-SEQ150114640"));
        Assert.All(Assembly.Concat(Senate).OfType<Participation>(), p => Assert.Equal((QuestionsAssemblee.Asker, ""), (p.Role, p.Person!.RawName)));

        static Identifier Asker(string key) => Assert.Single(Assert.Single(Assembly.Concat(Senate).OfType<Participation>(), p => p.Activity.Key == key).Person!.Identifiers);
    }

    [Fact]
    public async Task AQuestionWithoutAnswerShowsTheTimeElapsed()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.DeliverAsync("essai", new(2026, 12, 1), "1;Alix;Fictive;P1;Directrice;Service A;2020");
        const string url = "https://exemple.test/questions";
        fixture.Web.Files[url] = ((MemoryStream)Extrait.ZipFolder("questions")).ToArray();
        var source = new Copy(new QuestionsAssemblee(), new("17", url, new(2026, 12, 1)));
        Assert.Null(Assert.Single(await fixture.FetchAsync(true, source)).Error);
        Assert.Null(Assert.Single(await fixture.ReadAsync(source)).Error);
        await using var db = await fixture.Database.Source.OpenConnectionAsync();
        await db.ExecuteAsync("""UPDATE core.person_mention SET identifiers = '[{"authority": "assemblee", "value": "PA2940"}]' WHERE raw_name = 'Alix Fictive'""");
        await fixture.BuildAsync();
        var id = Assert.Single(await fixture.ReadAsync<Guid>("SELECT id FROM live.person"));

        var asked = Question("QANR5L17QE17324").Starts!.Value!.Value;
        var waiting = await ShowAsync(true, new(null, null, null));
        Assert.Equal((5L, 2L), (waiting.Total, waiting.Unanswered));
        Assert.Equal(90, Assert.Single(waiting.Items, q => q.Key == "QANR5L17QE17324").Days);
        var all = (await ShowAsync(false, new(null, null, null))).Items.ToDictionary(q => q.Key);
        var answered = Question("QANR5L17QE12867");
        Assert.Equal(answered.Ends!.Value!.Value.DayNumber - answered.Starts!.Value!.Value.DayNumber, all["QANR5L17QE12867"].Days);
        // Le ministre et le thème se cherchent aussi.
        Assert.Contains(answered.Key, (await ShowAsync(false, new(answered.Details["ministre"], null, null))).Items.Select(q => q.Key));
        Assert.Equal(0, (await ShowAsync(false, new("introuvable", null, null))).Total);

        async Task<QuestionsShown> ShowAsync(bool onlyWaiting, Wanted wanted) => (await Questions.ReadAsync(db, id, onlyWaiting, wanted, 1, 50, asked.AddDays(90), default))!;
    }
}
