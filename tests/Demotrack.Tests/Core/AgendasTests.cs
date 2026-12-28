using Demotrack.Core.Api;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

// Extraits réels : le 21 octobre 2024 à l'Élysée, et trois lignes du ministère de la Recherche.
public sealed class AgendasTests
{
    [Theory]
    [InlineData("Entretien avec Alix Fictive, Directrice générale de l'Agence de l'essai (AE).", "|Alix|Fictive|Directrice générale de l'Agence de l'essai")]
    [InlineData("Entretien avec Mme Anne ESSAI, ministre de la Culture, et M. Jean EXEMPLE, ministre du Travail.", "Mme|Anne|ESSAI|ministre de la Culture", "M.|Jean|EXEMPLE|ministre du Travail")]
    [InlineData("Dîner avec Mme Anne ESSAI, Chancelière de la République de l'essai.", "Mme|Anne|ESSAI|Chancelière de la République de l'essai")]
    [InlineData("Entretien avec le Premier ministre.")]
    [InlineData("Entretien avec Alix Fictive.")]
    [InlineData("Rencontre avec Alix Fictive, mère d'une victime.")]
    [InlineData("Entretien avec M. Jean EXEMPLE.")]
    [InlineData("Déjeuner avec des élus de Corse, députés et sénateurs.")]
    public void OnlyThoseNamedWithTheirOfficeAreKept(string subject, params string[] expected) =>
        Assert.Equal(expected, Agendas.Named(subject).DistinctBy(p => p.Family).Select(p => $"{p.Civility}|{p.Given}|{p.Family}|{p.Quality}"));

    [Fact]
    public void AForeignPrimeMinisterIsNotTheFrenchOne() =>
        Assert.Equal("Japon", Assert.Single(Agendas.Named("Entretien avec Alix Fictive, Premier ministre du Japon.")).Organization);

    [Fact]
    public void ADayIsReadWithItsHoursAndAnEmptyLineIsRejected()
    {
        var rows = Read("elysee-2024-10", "agenda-elysee.html");
        var meeting = rows.OfType<Activity>().Single(a => a.Title.Contains("Retailleau", StringComparison.Ordinal));
        Assert.Equal(("elysee:2024-10-21:10h00:1", "2024-10-21", "10h00"), (meeting.Key, meeting.Starts!.Raw, meeting.Details[Agendas.Hour]));
        Assert.Contains(rows.OfType<Participation>(), p => p.Activity == meeting && p.Role == Agendas.Guest && p.Person!.FamilyName == "Retailleau");
        Assert.All(rows.OfType<Participation>().Where(p => p.Role == Agendas.Host), p => Assert.Equal("Présidence de la République", p.Org!.Label));

        var research = Read("recherche", "agenda-recherche.json");
        Assert.Equal("rendez-vous sans date ni objet", Assert.Single(research.OfType<Rejection>()).Reason);
        // Ici, le fichier nomme le titulaire de l'agenda.
        Assert.Contains(research.OfType<Participation>(), p => p.Role == Agendas.Host && p.Person?.RawName == "Frédérique Vidal");
    }

    // Un Conseil des ministres du mercredi est écrit « mardi 23:00 UTC », sans fin.
    [Theory]
    [InlineData("2021-02-16T23:00:00+00:00", "null", "2021-02-17")]
    [InlineData("2021-02-16T15:00:00+00:00", "\"2021-02-16T16:00:00+00:00\"", "2021-02-16")]
    [InlineData("2026-05-28", "\"2026-05-28\"", "2026-05-28")]
    public void AWholeDayIsNotTheDayBefore(string start, string end, string expected)
    {
        var json = $$"""[{"uid":"1","agenda":"Alix Fictive","summary":"Conseil des ministres","dtstart":"{{start}}","dtend":{{end}}}]""";
        var row = Assert.Single(new Agendas().Read(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json)), new("recherche", "", new(2026, 12, 28))).OfType<Activity>());
        Assert.Equal(expected, row.Starts!.Raw);
        Assert.False(row.Details.ContainsKey(Agendas.Hour));
    }

    // « Terminé quand » de #464 : un agenda modifié après coup montre ses deux versions.
    [Fact]
    public async Task ACorrectedAgendaShowsBothVersions()
    {
        await using var fixture = await Fixture.CreateAsync();
        const string page = "https://www.elysee.fr/agenda-mai-2017", folder = "https://data.e";
        fixture.Web.Pages["https://www.elysee.fr/agenda"] = "<a href=\"/agenda-mai-2017\">Mai 2017</a>";
        fixture.Web.Pages[folder + "ducation.gouv.fr/api/explore/v2.1/catalog/datasets/fr-en-agenda-ministre-education-nationale/exports/json"] = "[]";
        fixture.Web.Pages[folder + "nseignementsup-recherche.gouv.fr/api/explore/v2.1/catalog/datasets/fr-esr-agenda-ministre/exports/json"] = "[]";
        await DeliverAsync(Line("10h00", "Entretien avec Alix Fictive, Directrice générale de l'Agence de l'essai.") + Line("12h00", "Déjeuner."));
        fixture.Clock.Now = fixture.Clock.Now.AddDays(1);
        await DeliverAsync(Line("10h00", "Entretien annulé avec Alix Fictive, Directrice générale de l'Agence de l'essai."));

        // L'entretien annulé ne relie personne, et son ancienne écriture non plus. Un second calcul ne change rien.
        Assert.Empty(await fixture.ReadAsync<string>("SELECT kind FROM live.edge WHERE from_kind = 'personne' AND activity_id IS NOT NULL"));
        await fixture.BuildAsync();

        await using var db = await fixture.Database.Source.OpenConnectionAsync();
        var presidency = Assert.Single(await fixture.ReadAsync<Guid>("SELECT id FROM live.org WHERE name = 'Présidence de la République'"));
        var shown = (await Meetings.ReadAsync(db, presidency, "org", Meetings.Diaries, 1, 50, default))!;
        Assert.Equal(42, shown.Total);
        var corrected = Assert.Single(shown.Items, i => i.Subject.StartsWith("Entretien annulé", StringComparison.Ordinal));
        var before = Assert.Single(corrected.Before);
        Assert.Equal(("Entretien avec Alix Fictive, Directrice générale de l'Agence de l'essai.", new DateOnly(2026, 12, 1)), (before.Subject, before.Seen));
        Assert.Null(corrected.Left);
        // Le déjeuner a disparu de la page : il reste, avec la date de l'édition où il manque.
        Assert.Equal(new DateOnly(2026, 12, 2), Assert.Single(shown.Items, i => i.Subject == "Déjeuner.").Left);

        // Une page téléchargée mais pas encore lue ne dit rien de plus.
        fixture.Clock.Now = fixture.Clock.Now.AddDays(1);
        await DeliverAsync(Line("10h00", "Un autre jour."), read: false);
        shown = (await Meetings.ReadAsync(db, presidency, "org", Meetings.Diaries, 1, 50, default))!;
        Assert.Equal(new DateOnly(2026, 12, 2), Assert.Single(shown.Items, i => i.Left is not null).Left);

        async Task DeliverAsync(string lines, bool read = true)
        {
            fixture.Web.Pages[page] = $"<div id=\"d-170515\"><ul>{lines}{string.Concat(Enumerable.Range(1, 40).Select(i => Line($"15h{i:00}", $"Réunion {i}.")))}</ul></div></section>";
            var source = new Agendas();
            Assert.Null(Assert.Single(await fixture.FetchAsync(true, source)).Error);
            if (!read)
                return;
            Assert.Null(Assert.Single(await fixture.ReadAsync(source)).Error);
            await fixture.BuildAsync();
        }

        static string Line(string hour, string subject) => $"<li><div class=\"list-table__content\"><span class=\"list-table__hour\">{hour}</span><div class=\"m-b-n\">{subject}</div></div></li>";
    }

    private static Row[] Read(string file, string extract)
    {
        using var content = new MemoryStream(Extrait.Bytes(extract));
        return [.. new Agendas().Read(content, new(file, "https://exemple.test", new(2026, 12, 28)))];
    }
}
