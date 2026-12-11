using System.Net;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class EmployerAffiliationConnectorTests
{
    private static readonly Uri DeclaredWebsite = new("http://atelier.example/");
    private const string Siren = "123456782";
    private const string Employer = "Atelier fictif";
    private const string Legal = """
        <h1>Mentions légales</h1>
        <p>Le présent site est édité par Atelier fictif, immatriculé au RCS de Paris sous le numéro 123&nbsp;456 782.</p>
        <p>Le site est hébergé par Prestataire fictif, SIREN 555 555 555.</p>
        """;
    private const string ExactProfile = """
        <article><h1>Maëlle d’Arcy‑Durand</h1>
        <p>Consultante au pôle Affaires publiques depuis janvier 2026, Maëlle conseille les clients. Son parcours est décrit ici.</p>
        </article>
        """;
    private const string OwnerLegal = """
        <h1>Mentions légales</h1>
        <p>Propriétaire : Atelier fictif – Société par actions simplifiée 123 456 782 00010 – Paris</p>
        <p>Responsable publication : Camille Dubois</p>
        <p>Hébergeur : Prestataire fictif, SIREN 555 555 555.</p>
        """;
    private const string TeamCard = """
        <article><div><h6>Maëlle d’Arcy‑Durand</h6><p>Consultante senior</p></div></article>
        """;

    [Fact]
    public async Task ReadsExactPublisherAndProfileThroughSameOriginAndKeepsLocatedEvidence()
    {
        var (connector, site) = CreateSite();

        var result = await ReadAsync(connector);

        var evidence = Assert.IsType<EmployerAffiliationEvidence>(result);
        Assert.Equal("Consultante au pôle Affaires publiques", evidence.Role);
        Assert.Equal(new DateOnly(2026, 1, 1), evidence.StartedOn);
        Assert.Equal("month", evidence.StartPrecision);
        Assert.Equal("janvier 2026", evidence.StartRaw);
        Assert.Equal("https://atelier.example/legal/", evidence.PublisherDocument.Url);
        Assert.Equal(Hash(Wrap(Legal)), evidence.PublisherDocument.Sha256);
        Assert.Equal("Mentions légales, paragraphe d’identification de l’éditeur", evidence.PublisherLocator);
        Assert.Equal("https://atelier.example/personne/fiche/", evidence.ProfileDocument.Url);
        Assert.Equal(Hash(Wrap(ExactProfile, "2026-03-01T10:00:00+01:00")), evidence.ProfileDocument.Sha256);
        Assert.Equal("2026-03-01T10:00:00.0000000+01:00", evidence.ProfileDocument.PublishedAt);
        Assert.Equal("2026-04-04T00:00:00.0000000+00:00", evidence.ProfileDocument.CollectedAt);
        Assert.Equal("Titre du profil et premier paragraphe", evidence.ProfileLocator);
        Assert.Equal(["/", "/legal/", "/equipe/", "/personne/fiche/"], site.RequestedPaths);
    }

    [Fact]
    public async Task PublicationDateDoesNotSupplyTenureWhenTheCurrentRoleHasNoStartDate()
    {
        const string legalSection = """
            <h1>Mentions légales</h1>
            <h2>Éditeur du site</h2><p>Atelier fictif</p><p>SIREN : 123 456 782</p>
            <h2>Hébergeur</h2><p>Prestataire fictif, SIREN 555 555 555.</p>
            """;
        const string profile = """
            <h1>Maëlle d'Arcy-Durand</h1><p>Maëlle d'Arcy-Durand exerce les fonctions de directrice juridique.</p>
            """;
        var (connector, _) = CreateSite(legalSection, profile);

        var evidence = Assert.IsType<EmployerAffiliationEvidence>(await ReadAsync(connector));

        Assert.Equal("directrice juridique", evidence.Role);
        Assert.Equal("Mentions légales, rubrique « Éditeur du site »", evidence.PublisherLocator);
        Assert.NotNull(evidence.ProfileDocument.PublishedAt);
        Assert.Null(evidence.StartedOn);
        Assert.Null(evidence.StartPrecision);
        Assert.Null(evidence.StartRaw);
    }

    [Theory]
    [InlineData("Consultante senior")]
    [InlineData("Directrice des affaires publiques")]
    [InlineData("Directrice des affaires publiques et de la communication")]
    [InlineData("Responsable de l'investissement")]
    public async Task ReadsExactTeamCardAndOwnerRegistrationWithoutInventingDates(string title)
    {
        var card = TeamCard.Replace("Consultante senior", title, StringComparison.Ordinal);
        var (connector, site) = CreateTeamSite(card);

        var evidence = Assert.IsType<EmployerAffiliationEvidence>(await ReadAsync(connector));

        Assert.Equal(title, evidence.Role);
        Assert.Equal("https://atelier.example/legal/", evidence.PublisherDocument.Url);
        Assert.Equal("Mentions légales, paragraphe « Propriétaire », SIRET", evidence.PublisherLocator);
        Assert.Equal("https://atelier.example/#personnes", evidence.ProfileDocument.Url);
        Assert.Equal(Hash(TeamHome(card)), evidence.ProfileDocument.Sha256);
        Assert.Equal("Rubrique « Notre équipe », carte « Maëlle d'Arcy-Durand », fonction", evidence.ProfileLocator);
        Assert.Equal("2026-04-04T00:00:00.0000000+00:00", evidence.ProfileDocument.CollectedAt);
        Assert.Null(evidence.ProfileDocument.PublishedAt);
        Assert.Null(evidence.StartedOn);
        Assert.Null(evidence.StartPrecision);
        Assert.Null(evidence.StartRaw);
        Assert.Equal(["/", "/legal/"], site.RequestedPaths);
    }

    [Fact]
    public async Task TeamCardsShareThePageDocumentAndKeepSeparateLocators()
    {
        const string otherCard = "<article><h6>Camille Dubois</h6><p>Directrice</p></article>";
        var (connector, _) = CreateTeamSite(TeamCard + otherCard);

        var first = Assert.IsType<EmployerAffiliationEvidence>(await ReadAsync(connector));
        var secondSearch = await connector.ReadAsync(DeclaredWebsite, Siren, "Camille", "Dubois", Employer, CancellationToken.None);
        var second = Assert.IsType<EmployerAffiliationEvidence>(secondSearch.Evidence);

        Assert.Equal(first.ProfileDocument, second.ProfileDocument);
        Assert.Equal("Notre équipe", second.ProfileDocument.Title);
        Assert.Equal("Rubrique « Notre équipe », carte « Camille Dubois », fonction", second.ProfileLocator);
        Assert.NotEqual(first.ProfileLocator, second.ProfileLocator);
    }

    [Theory]
    [InlineData("<article><h6>Maëlle d’Arcy‑Durand</h6></article><article><h6>Camille Dubois</h6><p>Consultante senior</p></article>")]
    [InlineData("<article><h6>Maëlle d’Arcy‑Durand</h6><p>Consultante externe</p></article>")]
    [InlineData("<article><h6>Maëlle d’Arcy‑Durand</h6><p>Présidente du MEDEF</p></article>")]
    [InlineData("<article><h6>Maëlle d’Arcy‑Durand</h6><p>Conseillère à la Commission européenne</p></article>")]
    [InlineData("<article><h6>Maëlle d’Arcy‑Durand</h6><p>Consultante à la retraite</p></article>")]
    [InlineData("<article><h6>Maëlle d’Arcy‑Durand</h6><p>Directrice des affaires publiques retraitée</p></article>")]
    [InlineData("<article><h6>Maëlle d’Arcy‑Durand</h6><p>Directrice des affaires publiques chez un autre employeur</p></article>")]
    [InlineData("<article><h6>Maëlle d’Arcy‑Durand</h6><p>Directrice des affaires publiques au Parlement européen</p></article>")]
    [InlineData("<article><h6>Maëlle d’Arcy‑Durand</h6><p>Directrice des affaires publiques à la retraite</p></article>")]
    [InlineData("<article><h6>Maëlle d’Arcy‑Durand</h6><p>Consultante senior</p></article><article><h6>Maëlle d’Arcy‑Durand</h6><p>Directrice</p></article>")]
    [InlineData("<article><h6>Maëlle d’Arcy‑Durand</h6><p hidden>Consultante senior</p></article>")]
    [InlineData("<article><h6>Camille Dubois</h6><p>Consultante senior</p></article>")]
    [InlineData("<section><h3>Anciennes collaboratrices</h3><article><h6>Maëlle d’Arcy‑Durand</h6><p>Consultante senior</p></article></section>")]
    [InlineData("<h3>Anciennes collaboratrices</h3><article><h6>Maëlle d’Arcy‑Durand</h6><p>Consultante senior</p></article>")]
    public async Task OnlyTheUniqueExactTeamCardCanSupplyTheRole(string cards)
    {
        var (connector, _) = CreateTeamSite(cards);

        var search = await SearchAsync(connector);
        Assert.Equal(EmployerAffiliationSearchStatus.Complete, search.Status);
        Assert.Null(search.Evidence);
    }

    [Theory]
    [InlineData("Propriétaire : Atelier fictif – Société par actions simplifiée 123 456 782 00011 – Paris")]
    [InlineData("Hébergeur : Atelier fictif – Société par actions simplifiée 123 456 782 00010 – Paris")]
    [InlineData("Propriétaire : Atelier fictif – Société par actions simplifiée 123 456 782 00010 – Paris</p><p>Éditeur du site : Autre société")]
    [InlineData("Propriétaire : Atelier fictif – Société par actions simplifiée 123 456 782 00010 – Paris – SIRET : 732 829 320 00074")]
    [InlineData("Propriétaire : Atelier fictif – Société par actions simplifiée 123 456 782 00010 – Paris – SIREN : 732 829 320")]
    [InlineData("Propriétaire : Atelier fictif – Société par actions simplifiée 123 456 782 00010 – RCS de Paris 732 829 320")]
    public async Task TeamRoleRequiresRegistrationOfTheSitePublisher(string statement)
    {
        var (connector, _) = CreateTeamSite(legal: $"<h1>Mentions légales</h1><p>{statement}</p>");

        Assert.Null(await ReadAsync(connector));
    }

    [Theory]
    [InlineData("#personnes")]
    [InlineData("#introuvable")]
    public async Task ProfileLinkOutsideTheDeclaredTeamSectionCannotSupplyEvidence(string destination)
    {
        var home = TeamHome("").Replace("href='#personnes'", $"href='{destination}'").Replace(
            "<h2>Intervenants extérieurs</h2>", "<h2>Intervenants extérieurs</h2><a href='/personne/fiche/'>Maëlle d’Arcy‑Durand</a>");
        var (connector, site) = CreateTeamSite(home: home);

        Assert.Null(await ReadAsync(connector));
        Assert.Equal(["/", "/legal/"], site.RequestedPaths);
    }

    [Theory]
    [InlineData("https://outside.example/#personnes")]
    [InlineData("#autres")]
    public async Task TeamAnchorMustIdentifyTheDeclaredSitesOwnTeamSection(string destination)
    {
        var (connector, _) = CreateTeamSite(home: TeamHome(TeamCard).Replace("href='#personnes'", $"href='{destination}'"));

        Assert.Null(await ReadAsync(connector));
    }

    [Fact]
    public async Task HostIdentifierDoesNotProveThePublisher()
    {
        const string legal = """
            <h1>Mentions légales</h1>
            <p>Le site est édité par un autre atelier immatriculé au RCS de Paris sous le numéro 555 555 555.
            Le site est hébergé par Atelier fictif, SIREN 123 456 782.</p>
            """;
        var (connector, site) = CreateSite(legal);

        var search = await SearchAsync(connector);
        Assert.Equal(EmployerAffiliationSearchStatus.PublisherUnverified, search.Status);
        Assert.Null(search.Evidence);
        Assert.Equal(["/", "/legal/"], site.RequestedPaths);
    }

    [Fact]
    public async Task PublisherWithoutRegistrationPreventsTheRoleLookup()
    {
        const string legal = "<h1>Mentions légales</h1><h2>Éditeur du site</h2><p>Atelier fictif, Paris.</p>";
        var (connector, site) = CreateSite(legal);

        var search = await SearchAsync(connector);

        Assert.Equal(EmployerAffiliationSearchStatus.PublisherUnverified, search.Status);
        Assert.Null(search.Evidence);
        Assert.Equal(["/", "/legal/"], site.RequestedPaths);
    }

    [Theory]
    [InlineData("Maëlle d’Arcy", "Maëlle est consultante.")]
    [InlineData("Maëlle d’Arcy‑Durand", "Ancienne consultante au pôle Affaires publiques, Maëlle a quitté l'atelier.")]
    [InlineData("Maëlle d’Arcy‑Durand", "Consultante au pôle Affaires publiques depuis janvier 2026, elle a quitté l'atelier.")]
    [InlineData("Maëlle d’Arcy‑Durand", "Consultante au pôle Affaires publiques. Elle a quitté l'atelier.")]
    [InlineData("Maëlle d’Arcy‑Durand", "Consultante au pôle Affaires publiques depuis 2018.")]
    [InlineData("Maëlle d’Arcy‑Durand", "Consultante en affaires publiques, Maëlle travaille chez Atelier externe.")]
    public async Task OnlyAnExactProfileWithAPresentRoleCanQualify(string heading, string introduction)
    {
        var (connector, _) = CreateSite(profile: $"<h1>{heading}</h1><p>{introduction}</p>");

        Assert.Null(await ReadAsync(connector));
    }

    [Theory]
    [InlineData("https://outside.example/annuaire/")]
    [InlineData("http://atelier.example/annuaire/")]
    public async Task RedirectsStayHttpsOnTheDeclaredHost(string target)
    {
        var (connector, site) = CreateSite();
        site.Redirects["/equipe/"] = new Uri("/equipe/annuaire/", UriKind.Relative);
        site.Redirects["/equipe/annuaire/"] = new Uri(target);

        var search = await SearchAsync(connector);
        Assert.Equal(EmployerAffiliationSearchStatus.Incomplete, search.Status);
        Assert.Null(search.Evidence);
        Assert.Equal(["/", "/legal/", "/equipe/", "/equipe/annuaire/"], site.RequestedPaths);
    }

    [Theory]
    [InlineData("/", HttpStatusCode.Forbidden)]
    [InlineData("/personne/fiche/", HttpStatusCode.NotFound)]
    public async Task UnreadableEmployerPageLeavesTheSearchIncomplete(string path, HttpStatusCode status)
    {
        var (connector, site) = CreateSite();
        site.Statuses[path] = status;

        var search = await SearchAsync(connector);

        Assert.Equal(EmployerAffiliationSearchStatus.Incomplete, search.Status);
        Assert.Null(search.Evidence);
        Assert.Equal(path, site.RequestedPaths.Last());
    }

    [Fact]
    public async Task EmptyProfileLeavesTheSearchIncomplete()
    {
        var (connector, _) = CreateSite(profile: "  ");

        var search = await SearchAsync(connector);

        Assert.Equal(EmployerAffiliationSearchStatus.Incomplete, search.Status);
        Assert.Null(search.Evidence);
    }

    [Fact]
    public async Task InterruptedProfileResponseLeavesTheSearchIncomplete()
    {
        var (connector, site) = CreateSite();
        site.InterruptedPath = "/personne/fiche/";

        var search = await SearchAsync(connector);

        Assert.Equal(EmployerAffiliationSearchStatus.Incomplete, search.Status);
        Assert.Null(search.Evidence);
    }

    [Fact]
    public async Task OversizedDocumentCannotSupplyEvidence()
    {
        var (connector, site) = CreateSite(legal: Legal + new string(' ', 512 * 1024));

        var search = await SearchAsync(connector);
        Assert.Equal(EmployerAffiliationSearchStatus.Incomplete, search.Status);
        Assert.Null(search.Evidence);
        Assert.Equal(["/", "/legal/"], site.RequestedPaths);
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("fd00:ec2::254", false)]
    [InlineData("2002:7f00:1::", false)]
    [InlineData("93.184.216.34", true)]
    [InlineData("2606:4700:4700::1111", true)]
    public void PublicTransportRejectsLocalAndNonPublicAddressForms(string ip, bool expected) =>
        Assert.Equal(expected, EmployerAffiliationConnector.IsPublicAddress(IPAddress.Parse(ip)));

    private static async Task<EmployerAffiliationEvidence?> ReadAsync(EmployerAffiliationConnector connector) =>
        (await SearchAsync(connector)).Evidence;

    private static Task<EmployerAffiliationSearch> SearchAsync(EmployerAffiliationConnector connector) =>
        connector.ReadAsync(DeclaredWebsite, Siren, "Maëlle", "d'Arcy-Durand", Employer, CancellationToken.None);

    private static (EmployerAffiliationConnector Connector, FixtureSite Site) CreateSite(string legal = Legal, string profile = ExactProfile)
    {
        var site = new FixtureSite(new Dictionary<string, string>
        {
            ["/"] = Wrap("<a href='/equipe/'>Équipe</a><a href='/legal/'>Mentions legales</a>"),
            ["/legal/"] = Wrap(legal),
            ["/equipe/"] = Wrap("<h1>Notre équipe</h1><a href='/personne/fiche/'>Maëlle d’Arcy‑Durand</a>"),
            ["/personne/fiche/"] = Wrap(profile, "2026-03-01T10:00:00+01:00")
        });
        return (new EmployerAffiliationConnector(site, new FixtureClock()), site);
    }

    private static (EmployerAffiliationConnector Connector, FixtureSite Site) CreateTeamSite(string cards = TeamCard,
        string legal = OwnerLegal, string? home = null)
    {
        var site = new FixtureSite(new Dictionary<string, string>
        {
            ["/"] = home ?? TeamHome(cards),
            ["/legal/"] = Wrap(legal),
            ["/personne/fiche/"] = Wrap(ExactProfile)
        });
        return (new EmployerAffiliationConnector(site, new FixtureClock()), site);
    }

    private static string TeamHome(string cards) => Wrap($"""
        <nav><a href='#personnes'>Notre équipe</a><a href='/legal/'>Mentions légales</a></nav>
        <main>
          <section id='autres'><h2>Intervenants extérieurs</h2>{TeamCard}</section>
          <section id='personnes'><p>Notre équipe</p><h2>Les personnes</h2>{cards}</section>
        </main>
        """, "2026-03-01T10:00:00+01:00");

    private static string Wrap(string html, string? publishedAt = null) =>
        "<!doctype html><html lang='fr'><head><meta charset='utf-8'>" +
        (publishedAt is null ? "" : $"<meta property='article:published_time' content='{publishedAt}'>") +
        $"</head><body>{html}</body></html>";

    private static string Hash(string html) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(html)));

    private sealed class FixtureClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 4, 4, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class FixtureSite(Dictionary<string, string> pages) : HttpMessageHandler
    {
        public Dictionary<string, Uri> Redirects { get; } = [];
        public Dictionary<string, HttpStatusCode> Statuses { get; } = [];
        public string? InterruptedPath { get; set; }
        public List<string> RequestedPaths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = Assert.IsType<Uri>(request.RequestUri);
            Assert.Equal("https", url.Scheme);
            Assert.Equal(DeclaredWebsite.Host, url.Host);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            RequestedPaths.Add(url.AbsolutePath);

            HttpResponseMessage response;
            if (Statuses.TryGetValue(url.AbsolutePath, out var status))
                response = new HttpResponseMessage(status);
            else if (Redirects.TryGetValue(url.AbsolutePath, out var redirect))
                response = new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = redirect } };
            else if (url.AbsolutePath == InterruptedPath)
                response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new InterruptedStream()) { Headers = { ContentType = new("text/html") } }
                };
            else
                response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(pages[url.AbsolutePath], Encoding.UTF8, "text/html") };
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private sealed class InterruptedStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("Transfert interrompu."));
    }
}
