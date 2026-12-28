using System.Text;
using Demotrack.Core;
using Demotrack.Core.Build;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class OrgNamesTests
{
    // 127 libellés déclarés à la HATVP et 6 composés (« S.N.C.F. », « CNR »…). « autre » : deux organismes que leur nom rapproche à tort.
    private static readonly string[][] Pairs = [.. Encoding.UTF8.GetString(Extrait.Bytes("organismes.csv")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim('\r').Split(';'))];

    [Fact]
    public void RealLabelsAreComparedAsAReaderWould()
    {
        Assert.True(Pairs.SelectMany(p => p.Skip(1)).Distinct().Count() >= 100 && Pairs.Count(p => p[0] == "autre") >= 30);
        var labels = Pairs.SelectMany(p => p.Skip(1)).Distinct().ToArray();
        var cards = Organizations.Build([.. labels.Select(l => new Organization(Ids.From(l), "exemple", l, l, null, [], new Dictionary<string, string>()))], new Overrides([], []))
            .SelectMany((card, i) => card.Members.Select(m => (m.Mention.Label, i))).ToDictionary(m => m.Label, m => m.i);
        Assert.Empty(Pairs.Where(p => cards[p[1]] == cards[p[2]] != (p[0] == "même")).Select(p => string.Join(" ; ", p)));
    }

    [Theory]
    [InlineData("Com des p'tits pains - Gérant", "Gérant", null)]
    [InlineData("Présidente de l'Association des Gîtes et Chambres d'Hôtes labellisés de Haute-Marne.", "Présidente", "association")]
    [InlineData("gérant SARL DURAND", "gérant", "sarl")]
    [InlineData("Gérant salarié", null, null)]
    public void AJobMixedWithTheEmployerIsSetAside(string label, string? role, string? form) =>
        Assert.Equal((role, form), (OrgNames.Read(label).Role, OrgNames.Read(label).Form));

    [Theory]
    [InlineData("sncf", "societe nationale chemins fer francais", true)]
    [InlineData("arec", "agence regionale energie climat ile france", false)]
    public void AnAcronymAbbreviatesTheWholeName(string acronym, string key, bool expected) => Assert.Equal(expected, OrgNames.IsAcronym(acronym, key));
}
