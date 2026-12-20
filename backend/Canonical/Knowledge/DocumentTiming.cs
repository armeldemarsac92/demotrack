using Demotrack.Canonical.Ingestion;

namespace Demotrack.Canonical.Knowledge;

internal sealed record SectionTiming(string Section, long Document, Guid Binding, Guid Attempt, int Generation, string Verdict,
    string Authorization, string Destination);

// The producer supplies the complete register. A partial selection is never itself a register.
internal sealed record DocumentTiming(string[] Sections, Guid[] Readings, Guid[] Checks)
{
    internal static DocumentTiming? ConfirmAbsence(string[] required, IEnumerable<SectionTiming> reviews)
    {
        if (required.Length == 0 || required.Any(string.IsNullOrWhiteSpace) || required.Distinct().Count() != required.Length)
            return null;

        var bySection = reviews.ToLookup(r => r.Section);
        var readings = new List<Guid>();
        var checks = new List<Guid>();
        foreach (var section in required)
        {
            var answers = bySection[section].ToArray();
            if (answers.Any(r => r.Verdict != "sans_mention"))
                return null;

            var pair = (from reading in answers
                        where reading.Generation == DecisionReview.Question("temporalite").Generation
                        from check in answers
                        where check.Generation == DecisionReview.Question("controle-temporalite").Generation
                            && reading.Document == check.Document && reading.Attempt != check.Attempt
                            && reading.Binding != check.Binding
                        orderby reading.Binding, check.Binding
                        select (reading.Binding, Check: check.Binding)).FirstOrDefault();
            if (pair.Binding == Guid.Empty || pair.Check == Guid.Empty)
                return null;
            readings.Add(pair.Binding);
            checks.Add(pair.Check);
        }
        if (readings.Concat(checks).Distinct().Count() != required.Length * 2)
            return null;
        return new(required, [.. readings], [.. checks]);
    }
}
