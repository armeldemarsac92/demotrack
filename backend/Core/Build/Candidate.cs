using Demotrack.Core.Reading;

namespace Demotrack.Core.Build;

// Une mention prête à rapprocher : des attributs et des identifiants, sans le nom de la source.
internal sealed record Candidate(Guid Id)
{
    internal Name? Name { get; init; }
    internal string? Civility { get; init; }
    internal DateOnly? Birth { get; init; }
    internal IReadOnlyList<MentionIdentifier> Identifiers { get; init; } = [];
    // Repère de l'enregistrement d'origine : deux versions d'un même enregistrement désignent la même personne.
    internal string? Record { get; init; }
    // L'acte officiel qui nomme la personne, ou ceux que la mention cite.
    internal IReadOnlyList<string> Acts { get; init; } = [];
    internal int? FirstYear { get; init; }
    internal int? LastYear { get; init; }

    // La date de naissance ne doit apparaître dans aucun journal.
    public override string ToString() => $"Candidate {Id}";

    internal static Candidate[] Prepare(Inputs inputs)
    {
        var facts = inputs.Facts.Where(f => f.PersonId is not null).ToLookup(f => f.PersonId!.Value);
        return [.. inputs.People.Select(person =>
        {
            var years = facts[person.Id].SelectMany(f => new[] { f.StartsOn?.Year, f.EndsOn?.Year, Year(f.Attributes, "signé_le") })
                .Append(Year(person.Attributes, "déposée_le")).OfType<int>().ToArray();
            return new Candidate(person.Id)
            {
                Name = Names.Read(person.GivenNames, person.FamilyName),
                Civility = person.Civility?.TrimEnd('.').ToLowerInvariant() switch { "m" or "monsieur" => "M.", "mme" or "mlle" or "madame" => "Mme", _ => null },
                Birth = SourceDate.Parse(person.Birth) is { Precision: "day" } birth ? birth.Value : null,
                Identifiers = person.Identifiers,
                Record = $"{person.Source}:{person.Key}",
                Acts = [.. new[] { person.Attributes.GetValueOrDefault("texte"), person.Attributes.GetValueOrDefault("textes_cités") }
                    .OfType<string>().SelectMany(t => t.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Distinct()],
                FirstYear = years.Length == 0 ? null : years.Min(), LastYear = years.Length == 0 ? null : years.Max()
            };
        })];
    }

    private static int? Year(IReadOnlyDictionary<string, string> attributes, string name) => SourceDate.Parse(attributes.GetValueOrDefault(name))?.Value?.Year;
}
