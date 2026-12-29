using System.Text.Json.Serialization;

namespace Demotrack.Core.Api;

internal sealed record DateShown(string? Raw, DateOnly On, string Precision);
internal sealed record Reference(Guid Id, string Name);
internal sealed record GroupShown(Guid Id, string Name, Guid Proof);
// Un lien entre deux organismes, avec les faits qui l'attestent : chacun ouvre sa pièce.
internal sealed record LinkShown(Guid Id, string Name, Guid[] Proofs, Doubt[] Doubts);
// Un rattachement que la source ne donne plus, avec la dernière date où elle le donnait.
internal sealed record FormerLink(Guid Id, string Name, Guid[] Proofs, DateOnly SeenOn, Doubt[] Doubts);
// Id : la mention du répertoire, qui ouvre sa pièce.
internal sealed record Registered(Guid Id, string Number, DateOnly? Created, DateOnly? Closed);
internal sealed record FormerName(Guid Id, string Name, DateOnly? From, DateOnly Until);
internal sealed record Succession(Guid Id, string Name, Guid[] Proofs, DateOnly On);
// Un nom que l'annuaire a donné à ce service. Organization : la fiche qui le porte, quand ce n'est pas celle-ci. Proofs : les mentions qui donnent la première et la dernière date.
internal sealed record ListedName(Guid[] Proofs, string Name, Reference? Organization, DateOnly From, DateOnly To);
// Proofs : les mentions qui donnent la première et la dernière date.
internal sealed record Presence(DateOnly From, DateOnly To, bool Current, Guid[] Proofs);

// La pièce d'un fait. Url mène à la page exacte quand le producteur en a une, sinon au fichier.
internal sealed record ProofShown(Guid Id, string Source, string Url, bool Exact, string License, DateOnly? EditionOn, DateOnly CheckedOn,
    string Locator, string Excerpt, string[] Proves, string Level)
{
    // Pourquoi cette pièce est rattachée à cette personne, quand ce n'est que probable.
    public string[]? Reasons { get; init; }
    // La signature du ministre qui compose son cabinet : le texte de la nomination ne le nomme pas.
    public string? Signature { get; init; }
    // La signature d'un acte qui ne donne pas la date d'effet de la nomination, ou de la fin.
    [JsonIgnore] public DateOnly? StartSigned { get; init; }
    [JsonIgnore] public DateOnly? EndSigned { get; init; }
}

// Une date déclarée qu'un acte contredit. Side : début ou fin. Signed : l'acte n'a pas de date d'effet, Act est sa signature.
// Declared : la date écartée, quand l'acte et le parcours attestent la même fonction. Sinon, elle est restée dans la période.
internal sealed record OverruledShown(string Side, DateShown Act, bool Signed, DateShown? Declared);

// State : en cours, terminée, à venir ou fin inconnue. FirstSeen et SeenOn : la première et la dernière date où une pièce dit la fonction exercée.
internal sealed record EpisodeShown(Guid Id, string Kind, string Title, Reference Person, Reference? Organization, Reference? Employer,
    DateShown? Start, DateShown? End, string State, DateOnly FirstSeen, DateOnly SeenOn, string Level, ProofShown[] Proofs)
{
    // Pourquoi l'organisme cité est rattaché à cette fiche, quand ce n'est que probable : souvent son seul nom.
    public string[]? OrganizationReasons { get; init; }
    // Pourquoi le ministre ou l'élu servi est rattaché à cette fiche, quand ce n'est que probable.
    public string[]? EmployerReasons { get; init; }
    // Disponibilité, détachement, réintégration, maintien, intérim ou retraite, d'après les actes. « Annoncée » : aucun décret relié.
    public string[] Situations { get; init; } = [];
    // Les dates que donne un acte officiel, quand elles contredisent celles d'un parcours publié.
    public OverruledShown[] Overruled { get; init; } = [];
}

internal sealed record MatchShown(string Source, string Name, string Level, string[] Reasons);
internal sealed record HomonymShown(Guid Id, string Name, EpisodeShown? Latest);
internal sealed record PersonShown(Guid Id, string Name, string GivenNames, string FamilyName, string? UsageName, string Level, bool Overridden,
    MatchShown[] Matches, HomonymShown[] Homonyms, bool Votes, bool Amendments, bool Questions, bool Speeches, bool Works, bool Presences, bool Colleagues,
    RecusalShown[] Recusals, EpisodeShown[] Episodes);
// Un sujet dont un ministre s'est écarté par décret. Ended : le décret qui y a mis fin. Repeal : sa pièce.
internal sealed record RecusalShown(Guid Id, string Title, string Office, string Text, DateShown? Signed, DateShown? End, string? Ended,
    Guid? Repeal, string Url, string? Missing, Doubt[] Doubts);
// Une administration placée sous l'autorité d'un ministre, et chaque décret qui le dit.
internal sealed record Authority(Guid Id, string Name, Succession[] Acts, Doubt[] Doubts);
// Ce qu'un texte a changé à cet organisme : création, suppression, remplacement ou rattachement. Newer : cet organisme est le nouveau service, ou celui qui est rattaché.
// Effective : On est la date d'effet écrite dans le texte. Sinon c'est celle de sa publication, et Phrase est ce qu'il dit de son entrée en vigueur.
internal sealed record MoveShown(string Kind, bool Newer, Reference? Other, DateOnly On, bool Effective, string? Phrase, string Act, Guid[] Proofs, Doubt[] Doubts);
internal sealed record OrganizationShown(Guid Id, string Name, string? Kind, string? Sector, string? SectorLevel, string? SectorReason,
    Guid? SectorProof, string? Siren, string? SirenLevel, Guid? SirenProof, Reference[] SameLegalUnit, bool Identified, bool Overridden, string[] Names,
    LinkShown[] Parents, LinkShown[] Children, FormerLink[] FormerParents, FormerLink[] FormerChildren, Registered? Association,
    FormerName[] FormerNames, Succession[] Replaces, Succession[] ReplacedBy, Authority[] Under, Authority[] Over, MoveShown[] Moves, Presence? Listed, ListedName[] ListedNames, long Total, EpisodeShown[] Episodes);
// File et Sha256 : le fichier lu, que le repère situe. Son empreinte prouve qu'il n'a pas changé.
// Elle atteste une fonction, un lien entre deux organismes, un changement de nom ou l'inscription d'une association.
internal sealed record EvidenceShown(ProofShown Proof, string File, string Sha256, EpisodeShown? Episode, StatementShown? Statement)
{
    public RenamingShown? Renaming { get; init; }
    public FormerSectorShown? FormerSector { get; init; }
    public RegistrationShown? Registration { get; init; }
    public ListingShown? Listing { get; init; }
    public ActivityShown? Activity { get; init; }
}
// Une activité, telle que sa ligne la montre.
// Person et Role : quand la pièce vise la ligne d'une personne, comme une présence à une réunion.
internal sealed record ActivityShown(Guid Id, string Kind, string Title, DateShown? Date, Reference? Person, string? Role);
// Un organisme inscrit dans un référentiel. First : la première édition lue où cette inscription figure, si ce n'est pas la pièce elle-même.
internal sealed record ListingShown(Reference Organization, string Label, string? Siren, DateOnly From, DateOnly To, EditionShown? First, bool Namesake);
internal sealed record EditionShown(DateOnly On, string File, string Sha256);
internal sealed record RegistrationShown(Reference Organization, Registered Association);
internal sealed record FormerSectorShown(Reference Organization, string Sector, DateOnly Until);
internal sealed record RenamingShown(string Name, string Next, DateOnly Until);
internal sealed record StatementShown(string Kind, Reference From, Reference To, DateOnly? Start, Doubt[] Doubts);
