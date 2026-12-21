using System.Text.Json.Serialization;

namespace Demotrack.Canonical.Knowledge;

// A lead belongs to two public people. Its spelling can come from any
// directly corroborated record that is still supported by a public proof.
internal sealed class PersonNameGroup
{
    internal sealed record Member(Guid Id, long ObservationId, string Name, Guid RepresentativeId,
        string DisplayName, string Source, long Revision, string ObservationKey,
        [property: JsonIgnore] DateTime? BirthValue, [property: JsonIgnore] string? BirthPrecision)
    {
        public override string ToString() => $"Name evidence {ObservationId}";

        internal bool CompatibleBirth(Member other)
        {
            if (BirthValue is not { } left || other.BirthValue is not { } right)
                return true;
            if (left.Year != right.Year)
                return false;
            if (BirthPrecision == "year" || other.BirthPrecision == "year")
                return true;
            return left.Month == right.Month &&
                (BirthPrecision == "month" || other.BirthPrecision == "month" || left.Day == right.Day);
        }
    }

    private readonly Member _mostPrecise;
    private readonly bool _conflict;

    private PersonNameGroup(Member root, Member[] members)
    {
        Root = root;
        Members = members;
        // A linked spelling needs an addressable proof. Its date can still
        // rule out a comparison even when we cannot publish that spelling.
        Spellings = members.Where(m => m.Id == root.Id || ObservationReference.CanEncode(m.Source, m.ObservationKey)).ToArray();
        _mostPrecise = members.MaxBy(m => m.BirthPrecision switch
        {
            "day" => 3,
            "month" => 2,
            "year" => 1,
            _ => 0
        })!;
        _conflict = !members.All(_mostPrecise.CompatibleBirth);
    }

    internal Member Root { get; }
    internal Member[] Members { get; }
    internal Member[] Spellings { get; }

    internal bool CanCompare(PersonNameGroup other) =>
        Root.Id != other.Root.Id && !_conflict && !other._conflict && _mostPrecise.CompatibleBirth(other._mostPrecise);

    internal Member? Witness(Guid id, long observation) =>
        Spellings.FirstOrDefault(m => m.Id == id && m.ObservationId == observation);

    internal static Dictionary<Guid, PersonNameGroup> Index(IEnumerable<Member> current)
    {
        var index = new Dictionary<Guid, PersonNameGroup>();
        foreach (var group in current.GroupBy(m => m.RepresentativeId))
        {
            // A missing root, a chain or a cycle cannot contribute another spelling.
            var root = group.FirstOrDefault(m => m.Id == group.Key);
            if (root is null)
                continue;
            var person = new PersonNameGroup(root, group.ToArray());
            foreach (var member in person.Members)
                index.Add(member.Id, person);
        }
        return index;
    }
}
