using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class ReunionsAssembleeTests
{
    private static string Meeting(string people, string status = "Confirmé", string type = "reunionCommission_type") => $$$"""
        {"reunion": {"@xsi:type": "{{{type}}}", "uid": "RUANR5L17S2025IDC1", "timeStampDebut": "2025-01-15T09:30:00.000+01:00", "cycleDeVie": {"etat": "{{{status}}}"}, "organeReuniRef": "PO1",
            "participants": {"participantsInternes": {"participantInterne": [{{{people}}}]}}, "ODJ": {"convocationODJ": {"item": ["Audition fictive", "Vote d’un rapport"]}, "pointsODJ": null}, "compteRenduRef": null}}
        """;
    private static string One(string actor, string presence) => $$"""{"acteurRef": "{{actor}}", "presence": "{{presence}}"}""";
    private static Row[] Read(string json) => [.. new ReunionsAssemblee().Read(Extrait.ZipOf("json/reunion/RUANR5L17S2025IDC1.json", json), new("17", "https://exemple.test", new(2026, 12, 26)))];
    private static string[] Listed(Row[] rows) => [.. rows.OfType<Participation>().Where(p => p.Person is not null).Select(p => $"{p.Person!.Key} {p.Role}")];

    [Fact]
    public void APublishedListGivesEachPresence()
    {
        var rows = Read(Meeting(string.Join(',', One("PA1", "présent"), One("PA2", "excusé"), One("PA3", "absent"))));
        Assert.Equal(["PA1 présent", "PA2 excusé", "PA3 absent"], Listed(rows));
        var meeting = Assert.Single(rows.OfType<Activity>());
        Assert.Equal(("Audition fictive", new DateOnly(2025, 1, 15), "publiée"), (meeting.Title, meeting.Starts!.Value!.Value, meeting.Details["liste"]));
        Assert.Equal("Audition fictive\nVote d’un rapport", meeting.Details["ordre_du_jour"]);
        Assert.Equal(new Identifier("assemblee:organe", "PO1"), Assert.Single(Assert.Single(rows.OfType<OrgMention>()).Identifiers));
    }

    // Vu en 2025 et 2026 : 252 listes marquent tout le monde absent, faute d'avoir été remplies.
    [Theory]
    [InlineData("absent", "Confirmé")]
    [InlineData("excusé", "Confirmé")]
    [InlineData("présent", "Annulé")]
    public void AListThatWasNotFilledSaysNothing(string other, string status)
    {
        var rows = Read(Meeting($"{One("PA1", other)},{One("PA2", "absent")}", status));
        Assert.Empty(Listed(rows));
        Assert.False(Assert.Single(rows.OfType<Activity>()).Details.ContainsKey("liste"));
    }

    [Fact]
    public void AMemberListedTwiceIsPresentIfOneListSaysSo() =>
        Assert.Equal(["PA1 présent", "PA2 excusé"], Listed(Read(Meeting(string.Join(',', One("PA1", "absent"), One("PA1", "présent"), One("PA2", "absent"), One("PA2", "excusé"))))));

    [Fact]
    public void AMeetingCalledByOneMemberIsNotKept() => Assert.Empty(Read(Meeting(One("PA1", "présent"), type: "reunionInitParlementaire_type")));
}
