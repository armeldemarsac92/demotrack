using Dapper;
using Demotrack.Core.Collect;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class FetcherTests
{
    private const string Url = "https://exemple.test/annuaire.json";

    [Fact]
    public async Task AnUnchangedFileIsRecordedOnceAndItsCheckIsDated()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Web.Pages[Url] = "édition 1";
        var source = new FakeSource("essai", new RemoteFile("annuaire", Url));

        Assert.Equal(new("essai", 1, 0, null), Assert.Single(await fixture.FetchAsync(true, source)));
        fixture.Clock.Now = fixture.Clock.Now.AddDays(1);
        Assert.Equal(new("essai", 0, 1, null), Assert.Single(await fixture.FetchAsync(true, source)));

        await using var db = await fixture.Database.Source.OpenConnectionAsync();
        var (fetched, check, sha256, license) = await db.QuerySingleAsync<(DateTime, DateTime, string, string)>(
            "SELECT fetched_at, checked_at, sha256, license FROM core.document");
        Assert.Equal(TimeSpan.FromDays(1), check - fetched);
        Assert.Equal("Licence ouverte 2.0", license);
        using var saved = new StreamReader(fixture.Files.Read("essai", sha256));
        Assert.Equal("édition 1", await saved.ReadToEndAsync());

        fixture.Web.Pages[Url] = "édition 2";
        Assert.Equal(1, Assert.Single(await fixture.FetchAsync(true, source)).New);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM core.document"));
    }

    [Fact]
    public async Task AFailingSourceIsReportedAndTheOthersFinish()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Web.Pages[Url] = "édition 1";
        var results = await fixture.FetchAsync(true,
            new FakeSource("en-panne", new RemoteFile("absent", "https://exemple.test/absent")),
            new FakeSource("essai", new RemoteFile("annuaire", Url)));

        Assert.Equal(["en-panne", "essai"], results.Select(r => r.Source));
        Assert.Contains("503", results[0].Error);
        Assert.Equal(new("essai", 1, 0, null), results[1]);
    }

    [Fact]
    public async Task AnAnnouncedFileThatDoesNotExistLeavesTheOthersToCome()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Web.Pages[Url] = "édition 1";
        var result = Assert.Single(await fixture.FetchAsync(true, new FakeSource("essai", new("absent", "https://exemple.test/introuvable"), new("annuaire", Url))));
        Assert.Equal(new("essai", 1, 0, "1 fichier(s) annoncé(s) par la source mais introuvable(s)"), result);
    }

    [Theory]
    [InlineData(1, 2, null)]
    [InlineData(5, 5, "TimeoutException : https://exemple.test/annuaire.json : aucune réponse après 5 essais.")]
    public async Task AQuestionLeftWithoutAnswerIsAskedAgain(int silent, int asked, string? error)
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Web.Pages[Url] = "édition 1";
        fixture.Web.Silent = silent;
        using var client = new HttpClient(fixture.Web, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        var result = Assert.Single(await new Fetcher(fixture.Database.Source, fixture.Files, client, fixture.Clock) { Patience = TimeSpan.FromMilliseconds(100) }
            .RunAsync([new FakeSource("essai", new RemoteFile("annuaire", Url))], true, default).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(new("essai", error is null ? 1 : 0, 0, error), result);
        Assert.Equal(asked, fixture.Web.Requests.Count);
    }

    [Fact]
    public async Task ASourceIsCheckedAtItsOwnPaceAndAnArchiveIsDownloadedOnce()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Web.Pages[Url] = "édition 1";
        var source = new FakeSource("essai", new RemoteFile("annuaire", Url, new(2026, 12, 1), Archived: true));
        await fixture.FetchAsync(false, source);
        Assert.Empty(await fixture.FetchAsync(false, source));
        fixture.Clock.Now = fixture.Clock.Now.AddDays(1);
        Assert.Equal(new("essai", 0, 1, null), Assert.Single(await fixture.FetchAsync(false, source)));
        Assert.Single(fixture.Web.Requests);
    }
}
