using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class BercyBiographyReadingTests
{
    private const string Name = "Alice Martin";
    private const string Heading = "Nomination de " + Name;
    private const string Announcement = Name + " est nommée directrice des Archives. Décision du 1er juin 2026.";
    private const string Designation = "La direction générale des Archives (DGA) assure la conservation des fonds.";
    private const string Entry = "Elle prendra ses fonctions le 2 juillet 2026.";
    private static readonly DateTimeOffset JulyInParis = new(2026, 7, 1, 22, 0, 0, TimeSpan.Zero);

    [Fact]
    public void UsesTheEffectiveDayInParisAndTheOriginalParagraphCoordinates()
    {
        var notice = Notice();
        var result = BercyBiographyReading.Read(Response(notice, "none", "2026-07-02"), notice, null, JulyInParis);

        Assert.NotNull(result);
        var position = Assert.Single(result.Positions);
        Assert.Equal("bercy-nomination-42", result.Id);
        Assert.Equal("nomination", position.Id);
        Assert.Equal("2026-07-02", position.StartsAt);
        Assert.Equal("paragraphes 3, 9, 15", position.Locator);
        Assert.Equal("RSS, item 42, content:encoded, paragraphe 9", position.OrganizationLocator);
        Assert.Equal(notice.Document.Sha256, result.EvidenceSha256);

        var earlier = BercyBiographyReading.Read(Response(notice, "none", "2026-07-02"), notice, null, JulyInParis.AddMinutes(-1));
        Assert.NotNull(earlier);
        Assert.Empty(earlier.Positions);
        Assert.Equal(position, earlier.PlannedPosition);

        var outsideScope = notice with { Paragraphs = [notice.Paragraphs[0], notice.Paragraphs[2]] };
        Assert.Throws<InvalidDataException>(() =>
            BercyBiographyReading.Read(Response(notice, "none", "2026-07-02"), outsideScope, null, JulyInParis));
    }

    [Fact]
    public void PreservesPriorCoordinatesAndKeepsACorrectedDateUnknown()
    {
        var notice = Notice();
        var position = new BiographyPosition("nomination", "historic-organization", "Archives", "Organisme",
            "directrice", "unknown", "2026-07-02", null, "Paragraphe de nomination du communiqué");
        const string historicalIdentityLocator = "RSS, item 42, content:encoded, paragraphe 3";
        var prior = new BercyPriorAppointment("Alice", "Martin", notice.Document.Sha256, position, historicalIdentityLocator);
        var retained = BercyBiographyReading.Read(Response(notice, "retained", "2026-07-02"), notice, prior, JulyInParis);
        Assert.NotNull(retained);
        Assert.Equal(position, Assert.Single(retained.Positions));
        Assert.Equal(historicalIdentityLocator, retained.IdentityLocator);
        Assert.Throws<InvalidDataException>(() =>
            BercyBiographyReading.Read(Response(notice, "retained", "2026-07-01"), notice, prior, JulyInParis));

        var amended = notice with
        {
            Document = notice.Document with { Sha256 = new string('b', 64) },
            Paragraphs = [notice.Paragraphs[0], notice.Paragraphs[1], new(15, "Rectificatif : la date de prise de fonction reste à fixer.")]
        };
        var corrected = BercyBiographyReading.Read(Response(amended, "corrected", null), amended, prior, JulyInParis);
        Assert.NotNull(corrected);
        Assert.Empty(corrected.Positions);
        Assert.NotNull(corrected.PlannedPosition);
        Assert.Null(corrected.PlannedPosition.StartsAt);
        Assert.Equal(position.OrganizationId, corrected.PlannedPosition.OrganizationId);
    }

    [Fact]
    public void RequiresLiteralEvidenceForTheRoleOrganizationAndEffectiveDay()
    {
        var notice = Notice();
        Assert.Throws<InvalidDataException>(() => BercyBiographyReading.Read(
            Response(notice, "none", "2026-07-02", title: "présidente"), notice, null, JulyInParis));
        Assert.Throws<InvalidDataException>(() => BercyBiographyReading.Read(
            Response(notice, "none", "2026-07-02", organization: "direction générale des Mines"), notice, null, JulyInParis));
        Assert.Throws<InvalidDataException>(() => BercyBiographyReading.Read(
            Response(notice, "none", "2026-07-02", dateProofs: []), notice, null, JulyInParis));
    }

    [Fact]
    public void AcceptsCaseAndTypographicVariantsOfQuotedLabels()
    {
        const string designation = "Direction générale de l'Archive";
        var notice = Notice();
        notice = notice with { Paragraphs = [notice.Paragraphs[0], new(9, designation), notice.Paragraphs[2]] };

        var response = Response(notice, "none", "2026-07-02", title: "DIRECTRICE",
            organization: "Direction générale  de l’Archive", organizationQuote: designation);
        var position = Assert.Single(BercyBiographyReading.Read(response, notice, null, JulyInParis)!.Positions);

        Assert.Equal(designation, position.OrganizationName);
    }

    [Theory]
    [InlineData("Elle prendra ses fonctions le 2 juillet.", "2 juillet", true)]
    [InlineData("Elle prendra ses fonctions le 2026-07-02.", "2026-07-02", true)]
    [InlineData("Elle prendra ses fonctions le 2 juillet 2025.", "2 juillet", false)]
    public void VerifiesAnExactDayWithTheYearInContext(string published, string quote, bool documented)
    {
        var notice = Notice();
        notice = notice with { Paragraphs = [notice.Paragraphs[0], notice.Paragraphs[1], new(15, published)] };
        var response = Response(notice, "none", "2026-07-02", dateProofs: [(15, quote), (3, "1er juin 2026")]);

        if (documented)
            Assert.Single(BercyBiographyReading.Read(response, notice, null, JulyInParis)!.Positions);
        else
            Assert.Throws<InvalidDataException>(() => BercyBiographyReading.Read(response, notice, null, JulyInParis));
    }

    [Theory]
    [InlineData("company", false)]
    [InlineData("election", false)]
    [InlineData("vacancy", false)]
    [InlineData("insufficient", true)]
    public void ExcludesOtherItemsAndDefersInsufficientEvidence(string classification, bool rejectsEdition)
    {
        var notice = Notice();
        var output = Envelope(new
        {
            id = notice.Document.ExternalId, sha256 = notice.Document.Sha256, classification,
            continuity = "none", organization_changed = false, appointment = (object?)null
        });

        if (rejectsEdition)
            Assert.Throws<InvalidDataException>(() => BercyBiographyReading.Read(output, notice, null, JulyInParis));
        else
            Assert.Null(BercyBiographyReading.Read(output, notice, null, JulyInParis));
    }

    private static BercyBiographyNotice Notice() => new(
        new SourceDocument("edition", BercyBiographyConnector.Producer, "Communiqués", "42",
            "https://presse.economie.gouv.fr/annonce-42/", Heading, "2026-06-02T00:00:00Z", "2026-06-01", "42", "", new string('a', 64)),
        [new(3, Announcement), new(9, Designation), new(15, Entry)]);

    private static string Response(BercyBiographyNotice notice, string continuity, string? effectiveDate,
        string title = "directrice", string organization = "direction générale des Archives",
        (int Number, string Excerpt)[]? dateProofs = null, string organizationQuote = Designation)
    {
        dateProofs ??= effectiveDate?.Length == 10 ? [(15, Entry)] : [];
        var proofs = notice.Paragraphs.Where(paragraph => paragraph.Number != 9)
            .Select(paragraph => new { number = paragraph.Number, excerpt = paragraph.Text });
        return Envelope(new
        {
            id = notice.Document.ExternalId, sha256 = notice.Document.Sha256, classification = "administrative",
            continuity, organization_changed = false,
            appointment = new
            {
                given_name = "Alice", family_name = "Martin", identity_proof = new { number = 0, excerpt = Name },
                title, organization,
                organization_proof = new { number = 9, excerpt = organizationQuote },
                decision_date = "2026-06-01", effective_date = effectiveDate,
                effective_date_proofs = dateProofs.Select(proof => new { number = proof.Number, excerpt = proof.Excerpt }),
                proofs
            }
        });
    }

    private static string Envelope(object body) => JsonSerializer.Serialize(new
    {
        status = "completed",
        output = new[] { new { type = "message", role = "assistant", status = "completed",
            content = new[] { new { type = "output_text", text = JsonSerializer.Serialize(body) } } } }
    });
}
