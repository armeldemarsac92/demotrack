using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class EcologieBiographyReadingTests
{
    [Fact]
    public void Acronym_evidence_preserves_the_original_role_locator_and_id()
    {
        const string section = "Parcours professionnel";
        var prior = new BiographyPosition("qualified-role", "qualified-employer", "Agence des marais", "Organisme",
            "Directrice", "unknown", "2020", "2024", $"{section}, élément 2, proposition 1")
        {
            OrganizationAcronym = "AM",
            OrganizationAcronymLocator = $"{section}, élément 1"
        };
        var notice = new EcologieBiographyConnector.Notice("notice-id", "Camille", "Tisserand",
            new SourceDocument("edition-id", EcologieBiographyConnector.Producer, "Biographies", "notice-test",
                "https://www.ecologie.gouv.fr/notice-test", "Notice officielle", "2026-01-02T00:00:00Z",
                "2026-01-01", "notice-test", EcologieBiographyConnector.License, new string('a', 64)),
            "2026-01-02", section, ["Agence des marais (AM)", "Directrice à l’AM de 2020 à 2024", "Présidente à l’Agence des marais"]);
        var input = new EcologieBiographyCase(notice, [1, 2, 3], [prior]);
        const string answer = """
            {"cases":[{"id":"notice-test","continuity":[{"reference":1,"status":"retained","proofs":[
                {"item":1,"excerpt":"Agence des marais (AM)"},
                {"item":2,"excerpt":"Directrice à l’AM de 2020 à 2024"}]}],
                "positions":[{"item":3,"title":"Présidente","organization":"Agence des marais","start":null,"end":null,
                    "excerpt":"Présidente à l’Agence des marais","organization_type":"Organisme public","sector":"public",
                    "kind":"management"}]}]}
            """;

        var positions = Assert.Single(EcologieBiographyReading.Read(Response(answer), [input])).Positions;

        Assert.Equal(2, positions.Count);
        Assert.Equal(prior with { Excerpt = "Agence des marais (AM)\nDirectrice à l’AM de 2020 à 2024" }, positions[0]);
        Assert.Equal(prior.OrganizationId, positions[1].OrganizationId);
        Assert.Equal(prior.Sector, positions[1].Sector);
        var outsideScope = input with { ApprovedItems = [2] };
        Assert.Throws<InvalidDataException>(() => EcologieBiographyReading.Read(Response(answer), [outsideScope]));
    }

    private static string Response(string body) => JsonSerializer.Serialize(new
    {
        status = "completed",
        output = new[] { new { type = "message", role = "assistant", status = "completed",
            content = new[] { new { type = "output_text", text = body } } } }
    });
}
