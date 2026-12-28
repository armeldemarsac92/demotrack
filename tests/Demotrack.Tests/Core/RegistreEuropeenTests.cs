using System.Text;
using Demotrack.Core.Api;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

// L'extrait est réel : Engie, un cabinet de conseil et une association belge.
public sealed class RegistreEuropeenTests
{
    private static readonly Row[] Rows = Read(new RegistreEuropeen(), "registre-europeen.xml");
    private static string Code(string label) => Rows.OfType<Participation>().Single(p => p.Role == RegistreEuropeen.Registrant && p.Org!.Label == label).Activity.Key;
    private static Activity Entry(string label) => Rows.OfType<Activity>().Single(a => a.Key == Code(label));

    [Fact]
    public void AnEditionWithoutItsFirstLineReadsTheSame()
    {
        var whole = Extrait.Bytes("registre-europeen.xml");
        var cut = whole[(Array.IndexOf(whole, (byte)'\n') + 1)..];
        Assert.Equal(new DateOnly(2026, 12, 26), new RegistreEuropeen().PublishedOn(new MemoryStream(cut)));
        Assert.Equal(Rows.Length, new RegistreEuropeen().Read(new MemoryStream(cut), new("e", "https://exemple.test", new(2024, 6, 30))).Count());
        Assert.Throws<InvalidDataException>(() => new RegistreEuropeen().PublishedOn(new MemoryStream("<html>"u8.ToArray())));
    }

    [Fact]
    public async Task AnEditionNotReadYetLeavesEveryoneInTheRegister()
    {
        await using var fixture = await Fixture.CreateAsync();
        Assert.Null(Assert.Single(await fixture.ReadAsync(await DownloadAsync(20, ""))).Error);
        await fixture.BuildAsync();
        await DownloadAsync(27, "\n");
        var engie = Assert.Single(await fixture.ReadAsync<Guid>("SELECT id FROM live.org WHERE name ILIKE 'engie'"));
        await using var db = await fixture.Database.Source.OpenConnectionAsync();
        Assert.Null(Assert.Single((await Brussels.ReadAsync(db, engie, default))!.Registered).Left);

        async Task<Source> DownloadAsync(int day, string more)
        {
            var url = $"https://exemple.test/registre/{day}";
            fixture.Web.Files[url] = [.. Extrait.Bytes("registre-europeen.xml"), .. Encoding.UTF8.GetBytes(more)];
            var source = new Copy(new RegistreEuropeen(), new($"{day}", url, new(2026, 12, day)));
            Assert.Null(Assert.Single(await fixture.FetchAsync(true, source)).Error);
            return source;
        }
    }

    // Jusqu'en janvier 2024, « metaData » et « resultList » n'annulent pas l'espace de noms de la racine.
    [Fact]
    public void AnEditionInANamespaceReadsTheSame()
    {
        var old = System.Text.Encoding.UTF8.GetString(Extrait.Bytes("registre-europeen.xml")).Replace(" xmlns=\"\"", "", StringComparison.Ordinal);
        Assert.Equal(Rows.Length, new RegistreEuropeen().Read(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(old)), new("e", "https://exemple.test", new(2023, 6, 21))).Count());
        // Une forme inconnue est une erreur, jamais une édition vide.
        var unknown = old.Replace("headOffice", "office", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => new RegistreEuropeen().Read(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(unknown)), new("e", "https://exemple.test", new(2023, 6, 21))).Count());
    }

    // Les titres sont ceux du catalogue européen. Avant juin 2022, le fichier avait une autre forme.
    [Theory]
    [InlineData("Organisations in Transparency Register - 2026 - JANUARY.", true)]
    [InlineData("Organisations in Transparency Register - 2023 – JUNE", true)]
    [InlineData("Organisations in Transparency Register - 2022 – JUNE", true)]
    [InlineData("Organisations in Transparency Register - 2022 - JANUARY", false)]
    [InlineData("Organisations in Transparency Register", false)]
    [InlineData("Accredited persons for access to the European Parliament", false)]
    public void ThePastEditionsWithTheSameShapeAreRead(string title, bool read) => Assert.Equal(read, RegistreEuropeen.Past(title));

    [Fact]
    public void OnlyRegistrantsSeatedInFranceAreRead()
    {
        Assert.Equal(["ENGIE", "EUROTRAN Conseil"], Rows.OfType<Participation>().Where(p => p.Role == RegistreEuropeen.Registrant).Select(p => p.Org!.Label).Order(StringComparer.Ordinal));
        Assert.Equal(new DateOnly(2026, 12, 26), new RegistreEuropeen().PublishedOn(new MemoryStream(Extrait.Bytes("registre-europeen.xml"))));
    }

    // Une entreprise déclare ses dépenses, un cabinet de conseil ses recettes.
    [Fact]
    public void EachRegistrantDeclaresItsOwnKindOfAmount()
    {
        Assert.Equal(("2000000-2249999", "Companies & groups", "2011-12-13"), (Entry("ENGIE").Details["dépenses"], Entry("ENGIE").Details["catégorie"], SourceDate.Parse(Entry("ENGIE").Details["inscrit_le"])!.Value!.Value.ToString("yyyy-MM-dd")));
        // Un client de 2025 n'est pas daté de l'inscription, en 2011.
        Assert.All(Rows.OfType<Participation>(), p => Assert.Null(p.Activity.Starts));
        Assert.Equal((true, false), (Entry("EUROTRAN Conseil").Details.ContainsKey("recettes"), Entry("EUROTRAN Conseil").Details.ContainsKey("dépenses")));
    }

    [Fact]
    public void AClientNamedForTwoYearsIsCountedOnce()
    {
        var clients = Rows.OfType<Participation>().Where(p => p.Role == RegistreEuropeen.Client).Select(p => p.Org!.Label).ToArray();
        Assert.Contains("SNCF Réseau", clients);
        Assert.Equal(clients.Distinct(), clients);
    }

    [Fact]
    public void AnAccreditationProvesOneDayOnly()
    {
        var known = Rows.OfType<OrgMention>().SelectMany(o => o.Identifiers).Select(i => i.Value).ToHashSet();
        var claims = Read(new AccreditationsEuropeennes(), "registre-europeen-personnes.xml", known).OfType<Claim>().ToArray();
        Assert.NotEmpty(claims);
        Assert.All(claims, c => Assert.Equal((null, null, true, Lobbying.Representative), (c.Starts, c.Ends, DateOnly.TryParse(c.Attributes["déclaré_le"], out _), c.Kind)));
        Assert.All(claims, c => Assert.Contains(c.Org!.Identifiers[0].Value, known));
        // Sans inscrit français connu, personne n'est repris.
        Assert.Empty(Read(new AccreditationsEuropeennes(), "registre-europeen-personnes.xml", []));
    }

    // Il y a plus de vingt-cinq sociétés « Orange » : le département du siège désigne la bonne.
    [Fact]
    public void TheSeatTellsHomonymsApart()
    {
        Assert.Equal("https://recherche-entreprises.api.gouv.fr/search?q=orange&per_page=25&minimal=true&include=siege&departement=92", Assert.Single(new Entreprises().Lookups(["Orange (92)"])).Url);
        var cited = Mention("Orange", new(Organizations.Registration, "1"), (Organizations.Seat, "92"));
        Organization Company(string siren, string seat, string? closed = null) => Mention("ORANGE", new("siren", siren),
            [(Organizations.Asked, "orange|92"), ("departement", seat), .. closed is null ? Array.Empty<(string, string)>() : [(Organizations.Closed, closed)]]);
        var none = new Overrides([], []);
        Assert.Equal("1", Assert.Single(Organizations.Build([cited, Company("1", "92")], none)).Siren);
        // La question posée pour tout le pays reste incomplète. Celle du département l'emporte.
        var everywhere = Mention("ORANGE", new("siren", "3"), (Organizations.Asked, "orange"), (Organizations.Partial, "oui"), ("departement", "92"));
        Assert.Equal("1", Assert.Single(Organizations.Build([cited, everywhere, Company("1", "92")], none)).Siren);
        // Une société fermée avant l'inscription n'est pas l'inscrit. Deux sociétés ouvertes : rien ne tranche.
        Assert.Equal("1", Assert.Single(Organizations.Build([cited, Company("1", "92"), Company("2", "92", "2010-01-01")], none)).Siren);
        Assert.Null(Assert.Single(Organizations.Build([cited, Company("1", "92"), Company("2", "92")], none)).Siren);
    }

    [Theory]
    [InlineData("20090", "2A")]
    [InlineData("20200", "2B")]
    [InlineData("97200", "972")]
    [InlineData("92130", "92")]
    [InlineData("00000", null)]
    [InlineData("L-1511", null)]
    public void AFalsePostcodeGivesNoSeat(string post, string? seat) =>
        Assert.Equal(seat, RegistreEuropeen.Organization("1", "Exemple", post).Attributes.GetValueOrDefault(Organizations.Seat));

    // Le numéro du registre ne dit pas quelle personne morale c'est : il n'empêche pas de la retrouver par son nom.
    [Fact]
    public void ARegistrationNumberIsNotAnIdentity()
    {
        var card = Assert.Single(Organizations.Build([Mention("Engie", new(Organizations.Registration, "1")), Mention("ENGIE", new("siren", "542107651"))], new([], [])));
        Assert.Equal(("542107651", true), (card.Siren, card.Identified));
        // Deux éditions du registre s'accordent entre elles, mais seul le nom les rattache à la personne morale.
        Organization[] twice = [Mention("Engie", new(Organizations.Registration, "1")), Mention("Engie", new(Organizations.Registration, "1")), Mention("ENGIE", new("siren", "542107651"))];
        var members = Assert.Single(Organizations.Build(twice, new([], []))).Members.ToDictionary(m => m.Mention.Id);
        Assert.Equal([false, false, true], twice.Select(m => members[m.Id].Established));
        Assert.Equal(["rattaché par le nom, sans numéro officiel commun"], members[twice[0].Id].Reasons);
        Assert.False(Assert.Single(Organizations.Build([Mention("Engie", new(Organizations.Registration, "1"))], new([], []))).Identified);
    }

    private static Organization Mention(string label, MentionIdentifier identifier, params (string Name, string Value)[] attributes) =>
        new(Guid.NewGuid(), "source", label, label, null, [identifier], attributes.ToDictionary(a => a.Name, a => a.Value)) { FirstSeen = new(2026, 12, 26), LastSeen = new(2026, 12, 26) };

    private static Row[] Read(Source source, string file, HashSet<string>? kept = null) =>
        [.. source.Read(new MemoryStream(Extrait.Bytes(file)), new("e", "https://exemple.test", new(2026, 12, 26)) { Kept = kept ?? [] })];
}
