using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class MarchesTests
{
    private static Row[] Read(string year) => [.. new Marches().Read(new MemoryStream(Extrait.Bytes($"marches-{year}.json")), new(year, "https://exemple.test", new(2026, 12, 14)))];
    private static OrgMention[] Parties(Row[] rows, string number, string role) =>
        [.. rows.OfType<Participation>().Where(p => p.Role == role && p.Activity.Details["numéro"] == number).Select(p => p.Org!)];

    // Le même marché dans les fichiers de 2024 et de 2026 : la même clé, et la seconde modification en plus.
    [Fact]
    public void AContractKeepsItsKeyFromOneEditionToTheNext()
    {
        var (before, after) = (Contract("2024"), Contract("2026"));
        Assert.Equal(before.Key, after.Key);
        Assert.Equal((120000m, "2024-06-28"), (after.Amount, after.Starts!.Raw));
        Assert.Equal((1, 2), (Changes(before).Length, Changes(after).Length));

        static Activity Contract(string year) => Assert.Single(Read(year).OfType<Activity>(), a => a.Details["numéro"] == "20242400502");
        static ContractChange[] Changes(Activity contract) => JsonSerializer.Deserialize<ContractChange[]>(contract.Details[Marches.Changes])!;
    }

    // « 67362039969290 » commence par le SIREN d'une vraie entreprise, mais ce n'est pas un SIRET.
    [Fact]
    public void AWrongNumberIdentifiesNobody()
    {
        var holder = Assert.Single(Parties(Read("2024"), "2024F00022", Marches.Holder));
        Assert.True(BusinessNumbers.IsSiren("673620399"));
        Assert.Equal(("SIRET:67362039969290", 0), (holder.Key, holder.Identifiers.Count));
        Assert.Equal([new Identifier("siret", "40416412100133"), new Identifier("siren", "404164121")], Assert.Single(Parties(Read("2026"), "20263540291100", Marches.Holder)).Identifiers);
    }

    [Fact]
    public void TheOlderFormatIsReadToo()
    {
        var rows = Read("2019");
        var rented = rows.OfType<Activity>().Single(a => a.Details["numéro"] == "202119V1371-0101");
        var change = Assert.Single(JsonSerializer.Deserialize<ContractChange[]>(rented.Details[Marches.Changes])!);
        Assert.Equal(("24", new DateOnly(2022, 1, 28)), (change.Months, SourceDate.Parse(change.Date)!.Value));
        Assert.Equal("ALGECO SAS", rows.OfType<Participation>().Single(p => p.Activity == rented && p.Role == Marches.Holder).Value);
        Assert.Empty(Assert.Single(Parties(rows, "20202020S2164100", Marches.Holder)).Identifiers);
    }

    [Fact]
    public void ARepeatedContractIsReadOnceInItsLastPublication()
    {
        var rows = Read("2024");
        Assert.Equal(3, rows.OfType<Activity>().Count());
        Assert.Equal(2, rows.OfType<Rejection>().Count(r => r.Reason == "marché publié de nouveau dans le même fichier"));
    }

    [Fact]
    public void ANameWrittenInPlaceOfANumberIsNotKept()
    {
        var text = Encoding.UTF8.GetString(Extrait.Bytes("marches-2026.json")).Replace("404 164 121 00133", "50000EXEMPLEALIX", StringComparison.Ordinal);
        var rows = new Marches().Read(new MemoryStream(Encoding.UTF8.GetBytes(text)), new("2026", "https://exemple.test", new(2026, 12, 14))).ToArray();
        Assert.Equal("SIRET:illisible", Assert.Single(Parties(rows, "20263540291100", Marches.Holder)).Key);
        Assert.DoesNotContain(rows, r => $"{r.Key} {r.Excerpt} {r.Locator}".Contains("ALIX", StringComparison.Ordinal));
    }

    // L'établissement va à sa fiche, sinon à la seule fiche de la personne morale. Une fiche qui désigne un autre établissement ne reçoit rien.
    [Fact]
    public void AnEstablishmentFollowsItsOwnCardThenTheLegalUnit()
    {
        var (service, company) = (Named("Service", ("siren", "110001013"), ("siret", "11000101300017")), Named("Entreprise", ("siren", "542107651")));
        var (site, neighbour, branch, wrong) = (Named("", ("siret", "11000101300017"), ("siren", "110001013")), Named("", ("siret", "11000101300025"), ("siren", "110001013")),
            Named("", ("siret", "54210765113030"), ("siren", "542107651")), Named(""));
        var cards = Organizations.Build([service, company], new([], []));
        Assert.Equal([(site.Id, "Service"), (branch.Id, "Entreprise")], OrganizationCard.Follow(cards, [site, neighbour, branch, wrong]).Select(f => (f.Mention.Id, cards[f.Card].Name)));

        static Organization Named(string label, params (string Authority, string Value)[] numbers) =>
            new(Guid.NewGuid(), "essai", label, label, null, [.. numbers.Select(n => new MentionIdentifier(n.Authority, n.Value))], new Dictionary<string, string>());
    }

    [Fact]
    public void ACutFileIsRefused()
    {
        var whole = Extrait.Bytes("marches-2026.json");
        Assert.Throws<JsonException>(() => JsonArray.Read(new MemoryStream(whole[..(whole.Length / 2)])).Count());
        // Un objet plus grand que le tampon.
        var large = JsonSerializer.SerializeToUtf8Bytes(new { marches = new[] { new { objet = new string('a', 3 << 20) }, new { objet = "b" } } });
        Assert.Equal([3 << 20, 1], JsonArray.Read(new MemoryStream(large)).Select(c => c.GetProperty("objet").GetString()!.Length));
    }
}
