using Demotrack.Core.Build;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class AttachmentsTests
{
    private static string Case(string answer, string key) => $"\n## Rattachement 1\n\n{string.Concat(new[] { "juste", "faux", "impossible à dire" }.Select(a => $"- [{(a == answer ? "x" : " ")}] {a}\n"))}\nRepères : `hatvp` `{key}` `siren` `123456789`\n";

    [Fact]
    public void TheShareStartsWithTheFirstAnswerAndFollowsTheProgram()
    {
        Assert.Null(Attachments.Measure(Attachments.Parse(Case("", "a")), _ => true));
        var cases = Attachments.Parse(Case("juste", "a") + Case("juste", "déplacé") + Case("faux", "b") + Case("faux", "déplacé") + Case("impossible à dire", "c") + Case("", "d"));
        Assert.Equal(new("hatvp", "a", "siren", "123456789", true, true), cases[0]);
        // Un juste sur trois : le juste déplacé est une erreur, le faux déplacé ne compte plus.
        Assert.Equal(new Attachments(6, 5, 1, 2, 1.0 / 3), Attachments.Measure(cases, c => c.Key != "déplacé"));
    }

    [Theory]
    [InlineData(0.94, true)]
    [InlineData(0.95, false)]
    public void AShareBelowTheThresholdIsSaid(double share, bool said) =>
        Assert.Equal(said, new Measures(new Dictionary<string, long>(), 0, 0, 0, 0, null) { Attached = new(100, 100, 0, 0, share) }.Report(null, TimeSpan.Zero).Contains("SOUS LE SEUIL"));
}
