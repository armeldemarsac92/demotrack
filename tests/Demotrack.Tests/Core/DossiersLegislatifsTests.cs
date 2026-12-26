using System.Text.Json;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class DossiersLegislatifsTests
{
    private static readonly Row[] Rows = [.. new DossiersLegislatifs().Read(Extrait.ZipFolder("dossiers"), new("17", "https://exemple.test", new(2026, 12, 24)))];
    private static readonly Activity Bill = Rows.OfType<Activity>().Single(a => a.Kind == DossiersLegislatifs.Kind);
    private static readonly Activity[] Steps = [.. Rows.OfType<Activity>().Where(a => a.Kind == DossiersLegislatifs.Step)];

    [Fact]
    public void ALawIsFollowedFromItsFilingToItsPromulgation()
    {
        Assert.Equal(("DLR5L16N49176", new DateOnly(2023, 12, 28), new DateOnly(2025, 4, 28), "2025-379"), (Bill.Key, Bill.Starts!.Value, Bill.Ends!.Value, Bill.Details["loi"]));
        Assert.Equal("ppl23-235", Bill.Details[DossiersLegislatifs.Senate]);
        Assert.All(Steps, s => Assert.Same(Bill, s.Parent));
        Assert.Equal(["Sénat", "Assemblée nationale"], Steps.Where(s => s.Title == "Décision" && s.Details["stade"] == "1ère lecture").Select(s => s.Details["chambre"]));
        Assert.Equal("Promulgation d'une loi", Steps[^1].Title);
        var final = Assert.Single(Steps, s => s.Details.ContainsKey("scrutins"));
        Assert.Equal(("VTANR5L17V1041", "Assemblée nationale"), (final.Details["scrutins"], final.Details["chambre"]));
        Assert.StartsWith("https://www.conseil-constitutionnel.fr/", Assert.Single(Steps, s => s.Status == "Partiellement conforme").Details["page"].Replace("http:", "https:", StringComparison.Ordinal));
        // Les réunions et les séances ne sont pas des étapes.
        Assert.DoesNotContain(Steps, s => s.Title.StartsWith("Réunion", StringComparison.Ordinal) || s.Title.StartsWith("Discussion", StringComparison.Ordinal));
    }

    [Fact]
    public void TheSponsorAndTheRapporteursOfBothChambersAreKnownByTheirOfficialNumber()
    {
        var parts = Rows.OfType<Participation>().ToArray();
        Assert.Equal("PA775292", Assert.Single(parts, p => p.Role == DossiersLegislatifs.Sponsor).Person!.Key);
        Assert.Equal(["PA775178", "PA721296", "PA721296", "PA775178"], parts.Where(p => p.Role == DossiersLegislatifs.Rapporteur).Select(p => p.Person!.Key));
        Assert.All(parts, p => Assert.Equal(new Identifier("assemblee", p.Person!.Key), Assert.Single(p.Person.Identifiers)));
        // Une nomination sans date publiée reste sans date.
        Assert.Contains(Steps, s => s.Title == "Nomination de rapporteur" && s.Starts is null);
    }

    [Fact]
    public void AFolderThatIsNotALawIsRefused() => Assert.Equal("dossier qui n'est pas un texte de loi", Assert.Single(Rows.OfType<Rejection>()).Reason);

    // Une étape de plus fait une nouvelle version du dossier, qui remplace l'ancienne et ses étapes.
    [Fact]
    public void AChangedStepChangesTheFolder()
    {
        var edited = new DossiersLegislatifs().Read(Extrait.ZipFolder("dossiers", text => text.Replace("\"Partiellement conforme\"", "\"Conforme\"", StringComparison.Ordinal)), new("17", "https://exemple.test", new(2026, 12, 25)));
        Assert.NotEqual(Bill.Id("x"), edited.OfType<Activity>().Single(a => a.Kind == DossiersLegislatifs.Kind).Id("x"));
    }

    [Fact]
    public void EveryLocatorOpensItsPlaceInTheSourceFile() => Assert.All(Steps, step =>
    {
        var (file, pointer) = (step.Locator.Split('#')[0], step.Locator.Split('#')[1]);
        using var json = JsonDocument.Parse(Extrait.Bytes($"dossiers/{file}"));
        var found = pointer.Split('/').Skip(1).Aggregate(json.RootElement, (element, part) => int.TryParse(part, out var index) ? element[index] : element.GetProperty(part));
        Assert.Equal(step.Key, found.GetProperty("uid").GetString());
    });
}
