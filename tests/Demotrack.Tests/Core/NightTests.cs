using System.Net.Http.Json;
using System.Text.Json;
using Demotrack.Core;
using Demotrack.Core.Api;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class NightTests
{
    // 1er décembre 2026, 04:00 à Paris : l'heure prévue, 03:00, vient de passer.
    private static readonly DateTimeOffset AfterThree = new(2026, 12, 1, 3, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task TheBuildStartsByItselfAndTheApiShowsItsResult()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var server = Server.Create(["--urls", "http://127.0.0.1:0", "--Demotrack:Files", fixture.Folder], fixture.Database.Source, [], fixture.Clock);
        await server.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(server.Urls.Single()) };
        JsonElement state = default;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            state = await client.GetFromJsonAsync<JsonElement>("/api/etat");
            if (state.GetProperty("online").ValueKind == JsonValueKind.Object)
                break;
            await Task.Delay(100);
        }
        Assert.Equal("publié", state.GetProperty("online").GetProperty("state").GetString());
        await server.StopAsync();
    }

    [Fact]
    public async Task ARestartDuringTheNightNeverRunsTheSameNightTwice()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Clock.Now = AfterThree;
        using var client = new HttpClient(fixture.Web, disposeHandler: false);
        Assert.True(await Create().IsDueAsync(default));
        await Create().RunAsync(default);
        Assert.False(await Create().IsDueAsync(default));

        // Pendant qu'un calcul tourne, un second programme n'en lance pas un autre.
        fixture.Clock.Now = AfterThree.AddDays(1);
        Assert.True(await Create().IsDueAsync(default));
        bool? due = null;
        await new Builder(fixture.Database.Source, fixture.Files, fixture.Clock)
            { Step = step => { if (step == "personnes") due = Create().IsDueAsync(default).GetAwaiter().GetResult(); } }.RunAsync(default);
        Assert.False(due);
        Assert.Equal(new[] { 2 }, await fixture.ReadAsync<int>("SELECT count(*)::int FROM core.build"));

        Night Create() => new(fixture.Database.Source, fixture.Files, client, [], fixture.Clock, new(3, 0), NullLogger<Night>.Instance);
    }

    [Theory]
    [InlineData("2026-12-01T01:59:00Z", "2026-11-30T02:00:00Z")]
    [InlineData("2026-12-01T02:00:00Z", "2026-12-01T02:00:00Z")]
    [InlineData("2026-07-01T01:00:00Z", "2026-07-01T01:00:00Z")]
    public async Task ThePlannedHourFollowsParisTime(string now, string planned)
    {
        await using var fixture = await Fixture.CreateAsync();
        using var client = new HttpClient();
        using var night = new Night(fixture.Database.Source, fixture.Files, client, [], new Clock(DateTimeOffset.Parse(now)), new(3, 0), NullLogger<Night>.Instance);
        Assert.Equal(DateTimeOffset.Parse(planned), night.LastPlanned());
    }
}
