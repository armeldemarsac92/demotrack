using System.Net;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class EthicsConnectorTests
{
    private const string Number = "2024-56";
    private const string Reference = "https://www.hatvp.fr/wordpress/wp-content/uploads/2024/03/2024-56.pdf";
    private const string Mobility = "Reconversion professionnelle (resp.)";
    private const string NominalKeywords = """<span class="uppercase">d’Aubigné</span> Anne-Marie Claire""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SupportedLayoutsPreserveCatalogueIdentity(bool compact)
    {
        var opinion = Assert.Single(await ReadAsync(Catalogue(compact, Row(compact, NominalKeywords))));
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Reference)));

        Assert.Equal($"ethics:{Number}:{hash}", opinion.Id);
        Assert.Equal("Tableau des délibérations et avis, référence 2024-56 du 2024-03-05", opinion.Locator);
        Assert.Equal(Reference, opinion.ReferenceUrl);
        Assert.Equal(Mobility, opinion.Category);
        Assert.Equal("Compatibilité", opinion.Outcome);
        Assert.Equal("in_extenso", opinion.PublicationFormat);
        Assert.Equal("Anne-Marie Claire d’Aubigné", opinion.NominalSubjectName);
    }

    [Theory]
    [InlineData("""<span class="uppercase">Dupont</span> Anne Marie""", "(résumé)", Mobility, "summary")]
    [InlineData("""<span class="uppercase">Dupont</span> Anne Marie""", "", Mobility, null)]
    [InlineData("""<span class="uppercase">Dupont</span> Anne Marie""", "(in extenso) (résumé)", Mobility, null)]
    [InlineData("""<span class="uppercase">Dupont</span> Anne Marie""", "(in extenso)", "Prénomination", "in_extenso")]
    [InlineData("Anne Marie Dupont", "(in   extenso)", Mobility, "in_extenso")]
    [InlineData("""<span class="uppercase">Dupont</span>""", "(in extenso)", Mobility, "in_extenso")]
    [InlineData("""<span class="uppercase">Dupont</span> Anne, directrice du cabinet""", "(in extenso)", Mobility, "in_extenso")]
    [InlineData("""<span class="uppercase">SOCIÉTÉ</span> Acme""", "(in extenso)", Mobility, "in_extenso")]
    [InlineData("""<span class="uppercase">Dupont</span> Anne <span class="uppercase">Durand</span>""",
        "(in extenso)", Mobility, "in_extenso")]
    public async Task IneligibleNominalHintsLeaveTheOpinionUsable(string keywords, string format, string category,
        string? expectedFormat)
    {
        var opinion = Assert.Single(await ReadAsync(Catalogue(true, Row(true, keywords, format, category))));

        Assert.Null(opinion.NominalSubjectName);
        Assert.Equal(expectedFormat, opinion.PublicationFormat);
        Assert.Equal(Reference, opinion.ReferenceUrl);
    }

    [Theory]
    [InlineData("mixed")]
    [InlineData("missing group")]
    [InlineData("visible empty cell")]
    [InlineData("wrong headings")]
    public async Task CompactTableRejectsChangedStructure(string variation)
    {
        var row = Row(true, NominalKeywords);
        var html = variation switch
        {
            "mixed" => Catalogue(true, row, Row(false, NominalKeywords)),
            "missing group" => Catalogue(true, row.Replace(Group("Compatibilité"), "", StringComparison.Ordinal)),
            "visible empty cell" => Catalogue(true, row.Replace(" style=\"display:none;\"", "", StringComparison.Ordinal)),
            "wrong headings" => Catalogue(true, row).Replace("Mots-clés", "Autre", StringComparison.Ordinal),
            _ => throw new ArgumentOutOfRangeException(nameof(variation))
        };

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(html));
    }

    [Theory]
    [InlineData("2024/02/30", Reference)]
    [InlineData("2024/03/05", "http://www.hatvp.fr/wordpress/wp-content/uploads/2024/03/2024-56.pdf")]
    [InlineData("2024/03/05", Reference + "?tracking=1")]
    public async Task CompactTableStillSkipsInvalidDatesAndReferences(string date, string reference)
    {
        var invalid = Row(true, NominalKeywords, date: date, reference: reference, number: "2024-57");
        var opinion = Assert.Single(await ReadAsync(Catalogue(true, invalid, Row(true, NominalKeywords))));

        Assert.Equal(Number, opinion.Number);
    }

    [Fact]
    public async Task NominalKeywordsAcceptASpaceAfterTheFamilyParticle()
    {
        const string keywords = """<span class="uppercase">Martin d Aubigné</span> Anne""";
        var opinion = Assert.Single(await ReadAsync(Catalogue(true, Row(true, keywords))));

        Assert.Equal("Anne Martin d Aubigné", opinion.NominalSubjectName);
    }

    [Fact]
    public async Task PublicationFormatAndNominalHintRequireAnUnambiguousPdfLink()
    {
        var otherReference = Reference.Replace(".pdf", "-suite.pdf", StringComparison.Ordinal);
        var row = Row(true, NominalKeywords).Replace("</a>", $"""</a><a href="{otherReference}">PDF</a>""",
            StringComparison.Ordinal);
        var opinion = Assert.Single(await ReadAsync(Catalogue(true, row)));

        Assert.Equal(Reference, opinion.ReferenceUrl);
        Assert.Null(opinion.PublicationFormat);
        Assert.Null(opinion.NominalSubjectName);
    }

    [Fact]
    public async Task MultiplePublicationMarkersLeaveTheFormatUnknown()
    {
        const string marker = """<span class="formatDelib">(in extenso)</span>""";
        var row = Row(true, NominalKeywords).Replace(marker, marker + marker, StringComparison.Ordinal);
        var opinion = Assert.Single(await ReadAsync(Catalogue(true, row)));

        Assert.Null(opinion.PublicationFormat);
        Assert.Null(opinion.NominalSubjectName);
    }

    [Fact]
    public async Task DuplicateIdentityPreservesExistingMetadataPolicy()
    {
        var row = Row(true, NominalKeywords);
        var otherReference = Reference.Replace(".pdf", "-resume.pdf", StringComparison.Ordinal);
        var summary = Row(true, "Texte non nominal", "(résumé)", reference: otherReference);
        var differingHint = Row(true, """<span class="uppercase">Dupont</span> Anne""");

        var opinions = await ReadAsync(Catalogue(true, row, row, differingHint, summary));

        Assert.Equal(2, opinions.Count);
        Assert.All(opinions, opinion => Assert.Null(opinion.NominalSubjectName));
        Assert.Equal("in_extenso", Assert.Single(opinions, opinion => opinion.ReferenceUrl == Reference).PublicationFormat);
        Assert.Equal("summary", Assert.Single(opinions, opinion => opinion.ReferenceUrl == otherReference).PublicationFormat);

        var conflictingFormat = Row(true, NominalKeywords, "(résumé)");
        var conflicted = Assert.Single(await ReadAsync(Catalogue(true, row, conflictingFormat, row)));
        Assert.Null(conflicted.PublicationFormat);
        Assert.Null(conflicted.NominalSubjectName);

        var conflictingDate = Row(true, NominalKeywords, date: "2024/03/06");
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(Catalogue(true, row, conflictingDate)));
    }

    private static Task<IReadOnlyList<EthicsOpinion>> ReadAsync(string html) =>
        new EthicsConnector(new CatalogueResponse(html), TimeProvider.System).ReadAsync(CancellationToken.None);

    private static string Catalogue(bool compact, params string[] rows)
    {
        var heading = compact
            ? CompactCells("th", "Date", "N° de délibération", "Type de document", "Mots-clés", "Sens de l'avis")
            : "<th>Type de document</th><th>N° de délibération</th><th>Date</th><th>Mots-clés</th><th>Sens de l'avis</th>";
        return $"""<table id="table-deliberations"><thead><tr>{heading}</tr></thead><tbody>{string.Concat(rows)}</tbody></table>""";
    }

    private static string Row(bool compact, string keywords, string format = "(in extenso)", string category = Mobility,
        string date = "2024/03/05", string reference = Reference, string number = Number)
    {
        var formatTag = compact ? "span" : "div";
        var formatMarker = format.Length == 0 ? "" : $"""<{formatTag} class="formatDelib">{format}</{formatTag}>""";
        var deliberation = $"""<a href="{reference}">{number}</a>{formatMarker}""";
        var cells = compact
            ? CompactCells("td", date, deliberation, category, keywords, "Compatibilité")
            : $"<td>{category}</td><td>{deliberation}</td><td>{date}</td><td>{keywords}</td><td>Compatibilité</td>";
        return $"<tr>{cells}</tr>";
    }

    private static string CompactCells(string tag, string date, string number, string type, string keywords, string outcome) =>
        $"""<{tag}><br>{Group(date, number)}<br>{Group(type)}<br>{Group(keywords)}<br>{Group(outcome)}</{tag}><{tag} style="display:none;"></{tag}>""";

    private static string Group(params string[] values)
    {
        var columns = string.Concat(values.Select(value => $"""<div class="col">{value}</div>"""));
        return $"""<div class="row">{columns}</div>""";
    }

    private sealed class CatalogueResponse(string html) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(html, Encoding.UTF8, "text/html")
            });
    }
}
