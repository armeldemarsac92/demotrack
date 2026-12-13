using System.Net;
using System.Text;
using System.Text.Json;
using Demotrack.Canonical;
using Xunit;

namespace Demotrack.Tests;

public sealed class SenatHearingObservationsTests
{
    private const string Selector = "/rap/l25-520/l25-5207.html";
    private const string CoverUrl = "https://www.senat.fr/rap/l25-520/l25-520.html";
    private const string AppendixUrl = "https://www.senat.fr" + Selector;
    private const string CatalogueUrl = "https://www.senat.fr/rapports/derniers-rapports.html";
    private const string NoticePath = "/notice-rapport/2025/l25-520-notice.html";
    private const string NoticeUrl = "https://www.senat.fr" + NoticePath;
    private const string Heading = "LISTE DES PERSONNES ENTENDUES";
    private const string DatedHeading = "LISTE DES PERSONNES AUDITIONNÉES";
    private const string Standalone = """
        <p><strong>Agence des conventions (ADC)</strong></p>
        <p>-&nbsp;Mme&nbsp;Sarah D’ARCI, cheffe du bureau des conventions&nbsp;;</p>
        <p>- Mme Alice MARTIN, directrice générale de 2010 à 2018.</p>
        <p>- M. Julien MOREL, directeur de Société Tiers.</p>
        <p><strong>Table ronde des établissements</strong></p>
        <p>- Mme Alice ROBERT, présidente.</p>
        <h2>Autre section</h2>
        <p><strong>Groupe fictif</strong></p><p>- M. Marc DUPONT, directeur.</p>
        """;

    [Fact]
    public void AnalysisBindsTheOrganizationToItsOwnParagraph()
    {
        var depositedOn = new DateOnly(2026, 3, 5);
        var hearingOn = new DateOnly(2026, 2, 17);
        var document = new ObservationDocument("l25-520:hearings", "responses:2", "Sénat", "Rapport de qualification",
            AppendixUrl, "Conditions de reproduction du Sénat", TimeProvider.System.GetUtcNow(), null, new string('a', 64));
        var source = new SenateHearingAnalysisDocument(document, new Uri(CoverUrl), new Uri(AppendixUrl + "#toc11"), depositedOn,
            [new(1, "Séance du mardi 17 février 2026"), new(2, "Agence des conventions"),
             new(3, "Mme Sarah D’ARCI, cheffe du bureau des conventions.")]);
        var reading = new SenateHearingReading("Sarah D’ARCI", "Agence des conventions", "cheffe du bureau des conventions",
            hearingOn, 1, 3, OrganizationParagraph: 2);

        var snapshot = SenatHearingObservations.BuildAnalysisSnapshot(source, [reading]);

        var position = Assert.Single(snapshot.Observations.OfType<PositionObservation>());
        Assert.EndsWith("/ date au paragraphe 1 / organisme au paragraphe 2", position.Evidence.Locator);
        Assert.Equal(hearingOn, position.AffiliationHearingOn);
        Assert.Null(position.EffectiveFrom);
        var copied = SenatHearingObservations.BuildAnalysisSnapshot(source, [reading with { Organization = null }]);
        var copiedPosition = Assert.Single(copied.Observations.OfType<PositionObservation>());
        Assert.Equal(position.Evidence.ExternalId, copiedPosition.Evidence.ExternalId);
        Assert.Equal(position.Evidence.Locator, copiedPosition.Evidence.Locator);
        Assert.Equal("Agence des conventions", copiedPosition.AffiliationOrganizationLabel);
        Assert.Throws<InvalidDataException>(() => SenatHearingObservations.BuildAnalysisSnapshot(source,
            [reading with { Organization = null, OrganizationParagraph = reading.RoleParagraph }]));
        Assert.Throws<InvalidDataException>(() => SenatHearingObservations.BuildAnalysisSnapshot(source,
            [reading with { OrganizationParagraph = 4 }]));
        Assert.Throws<InvalidDataException>(() => SenatHearingObservations.BuildAnalysisSnapshot(source,
            [reading with { DateParagraph = 0 }]));
        Assert.Throws<InvalidDataException>(() => SenatHearingObservations.BuildAnalysisSnapshot(source,
            [reading with { HearingOn = default }]));
        Assert.Throws<InvalidDataException>(() => SenatHearingObservations.BuildAnalysisSnapshot(source,
            [reading with { Role = " " }]));
    }

    [Fact]
    public void UndatedResponseKeepsTheProofAndIdentitiesOfTheDatedAffiliation()
    {
        var source = AnalysisSource();
        var undated = AnalysisResponse(null, [null, 3, 2], includeUnaffiliatedWitness: true);
        var dated = AnalysisResponse("2026-02-17", [1, 3, 2]);

        var snapshot = Assert.IsType<ObservationSnapshot>(ReadAnalysisResponse(source, undated));
        var legacy = Assert.IsType<ObservationSnapshot>(ReadAnalysisResponse(source, dated, "1"));
        Assert.Null(ReadAnalysisResponse(source, undated, "1"));
        Assert.Null(ReadAnalysisResponse(source, AnalysisResponse(null, [null, 3])));

        Assert.Equal(legacy.Observations.Select(item => item.Evidence.ExternalId),
            snapshot.Observations.Select(item => item.Evidence.ExternalId));
        var position = Assert.Single(snapshot.Observations.OfType<PositionObservation>());
        Assert.Equal(AffiliationIdentityRole.Mention, position.AffiliationIdentityRole);
        Assert.Equal("Agence des conventions", position.AffiliationOrganizationLabel);
        Assert.Equal("cheffe du bureau des conventions", position.Title);
        Assert.Equal(source.DepositedOn, position.Evidence.ObservedOn);
        Assert.Null(position.AffiliationHearingOn);
        Assert.Null(position.EffectiveFrom);
        Assert.Null(position.EffectiveTo);
        Assert.Equal($"{AppendixUrl}#toc11 / dépôt du 2026-03-05 / paragraphe 3 / organisme au paragraphe 2",
            position.Evidence.Locator);
    }

    [Fact]
    public void UndatedResponseAcceptsTheInlineOrganizationWithoutAThirdAnchor()
    {
        var source = AnalysisSource();
        var response = AnalysisResponse(null, [null, 3], "Agence des conventions");

        var snapshot = Assert.IsType<ObservationSnapshot>(ReadAnalysisResponse(source, response));

        var position = Assert.Single(snapshot.Observations.OfType<PositionObservation>());
        Assert.Equal("Agence des conventions", position.AffiliationOrganizationLabel);
        Assert.Equal($"{AppendixUrl}#toc11 / dépôt du 2026-03-05 / paragraphe 3", position.Evidence.Locator);
    }

    [Theory]
    [InlineData("2026-03-05", null, 3, 2, null)]
    [InlineData(null, 1, 3, 2, null)]
    [InlineData(null, null, null, 2, null)]
    [InlineData(null, null, 3, null, "Agence des conventions")]
    [InlineData(null, null, 3, 4, "Agence des conventions")]
    [InlineData(null, null, 3, 3, null)]
    [InlineData(null, null, 3, 2, "Agence fictive")]
    public void UndatedResponseRequiresPairedDateFieldsAndLiteralProof(string? hearingOn, int? dateParagraph,
        int? roleParagraph, int? organizationParagraph, string? organization)
    {
        var response = AnalysisResponse(hearingOn, [dateParagraph, roleParagraph, organizationParagraph], organization);

        Assert.Null(ReadAnalysisResponse(AnalysisSource(), response));
    }

    private static async Task<ObservationSnapshot> ReadManualSnapshotAsync(SenatHearingObservations source) =>
        Assert.IsType<ObservationSnapshot>((await source.ReadManualReportAsync(Selector, null, CancellationToken.None)).Snapshot);

    private static SenateHearingAnalysisDocument AnalysisSource() => new(
        new ObservationDocument("l25-520:hearings", "responses:2", "Sénat", "Rapport de qualification", AppendixUrl,
            "Conditions de reproduction du Sénat", TimeProvider.System.GetUtcNow(), null, new string('a', 64)),
        new Uri(CoverUrl), new Uri(AppendixUrl + "#toc11"), new DateOnly(2026, 3, 5),
        [new(1, "Séance du mardi 17 février 2026"), new(2, "Agence des conventions"),
         new(3, "Mme Sarah D’ARCI, cheffe du bureau des conventions (Agence des conventions).")]);

    private static string AnalysisResponse(string? hearingOn, int?[] paragraphs, string? organization = null,
        bool includeUnaffiliatedWitness = false)
    {
        var affiliation = new { person = "Sarah D’ARCI", organization, role = "cheffe du bureau des conventions", hearing_on = hearingOn, paragraphs };
        var reading = JsonSerializer.Serialize(new
        {
            affiliations = includeUnaffiliatedWitness
                ? new[] { affiliation, affiliation with { organization = null, paragraphs = [null, 3] } }
                : new[] { affiliation }
        });
        return JsonSerializer.Serialize(new
        {
            status = "completed",
            output = new[]
            {
                new { type = "message", role = "assistant", status = "completed", content = new[] { new { type = "output_text", text = reading } } }
            }
        });
    }

    private static ObservationSnapshot? ReadAnalysisResponse(SenateHearingAnalysisDocument source, string response,
        string schemaVersion = "2") => SenateHearingAnalysisEnrichment.ReadResponseSnapshot(source, response,
            SenateHearingAnalysisEnrichment.VerbatimOrganizationContract, schemaVersion);

    [Fact]
    public async Task MapsTheDateAndExactWitnessFromTheAnnexNamedInTheOfficialContents()
    {
        var source = new SenatHearingObservations(new Pages(Heading, Standalone), TimeProvider.System);

        var snapshot = await ReadManualSnapshotAsync(source);

        var person = Assert.Single(snapshot.Observations.OfType<PersonObservation>());
        var organization = Assert.Single(snapshot.Observations.OfType<OrganizationObservation>());
        var position = Assert.Single(snapshot.Observations.OfType<PositionObservation>());
        var date = new DateOnly(2026, 3, 5);
        Assert.Equal("Sarah D’ARCI", person.FamilyName);
        Assert.Equal("Agence des conventions (ADC)", organization.DisplayName);
        Assert.Equal("cheffe du bureau des conventions", position.Title);
        Assert.Equal("l25-520:hearings", snapshot.PublicationScope);
        Assert.Equal([AppendixUrl, CoverUrl], Assert.IsType<string[]>(snapshot.DocumentWithdrawalAliases));
        Assert.True(snapshot.TrackDocumentCorrections);
        Assert.Equal("rules:6:2026-03-05", snapshot.Document.Version);
        Assert.Null(snapshot.Document.PublishedOn);
        Assert.Equal(date, position.Evidence.ObservedOn);
        Assert.Null(position.SourcePublishedOn);
        Assert.Null(position.AffiliationHearingOn);
        Assert.Equal(AffiliationIdentityRole.Mention, position.AffiliationIdentityRole);
        Assert.Equal("unknown", position.TemporalStatus);
        Assert.Null(position.EffectiveFrom);
        Assert.Null(position.EffectiveTo);
        Assert.Equal($"{AppendixUrl}#toc11 / dépôt du 2026-03-05 / paragraphe 2", position.Evidence.Locator);
        Assert.All(snapshot.Observations, observation =>
        {
            Assert.True(observation.Evidence.IsPublic);
            Assert.Equal([new ObservationWithdrawalKey("document", AppendixUrl), new("document", CoverUrl)],
                Assert.IsType<ObservationWithdrawalKey[]>(observation.Evidence.WithdrawalKeys));
        });
    }

    [Fact]
    public async Task MapsStructuredInlineWitnessesThroughTheStartOfWrittenContributions()
    {
        const string heading = Heading + "<br>ET DES CONTRIBUTIONS ÉCRITES";
        const string body = """
            <p class="sh_center">PERSONNES ENTENDUES</p>
            <p><u>Mardi 17 février 2026</u></p>
            <p><em>- Agence des conventions (ADC)&nbsp;: </em><strong>MM. Paul LENOIR</strong>,
            directeur général, <strong>Hugo MAILLET</strong>, responsable des affaires publiques, et
            <strong>Mme Anne MARTIN</strong>, juriste en droit de l'environnement.</p>
            <p><em>- Audition commune de plusieurs organismes&nbsp;: </em><strong>Mme Alice ROBERT</strong>, présidente.</p>
            <p class="sh_center">-<br>Contribution écrite -</p>
            <p><em>- Fédération des conventions&nbsp;: </em><strong>M. Max MARTIN</strong>, directeur général.</p>
            """;
        var source = new SenatHearingObservations(new Pages(heading, body), TimeProvider.System);

        var snapshot = await ReadManualSnapshotAsync(source);

        Assert.Equal(3, snapshot.Received);
        Assert.Single(snapshot.Observations.OfType<OrganizationObservation>());
        Assert.Equal(["Paul LENOIR", "Hugo MAILLET", "Anne MARTIN"],
            snapshot.Observations.OfType<PersonObservation>().Select(person => person.FamilyName));
        var positions = snapshot.Observations.OfType<PositionObservation>().ToArray();
        Assert.Equal(["directeur général", "responsable des affaires publiques", "juriste en droit de l'environnement"],
            positions.Select(position => position.Title));
        Assert.Equal(["professional_affiliation", "institutional_relations", "professional_affiliation"],
            positions.Select(position => position.PositionKind));
        Assert.All(positions, position =>
        {
            Assert.Equal(new DateOnly(2026, 2, 17), position.AffiliationHearingOn);
            Assert.Equal(new DateOnly(2026, 3, 5), position.Evidence.ObservedOn);
            Assert.Equal($"{AppendixUrl}#toc11 / dépôt du 2026-03-05 / paragraphe 3 / audition du 2026-02-17",
                position.Evidence.Locator);
        });
    }

    [Fact]
    public async Task MapsInlineWitnessesSeparatedByAFormattedSpaceAndConjunction()
    {
        const string body = """
            <p><u>Mardi 17 février 2026</u></p>
            <p><em>- Agence des conventions&nbsp;:</em><strong>M. Paul LENOIR</strong>, président<strong> </strong>et
            <strong>Mme Anne MARTIN</strong>, chargée des affaires publiques.</p>
            <p><em>- Fédération des conventions&nbsp;:</em><strong>M. Hugo MAILLET</strong>, directeur<strong> </strong>a expliqué le projet à
            <strong>Mme Alice ROBERT</strong>, présidente.</p>
            <p><em>- Observatoire des conventions&nbsp;:</em><strong>M. Jules PERRIN</strong>, interrogé sur les relations entre sa filiale<strong> </strong>et
            <strong>Mme Claire ROLAND</strong>, présidente.</p>
            """;
        var source = new SenatHearingObservations(new Pages(Heading, body), TimeProvider.System);

        var snapshot = await ReadManualSnapshotAsync(source);

        Assert.Equal("Agence des conventions", Assert.Single(snapshot.Observations.OfType<OrganizationObservation>()).DisplayName);
        Assert.Equal(["Paul LENOIR", "Anne MARTIN"],
            snapshot.Observations.OfType<PersonObservation>().Select(person => person.FamilyName));
        var positions = snapshot.Observations.OfType<PositionObservation>().ToArray();
        Assert.Equal(["président", "chargée des affaires publiques"], positions.Select(position => position.Title));
        Assert.All(positions, position =>
        {
            Assert.Equal(new DateOnly(2026, 2, 17), position.AffiliationHearingOn);
            Assert.Equal($"{AppendixUrl}#toc11 / dépôt du 2026-03-05 / paragraphe 2 / audition du 2026-02-17",
                position.Evidence.Locator);
        });
    }

    [Fact]
    public async Task MapsInlineWitnessesWhenTheBulletPrecedesTheEmployerFormatting()
    {
        const string body = """
            <p class="sh_justify"><u>Mardi 17 février 2026</u></p>
            <p class="sh_justify"><span id="toc12"></span>-&nbsp;<em>Agence des conventions&nbsp;:</em>
            <strong>MM.&nbsp;Paul LENOIR</strong>, délégué général, et <strong>Hugo MAILLET</strong>,
            responsable des affaires publiques.</p>
            <p>Un préambule - <em>Autre société&nbsp;:</em><strong>M. Marc DUPONT</strong>, directeur.</p>
            """;
        var source = new SenatHearingObservations(new Pages(Heading, body), TimeProvider.System);

        var snapshot = await ReadManualSnapshotAsync(source);

        Assert.Equal("Agence des conventions", Assert.Single(snapshot.Observations.OfType<OrganizationObservation>()).DisplayName);
        Assert.Equal(["Paul LENOIR", "Hugo MAILLET"],
            snapshot.Observations.OfType<PersonObservation>().Select(person => person.FamilyName));
        var positions = snapshot.Observations.OfType<PositionObservation>().ToArray();
        Assert.Equal(["délégué général", "responsable des affaires publiques"], positions.Select(position => position.Title));
        Assert.All(positions, position => Assert.Equal(new DateOnly(2026, 2, 17), position.AffiliationHearingOn));
    }

    [Fact]
    public async Task RejectedInlineHeadingDoesNotCarryThePreviousEmployerToTheNextWitness()
    {
        const string body = """
            <p><u>Mardi 17 février 2026</u></p>
            <p><strong>Agence des conventions</strong></p>
            <p>- M. Marc DUPONT, directeur.</p>
            <p>Mme Alice ROBERT, <em>- Fédération des conventions :</em><strong>M. Paul LENOIR</strong>, président.</p>
            <p>- Mme Anne MARTIN, directrice.</p>
            """;
        var source = new SenatHearingObservations(new Pages(Heading, body), TimeProvider.System);

        var snapshot = await ReadManualSnapshotAsync(source);

        Assert.Equal("Marc DUPONT", Assert.Single(snapshot.Observations.OfType<PersonObservation>()).FamilyName);
        Assert.Equal(new DateOnly(2026, 2, 17), Assert.Single(snapshot.Observations.OfType<PositionObservation>()).AffiliationHearingOn);
    }

    [Fact]
    public async Task RepeatedAffiliationUsesTheLatestExplicitHearingWithItsOwnLocator()
    {
        const string witness = """
            <p><strong>Agence des conventions (ADC)</strong></p>
            <p>- Mme Sarah D’ARCI, responsable des affaires publiques.</p>
            """;
        var source = new SenatHearingObservations(new Pages(Heading, witness +
            "<p><u>5 mars 2026</u></p>" + witness + "<p><u>17 février 2026</u></p>" + witness), TimeProvider.System);
        var undated = new SenatHearingObservations(new Pages(Heading, witness), TimeProvider.System);

        var position = Assert.Single((await ReadManualSnapshotAsync(source)).Observations.OfType<PositionObservation>());
        var original = Assert.Single((await ReadManualSnapshotAsync(undated)).Observations.OfType<PositionObservation>());

        Assert.Equal(original.Evidence.ExternalId, position.Evidence.ExternalId);
        Assert.Equal(new DateOnly(2026, 3, 5), position.AffiliationHearingOn);
        Assert.Equal($"{AppendixUrl}#toc11 / dépôt du 2026-03-05 / paragraphe 5 / audition du 2026-03-05",
            position.Evidence.Locator);
    }

    [Theory]
    [InlineData("")]
    [InlineData("sh_center")]
    public async Task MapsEachDateGroupAndKeepsTheAffiliationKeyWhenItsDateChanges(string hearingClass)
    {
        var firstBlock = $"""
            <p><u>Mardi 17 février 2026</u></p>
            <p class="{hearingClass}"><u>Audition</u></p>
            <p><strong>Agence des conventions (ADC)</strong></p>
            <p><strong>- Mme. Sarah D’ARCI</strong>, responsable des relations institutionnelles.</p>
            """;
        const string secondBlock = """
            <p class="sh_justify"><u>5 mars 2026</u></p>
            <p><strong>Fédération des conventions</strong></p>
            <p>- M. Max MARTIN, responsable des affaires publiques locales.</p>
            """;
        var source = new SenatHearingObservations(new Pages(Heading, firstBlock + secondBlock), TimeProvider.System);
        var corrected = new SenatHearingObservations(new Pages(Heading,
            firstBlock.Replace("Mardi 17", "Mercredi 18", StringComparison.Ordinal)), TimeProvider.System);

        var snapshot = await ReadManualSnapshotAsync(source);
        var correctedSnapshot = await ReadManualSnapshotAsync(corrected);

        var positions = snapshot.Observations.OfType<PositionObservation>().ToArray();
        Assert.Equal([new DateOnly(2026, 2, 17), new DateOnly(2026, 3, 5)],
            positions.Select(position => position.AffiliationHearingOn));
        Assert.All(positions, position => Assert.Equal("institutional_relations", position.PositionKind));
        var correctedPosition = Assert.Single(correctedSnapshot.Observations.OfType<PositionObservation>());
        Assert.Equal(new DateOnly(2026, 2, 18), correctedPosition.AffiliationHearingOn);
        Assert.Equal(positions[0].Evidence.ExternalId, correctedPosition.Evidence.ExternalId);
    }

    [Theory]
    [InlineData("<p><u>Mardi 30 février 2026</u></p>")]
    [InlineData("<p><u>Mardi 18 février 2026</u></p>")]
    [InlineData("<p><u>Février 2026</u></p>")]
    [InlineData("<p><em>10 janvier 2026</em></p>")]
    [InlineData("<p><u>Mardi 10 mars 2026</u></p>")]
    [InlineData("<p><strong>Table ronde des établissements</strong></p>")]
    [InlineData("<p class=\"sh_center\">PERSONNES ENTENDUES</p>")]
    public async Task DoesNotCarryAnEarlierDateAcrossAnInvalidMarkerOrSection(string followingMarker)
    {
        var source = new SenatHearingObservations(new Pages(Heading, $"""
            <p><u>Mardi 17 février 2026</u></p>
            <p><em>- Agence des conventions (ADC) : </em><strong>Mme Sarah D’ARCI</strong>, présidente.</p>
            {followingMarker}
            <p><em>- Fédération des conventions : </em><strong>M. Max MARTIN</strong>, directeur des affaires réglementaires.</p>
            """), TimeProvider.System);

        var snapshot = await ReadManualSnapshotAsync(source);

        var positions = snapshot.Observations.OfType<PositionObservation>().ToArray();
        Assert.Equal(new DateOnly(2026, 2, 17), positions[0].AffiliationHearingOn);
        Assert.Null(positions[1].AffiliationHearingOn);
        Assert.Equal("professional_affiliation", positions[1].PositionKind);
        Assert.DoesNotContain("audition du", positions[1].Evidence.Locator);
    }

    [Theory]
    [InlineData("l25-5208.html#toc11", "2026-03-05")]
    [InlineData("l25-5207.html#toc11", "2026-03-06")]
    public async Task RejectsMismatchWithTheContentsOrTheDatePrintedByTheSenate(string link, string appendixDate)
    {
        var source = new SenatHearingObservations(new Pages(Heading, Standalone, link, appendixDate), TimeProvider.System);

        await Assert.ThrowsAsync<InvalidDataException>(() => source.ReadManualReportAsync(Selector, null, CancellationToken.None));
    }

    [Theory]
    [InlineData("https://www.senat.fr/rap/l25-520/l25-5207.html")]
    [InlineData("/rap/l25-520/l25-5217.html")]
    [InlineData("/rap/l25-520/l25-520_mono.html")]
    [InlineData("/rap/l25-520/l25-5207.html#toc11")]
    public void SelectorRequiresOneNativeAppendixPath(string selector) =>
        Assert.False(SenatHearingObservations.IsSupportedSelector(selector));

    [Theory]
    [InlineData(CoverUrl)]
    [InlineData(NoticePath)]
    public async Task DiscoversTheSameScopedSnapshotThroughTheRecentReportCatalogue(string link)
    {
        var source = new SenatHearingObservations(new Pages(Heading, Standalone, catalogueLink: link), TimeProvider.System);

        var catalogue = await source.ReadRecentReportsAsync(CancellationToken.None);
        var report = Assert.Single(catalogue.Reports);
        Assert.Empty(catalogue.InvalidRows);
        var snapshot = Assert.IsType<ObservationSnapshot>((await source.ReadCatalogueReportAsync(report, CancellationToken.None)).Snapshot);
        var selected = await ReadManualSnapshotAsync(source);

        Assert.Equal(selected.PublicationScope, snapshot.PublicationScope);
        Assert.Equal(selected.DocumentWithdrawalAliases, snapshot.DocumentWithdrawalAliases);
        Assert.Equal(selected.Observations.Select(item => item.Evidence.ExternalId),
            snapshot.Observations.Select(item => item.Evidence.ExternalId));
        Assert.True(snapshot.TrackDocumentCorrections);
    }

    [Fact]
    public async Task ReadsOnlyApprovedParagraphsThroughAnArchivedNoticeWithRepeatedContentsLinks()
    {
        var link = $"""<li><a href="l25-5207.html#toc11">{Heading}</a></li>""";
        var source = new SenatHearingObservations(new Pages(Heading, Standalone,
            coverContents: $"""<div id="toc"><ul>{link}{link}</ul></div>"""), TimeProvider.System);
        var snapshot = await ReadManualSnapshotAsync(source);
        var selection = new SenateHearingAnalysisSelection(snapshot.Document.Sha256, new HashSet<int> { 2 });
        var report = new SenateHearingReport(new Uri(NoticeUrl), ("2025-2026", new DateOnly(2026, 3, 5)));

        var edition = await source.ReadCatalogueReportAsync(report, CancellationToken.None,
            selector => selector == Selector ? selection : null);
        Assert.True(edition.AnalysisRequested);
        Assert.Null(edition.Snapshot);
        var input = Assert.IsType<SenateHearingAnalysisDocument>(edition.AnalysisInput);
        Assert.Equal(2, Assert.Single(input.Paragraphs).Number);

        var replay = await source.ReadForAnalysisAsync(Selector, selection.Sha256, selection.Paragraphs,
            CancellationToken.None, report.ArchivedDeposit?.Session);
        Assert.Equal(input.Anchor, replay?.Anchor);
        Assert.Equal(input.Paragraphs.ToArray(), replay?.Paragraphs.ToArray());
    }

    [Theory]
    [InlineData("CONCLUSION", Standalone, true)]
    [InlineData(Heading, "<p>Néant.</p>", true)]
    [InlineData(Heading, "<p>Contributions sans affiliations nominatives</p>", false)]
    [InlineData(DatedHeading, "<p>Néant.</p>", false)]
    [InlineData(DatedHeading, "<p> </p>", false)]
    public async Task DistinguishesACompleteEmptyCorrectionFromAnUnreadableAnnex(string heading, string body, bool verified)
    {
        var source = new SenatHearingObservations(new Pages(heading, body), TimeProvider.System);

        var edition = await source.ReadCatalogueReportAsync(new SenateHearingReport(new Uri(CoverUrl)), CancellationToken.None);
        Assert.Equal("l25-520:hearings", edition.Scope);
        if (verified)
        {
            var snapshot = Assert.IsType<ObservationSnapshot>(edition.Snapshot);
            Assert.Empty(snapshot.Observations);
            Assert.Contains(CoverUrl, snapshot.DocumentWithdrawalAliases!);
        }
        else
            Assert.Null(edition.Snapshot);
        Assert.False(edition.AnalysisRequested);
    }

    [Fact]
    public async Task TheDatedLayoutRequiresApprovalAndKeepsItsParagraphAndProofLocators()
    {
        const string body = """
            <p><a href="#toc11">Audition</a><br>des rapporteurs</p>
            <div>Un intertitre</div>
            <p><strong>Mardi 17 février 2026 - Agence des conventions</strong></p>
            <p><strong><em>- Mme Sarah D’ARCI</em></strong><em>, cheffe du bureau des conventions.</em></p>
            <p><strong>Fédération des conventions</strong></p>
            <p>- M. Max MARTIN, directeur général.</p>
            <p><strong>CONTRIBUTION ÉCRITE :</strong></p>
            <p>Texte de la contribution écrite.</p>
            """;
        var source = new SenatHearingObservations(new Pages(DatedHeading, body), TimeProvider.System);
        var report = new SenateHearingReport(new Uri(CoverUrl));
        var token = CancellationToken.None;

        var pending = await source.ReadCatalogueReportAsync(report, token);
        var manualPending = await source.ReadManualReportAsync(Selector, null, token);
        Assert.All(new[] { pending, manualPending }, edition =>
        {
            Assert.True(edition.AnalysisRequested);
            Assert.Null(edition.Snapshot);
            Assert.Null(edition.AnalysisInput);
        });
        var document = Assert.IsType<ObservationDocument>(pending.DatedWitnessDocument?.Document);
        var selection = new SenateHearingAnalysisSelection(document.Sha256, new HashSet<int> { 2, 3 });
        var changed = new SenatHearingObservations(new Pages(DatedHeading,
            body.Replace("directeur général", "directeur adjoint", StringComparison.Ordinal)), TimeProvider.System);
        var correction = await changed.ReadManualReportAsync(Selector, selection, token);
        Assert.True(correction.AnalysisRequested);
        Assert.Null(correction.AnalysisInput);
        Assert.Null(correction.Snapshot);
        Assert.NotEqual(document.Sha256, correction.DatedWitnessDocument?.Document.Sha256);

        var approved = await source.ReadCatalogueReportAsync(report, token, _ => selection);
        Assert.Null(approved.Snapshot);
        var input = Assert.IsType<SenateHearingAnalysisDocument>(approved.AnalysisInput);
        Assert.Equal([2, 3], input.Paragraphs.Select(paragraph => paragraph.Number));
        Assert.StartsWith("Mardi 17 février 2026", input.Paragraphs[0].Text);
        Assert.Contains("Sarah D’ARCI", input.Paragraphs[1].Text);
        var manualApproved = await source.ReadManualReportAsync(Selector, selection, token);
        Assert.Null(manualApproved.Snapshot);
        Assert.Equal(input.Paragraphs.ToArray(), manualApproved.AnalysisInput?.Paragraphs.ToArray());
        var replay = await source.ReadForAnalysisAsync(Selector, selection.Sha256, selection.Paragraphs, token);
        Assert.Equal(input.Paragraphs.ToArray(), replay?.Paragraphs.ToArray());
        Assert.Null(await source.ReadForAnalysisAsync(Selector, selection.Sha256, new HashSet<int> { 6 }, token));

        var response = AnalysisResponse("2026-02-17", [2, 3, 2], "Agence des conventions");
        var snapshot = Assert.IsType<ObservationSnapshot>(ReadAnalysisResponse(input, response, "1"));
        var position = Assert.Single(snapshot.Observations.OfType<PositionObservation>());
        Assert.Equal("l25-520:hearings", snapshot.PublicationScope);
        Assert.Equal([AppendixUrl, CoverUrl], Assert.IsType<string[]>(snapshot.DocumentWithdrawalAliases));
        Assert.Equal(new DateOnly(2026, 2, 17), position.AffiliationHearingOn);
        Assert.Equal($"{AppendixUrl}#toc11 / dépôt du 2026-03-05 / paragraphe 3 / audition du 2026-02-17 / date au paragraphe 2 / organisme au paragraphe 2",
            position.Evidence.Locator);
    }

    [Theory]
    [InlineData("Au nom de la commission mixte paritaire (1)", true)]
    [InlineData("Au nom de la commission mixte paritaire(1)", true)]
    [InlineData("Rapport sur les conventions", false)]
    public async Task RecognizesTheUnpaginatedConferenceReportAndRejectsAnOrdinaryMissingToc(string title, bool conference)
    {
        var source = new SenatHearingObservations(new Pages(Heading, Standalone, coverContents: $"""
            <nav class="page-pagination"><div class="dropdown-menu">
            <a class="dropdown-item" href="l25-5201.pdf">PDF</a></div></nav>
            <p><sup>{title}</sup></p>
            </section><section class="section"><p>Thèmes associés</p>
            """), TimeProvider.System);

        if (conference)
            Assert.Null((await source.ReadCatalogueReportAsync(new SenateHearingReport(new Uri(CoverUrl)), CancellationToken.None)).Snapshot);
        else
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                source.ReadCatalogueReportAsync(new SenateHearingReport(new Uri(CoverUrl)), CancellationToken.None));
    }

    [Fact]
    public async Task ReadsValidCatalogueRowsEvenWhenTheLabelChangesAndAnotherRowIsInvalid()
    {
        var source = new SenatHearingObservations(new Pages(Heading, Standalone, catalogueLabel: "Consulter le texte",
            additionalCatalogueRow: """
                <li class="list-group-item"><h2 class="list-group-title">Second rapport</h2>
                <a href="https://www.senat.fr.example.org/rap/l25-521/l25-521.html">Rapport n° 521</a></li>
                """), TimeProvider.System);

        var catalogue = await source.ReadRecentReportsAsync(CancellationToken.None);
        Assert.Equal(new Uri(CoverUrl), Assert.Single(catalogue.Reports).Url);
        Assert.Equal("2", Assert.Single(catalogue.InvalidRows));
    }

    [Fact]
    public async Task ReportsCatalogueDriftWhenTheReportLinkLeavesTheOfficialSite()
    {
        var source = new SenatHearingObservations(new Pages(Heading, Standalone,
            catalogueLink: "https://www.senat.fr.example.org/rap/l25-520/l25-520.html"), TimeProvider.System);

        await Assert.ThrowsAsync<InvalidDataException>(() => source.ReadRecentReportsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RejectsAnAnnexThatBelongsToAnotherReport()
    {
        var source = new SenatHearingObservations(new Pages(Heading, Standalone,
            link: "/rap/l25-521/l25-5217.html#toc11"), TimeProvider.System);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            source.ReadCatalogueReportAsync(new SenateHearingReport(new Uri(CoverUrl)), CancellationToken.None));
    }

    [Theory]
    [InlineData("2024-10-01..2024-10-01", true)]
    [InlineData("2024-10-01..2024-10-31", true)]
    [InlineData("2024-10-01..2024-11-01", false)]
    [InlineData("2024-10-02..2024-10-01", false)]
    [InlineData("2024-02-30..2024-03-01", false)]
    [InlineData("2024-10-01", false)]
    public void ImportSupportsOnlyValidInclusiveDatedWindows(string selector, bool supported)
    {
        Assert.Equal(supported, CanonicalImports.IsSupported(SenatHearingObservations.Source, selector));
    }

    [Fact]
    public async Task DiscoversBothSessionsInDateAndReportKeyOrderAndReportsUnlinkedItemsInTheWindow()
    {
        var pages = new Pages(Heading, Standalone, archivePages: new Dictionary<string, string>
        {
            ["/rapports/rapports-information-2023-2024.html"] = ArchiveIndex("2023-2024",
                ArchiveRow("r23-111", "2023-2024", "30 septembre 2024"),
                ArchiveRow("r23-110", "2023-2024", "29 septembre 2024")),
            ["/rapports/rapports-information-2024-2025.html"] = ArchiveIndex("2024-2025",
                ArchiveRow("r24-002", "2024-2025", "1er octobre 2024"),
                ArchiveRow("r24-001", "2024-2025", "1er octobre 2024"),
                ArchiveRow("r24-003", "2024-2025", "2 octobre 2024", linked: false),
                ArchiveRow("r24-004", "2024-2025", "3 octobre 2024", linked: false),
                ArchiveRow("r24-005", "2023-2024", "3 octobre 2023", linked: false))
        });
        var source = new SenatHearingObservations(pages, TimeProvider.System);

        var catalogue = await source.ReadArchivedReportsAsync(new DateOnly(2024, 9, 30), new DateOnly(2024, 10, 2),
            CancellationToken.None);

        Assert.Equal(["r23-111-notice.html", "r24-001-notice.html", "r24-002-notice.html"],
            catalogue.Reports.Select(report => report.Url.Segments[^1]));
        Assert.Equal("2024-2025/3", Assert.Single(catalogue.InvalidRows));
    }

    [Fact]
    public async Task RejectsAnOversizedWindowInsteadOfReturningATruncatedCatalogue()
    {
        const string archive = "/rapports/rapports-information-2024-2025.html";
        var rows = Enumerable.Range(1, 65).Select(number => ArchiveRow($"r24-{number:000}", "2024-2025", "16 octobre 2024")).ToArray();
        var source = new SenatHearingObservations(new Pages(Heading, Standalone,
            archivePages: new Dictionary<string, string> { [archive] = ArchiveIndex("2024-2025", rows) }), TimeProvider.System);
        var date = new DateOnly(2024, 10, 16);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            source.ReadArchivedReportsAsync(date, date, CancellationToken.None));

        Assert.Contains("65 rapports", error.Message);
        Assert.Contains("limite de 64", error.Message);
    }

    [Theory]
    [InlineData("2025-2026", 5, true)]
    [InlineData("2025-2026", 6, false)]
    [InlineData("2024-2025", 5, false)]
    public async Task RequiresTheArchivedSessionAndDateToMatchTheOfficialCover(string session, int day, bool matches)
    {
        var source = new SenatHearingObservations(new Pages(Heading, Standalone), TimeProvider.System);
        var report = new SenateHearingReport(new Uri(NoticeUrl), (session, new DateOnly(2026, 3, day)));

        if (matches)
        {
            var edition = await source.ReadCatalogueReportAsync(report, CancellationToken.None);
            Assert.Equal("l25-520:hearings", Assert.IsType<ObservationSnapshot>(edition.Snapshot).PublicationScope);
        }
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => source.ReadCatalogueReportAsync(report, CancellationToken.None));
    }

    [Fact]
    public async Task ReadsArchivedVolumesWhoseReportKeyUsesTheSecondSessionYear()
    {
        const string archive = "/rapports/rapports-information-2003-2004.html";
        const string notice = "/notice-rapport/2003/r04-370-2-notice.html";
        const string cover = "/rap/r04-370-2/r04-370-2.html";
        var canonical = $"""<head><link rel="canonical" href="https://www.senat.fr{cover}"></head>""";
        var pages = new Pages(Heading, Standalone, archivePages: new Dictionary<string, string>
        {
            [archive] = ArchiveIndex("2003-2004", ArchiveRow("r04-370-1", "2003-2004", "23 juin 2004"),
                ArchiveRow("r04-370-2", "2003-2004", "23 juin 2004")),
            [notice] = $"<html>{canonical}<body></body></html>",
            [cover] = $"""
                <html>{canonical}<body>
                <header><div><h1 class="page-title">Les télécommunications</h1>
                <p>Rapport n° 370 (2003-2004), tome II, déposé le <time date="2004-06-23">23 juin 2004</time></p>
                </div></header>
                <div class="page-content"><section class="section">
                <div id="toc"><ul><li><a href="#toc1">Introduction</a></li></ul></div>
                </section></div></body></html>
                """
        });
        var source = new SenatHearingObservations(pages, TimeProvider.System);
        var date = new DateOnly(2004, 6, 23);

        var catalogue = await source.ReadArchivedReportsAsync(date, date, CancellationToken.None);
        Assert.Empty(catalogue.InvalidRows);
        Assert.Equal(2, catalogue.Reports.Count);
        var volumeTwo = Assert.Single(catalogue.Reports, report => report.Url.AbsolutePath == notice);
        var edition = await source.ReadCatalogueReportAsync(volumeTwo, CancellationToken.None);
        Assert.Equal("r04-370-2:hearings", edition.Scope);
    }

    private static string ArchiveIndex(string session, params string[] rows) => $"""
        <html><body><article class="page">
        <h1 class="page-title">Liste des rapports d'information de l'année parlementaire {session}</h1>
        <div class="col-md-8"><ul>{string.Join("", rows)}</ul></div>
        </article></body></html>
        """;

    private static string ArchiveRow(string key, string session, string date, bool linked = true)
    {
        var label = $"Rapport d'information n° {int.Parse(key.Split('-')[1])} ({session})";
        var reference = linked ? $"""<a href="/notice-rapport/{session[..4]}/{key}-notice.html">{label}</a>""" : label;
        return $"""
            <li><strong>Une mission d’information</strong><ul class="list-links"><li>
            {reference} du {date} - par <a href="/senateur/auteur.html">un rapporteur</a>
            </li></ul></li>
            """;
    }

    private sealed class Pages(string heading, string body, string link = "l25-5207.html#toc11",
        string appendixDate = "2026-03-05", string catalogueLink = CoverUrl, string catalogueLabel = "Rapport n° 520",
        string? coverContents = null, string? additionalCatalogueRow = null,
        IReadOnlyDictionary<string, string>? archivePages = null) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(SenatHearingObservations.Source, name);
            return new HttpClient(this, disposeHandler: false);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (archivePages?.TryGetValue(request.RequestUri!.AbsolutePath, out var archive) == true)
                return Reply(request, archive);
            if (request.RequestUri!.AbsolutePath.StartsWith("/dossiers-legislatifs/depots/depots-", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
            Assert.Contains(request.RequestUri!.AbsoluteUri, new[] { CoverUrl, AppendixUrl, CatalogueUrl, NoticeUrl });
            if (request.RequestUri.AbsoluteUri == CatalogueUrl)
                return Reply(request, $"""
                    <html><body><article class="page"><ol class="list-group list-group-flush">
                    <li class="list-group-item"><h2 class="list-group-title">Les conventions</h2>
                    <a href="{catalogueLink}">{catalogueLabel}</a></li>
                    {additionalCatalogueRow}
                    <li class="list-group-item"><h2 class="list-group-title">Projet de loi de finances</h2>
                    <a href="/dossier-legislatif/pjlf_com.html">Tous les rapports budgétaires</a></li>
                    </ol></article></body></html>
                    """);
            if (request.RequestUri.AbsoluteUri == NoticeUrl)
                return Reply(request, $"""
                    <html><head><link rel="canonical" href="{CoverUrl}"></head><body></body></html>
                    """);

            var cover = request.RequestUri.AbsoluteUri == CoverUrl;
            var contents = cover
                ? coverContents ?? $"""<div id="toc"><ul><li><a href="{link}">{heading}</a></li></ul></div>"""
                : $"""<h2><span id="toc11"></span>{heading}</h2>{body}""";
            var html = $"""
                <!doctype html>
                <html><head><link rel="canonical" href="{CoverUrl}"></head>
                <body><header><div>
                <h1 class="page-title">Les conventions</h1>
                <p>Rapport n° 520 (2025-2026), déposé le <time date="{(cover ? "2026-03-05" : appendixDate)}">5 mars 2026</time></p>
                </div></header>
                <div class="page-content"><section class="section">{contents}</section></div>
                </body></html>
                """;
            return Reply(request, html);
        }

        private static Task<HttpResponseMessage> Reply(HttpRequestMessage request, string html) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(html, Encoding.UTF8, "text/html")
            });
    }
}
