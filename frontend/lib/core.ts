import { cache } from "react";

// Ce que rend l'API de lecture (backend/Core/Api/Reads.cs).
export type PartialDate = { raw: string | null; on: string; precision: "day" | "month" | "year" };
export type Reference = { id: string; name: string };
export type Link = Reference & { proofs: string[]; doubts: Doubt[] };
// Un rattachement que la source ne donne plus, et la dernière date où elle le donnait.
export type FormerLink = Link & { seenOn: string };
export type Succession = Reference & { proofs: string[]; on: string };
export type Level = "établi" | "probable";
export type Proof = {
  id: string; source: string; url: string; exact: boolean; license: string; editionOn: string | null; checkedOn: string;
  locator: string; excerpt: string; proves: string[]; level: Level; reasons: string[] | null; signature: string | null;
};
// Une date déclarée qu'un acte contredit. signed : l'acte n'a pas de date d'effet, act est sa signature. declared : la date écartée de la période, quand les deux pièces attestent la même fonction.
export type Overruled = { side: "début" | "fin"; act: PartialDate; signed: boolean; declared: PartialDate | null };
export type Episode = {
  id: string; kind: string; title: string; person: Reference; organization: Reference | null; employer: Reference | null;
  start: PartialDate | null; end: PartialDate | null; state: "en cours" | "terminée" | "à venir" | "fin inconnue";
  firstSeen: string; seenOn: string; level: Level; proofs: Proof[]; organizationReasons: string[] | null; employerReasons: string[] | null; situations: string[]; overruled: Overruled[];
};
// Un sujet dont un ministre s'est écarté par décret. ended : le décret qui y a mis fin. missing : pourquoi l'article officiel manque.
export type Recusal = { id: string; title: string; office: string; text: string; signed: PartialDate | null; end: PartialDate | null; ended: string | null; repeal: string | null; url: string; missing: string | null; doubts: Doubt[] };
export type Passage = { before: Episode; after: Episode; months: number | null; level: Level; doubts: string[] };
export type Passages = { total: number; established: number; probable: number; items: Passage[]; flows: Flows };
// Chaque nombre est celui de la liste filtrée de même. key : un type de fonction, ou un organisme.
export type Flows = { offices: { key: string; name: string; total: number }[]; organizations: { key: string; name: string; total: number }[]; links: { office: string; organization: string; total: number }[] };
// present, excused, absent : d'après les listes publiées. held : réunions tenues par les mêmes organes, listed : celles dont la liste est publiée.
export type Presences = {
  name: string; total: number; present: number; excused: number; absent: number; held: number; listed: number;
  items: { id: string; title: string; date: PartialDate | null; presence: string; body: Reference | null; source: string }[]; files: FileRead[];
};
export type Person = {
  id: string; name: string; givenNames: string; familyName: string; usageName: string | null; level: Level; overridden: boolean;
  matches: { source: string; name: string; level: Level; reasons: string[] }[];
  homonyms: { id: string; name: string; latest: Episode | null }[];
  votes: boolean; amendments: boolean; questions: boolean; speeches: boolean; works: boolean; presences: boolean; colleagues: boolean;
  recusals: Recusal[];
  episodes: Episode[];
};
// Une administration sous l'autorité d'un ministre, avec chaque décret d'attributions. name : le titre du décret.
export type Authority = { id: string; name: string; acts: Succession[]; doubts: Doubt[] };
// Ce qu'un texte du Journal officiel a changé à un service. newer : la fiche est le nouveau service, ou celui qui est rattaché. effective : la date d'effet est écrite, sinon c'est celle de la publication, et phrase est ce que le texte dit de son entrée en vigueur.
export type Move = { kind: string; newer: boolean; other: Reference | null; on: string; effective: boolean; phrase: string | null; act: string; proofs: string[]; doubts: Doubt[] };
// Un nom que l'annuaire a donné à ce service. organization : la fiche qui le porte, quand ce n'est pas celle-ci. id : la pièce.
export type ListedName = { proofs: string[]; name: string; organization: Reference | null; from: string; to: string };
export type Organization = {
  id: string; name: string; kind: string | null; sector: string | null; sectorLevel: Level | null; sectorReason: string | null; sectorProof: string | null; siren: string | null; sirenLevel: Level | null; sirenProof: string | null; sameLegalUnit: Reference[]; identified: boolean; overridden: boolean; names: string[];
  parents: Link[]; children: Link[]; formerParents: FormerLink[]; formerChildren: FormerLink[]; association: { id: string; number: string; created: string | null; closed: string | null } | null; formerNames: { id: string; name: string; from: string | null; until: string }[]; replaces: Succession[]; replacedBy: Succession[];
  under: Authority[]; over: Authority[]; moves: Move[];
  listed: { from: string; to: string; current: boolean; proofs: string[] } | null;
  listedNames: ListedName[]; total: number; episodes: Episode[];
};
export type Evidence = {
  proof: Proof; file: string; sha256: string; episode: Episode | null;
  statement: { kind: string; from: Reference; to: Reference; start: string | null; doubts: Doubt[] } | null;
  renaming: { name: string; next: string; until: string } | null;
  formerSector?: { organization: Reference; sector: string; until: string } | null;
  registration: { organization: { id: string; name: string }; association: { number: string; created: string | null; closed: string | null } } | null;
  listing: { organization: Reference; label: string; siren: string | null; from: string; to: string; first: { on: string; file: string; sha256: string } | null; namesake: boolean } | null;
  activity: { id: string; kind: string; title: string; date: PartialDate | null; person: Reference | null; role: string | null } | null;
};
// Un scrutin. published : le compte annoncé. named : le nombre de votants nommés.
export type Ballot = {
  key: string; number: string; title: string; date: PartialDate | null; outcome: string | null; type: string | null; everyVoteNamed: boolean; onlyFrench: boolean;
  tallies: { position: string; published: number | null; named: number }[];
  // group : le groupe politique le jour du scrutin.
  votes: { official: string; person: Reference | null; position: string; note: string | null; group: (Reference & { proof: string }) | null }[];
  source: string; url: string; license: string; editionOn: string | null; checkedOn: string; locator: string; file: string; sha256: string; bill: BillListed | null;
};
export type FileRead = { source: string; license: string; editionOn: string | null; checkedOn: string; file: string; sha256: string };
// law : le numéro de la loi promulguée.
export type BillListed = { key: string; title: string; procedure: string | null; filed: PartialDate | null; enacted: PartialDate | null; law: string | null; lawTitle: string | null };
export type Bills = { total: number; items: BillListed[]; files: FileRead[] };
export type Carrier = { official: string; person: Reference | null; role: string };
// amendments : le nombre d'amendements par sort publié.
export type Bill = {
  bill: BillListed; url: string; lawUrl: string | null; sponsors: Carrier[]; locator: string; files: FileRead[];
  steps: { id: string; key: string; stage: string; chamber: string | null; title: string; date: PartialDate | null; outcome: string | null; body: string | null; url: string | null; carriers: Carrier[] }[];
  ballots: { key: string; number: string; title: string; date: PartialDate | null; outcome: string | null; source: string }[];
  amendments: { source: string; status: string | null; count: number }[];
};
// total : les votes retenus par la recherche. items : une page de la liste.
export type Votes = {
  name: string; total: number;
  items: { key: string; number: string; title: string; date: PartialDate | null; position: string; note: string | null; outcome: string | null; source: string; url: string; group: (Reference & { proof: string }) | null }[];
  files: FileRead[];
};
// authored et cosigned : les totaux. items : une page de la liste demandée.
export type Amendments = {
  name: string; authored: number; cosigned: number;
  items: { id: string; key: string; title: string; place: string | null; date: PartialDate | null; status: string | null; url: string | null; bill: string | null; billUrl: string | null; decided: string | null; under: boolean; parent: string | null; parentUrl: string | null }[];
  files: FileRead[];
};
// days : le délai de la réponse, ou le temps écoulé sans réponse.
export type Questions = {
  name: string; total: number; unanswered: number;
  items: { id: string; key: string; number: string; title: string; type: string | null; theme: string | null; minister: string | null; asked: PartialDate | null; closed: PartialDate | null; status: string | null; waiting: boolean; days: number | null; source: string; url: string }[];
  files: FileRead[];
};
// roles : les rôles tenus au Parlement européen, avec ce que la recherche retient pour chacun. role : celui des items.
export type EuropeanWorks = {
  name: string; role: string | null; roles: { role: string; count: number }[];
  items: { id: string; title: string; number: string | null; type: string | null; on: PartialDate | null; url: string | null; excerpt: string }[]; files: FileRead[];
};
// from et to : la période où les deux fonctions sont sûrement exercées ensemble. total : les collègues possibles, dont les premiers seulement sont donnés.
export type Colleagues = { workplaces: { organization: Reference; mine: Episode[]; total: number; colleagues: { theirs: Episode; from: string; to: string }[] }[] };
// year : null quand la date publiée est impossible. median : le montant du milieu, pour les marchés.
export type Year = { year: number | null; count: number; median: number | null };
// declared et served : les totaux. targets : des catégories de responsables, jamais des personnes.
export type Registration = {
  id: string; number: string; since: PartialDate | null; left: string | null; registrants: Reference[]; clients: Reference[]; category: string | null; represents: string | null; subjects: string[];
  measure: string | null; amount: string | null; year: string | null; staff: string | null; fullTime: string | null; url: string; doubts: Doubt[];
};
export type Brussels = { registered: Registration[]; served: Registration[]; files: FileRead[] };
// Les rencontres de la Commission européenne, et les auditions de l’Assemblée : guests sont alors les organismes représentés, hosts les personnes entendues.
export type Meetings = {
  name: string; total: number; files: FileRead[];
  items: {
    id: string; subject: string; date: PartialDate | null; service: string; place: string | null; guests: Reference[]; others: string[];
    hosts: { id: string; name: string; office: string | null }[]; doubts: Doubt[];
    hour: string | null; before: { id: string; subject: string; seen: string }[]; left: string | null; kind: string; until: PartialDate | null;
  }[];
};
export type Lobbies = {
  name: string; declared: number; served: number; years: Year[];
  means: { id: string; from: PartialDate; to: PartialDate; spending: string; staff: string | null; url: string; subjects: { name: string; actions: number }[] }[];
  clients: { id: string; name: string; actions: number; doubt: string[] | null }[];
  items: { id: string; key: string; subject: string; from: PartialDate | null; to: PartialDate | null; declarants: Reference[]; clients: Reference[]; own: boolean; targets: string[]; decisions: string[]; actions: string[]; url: string; doubts: Doubt[] }[];
  files: FileRead[];
};
// awarded et won : les totaux. id : null quand aucune fiche ne porte ce numéro.
export type Party = { id: string | null; name: string | null; number: string };
export type Contracts = {
  name: string; awarded: number; won: number; years: Year[];
  items: {
    id: string; key: string; number: string; subject: string; date: PartialDate | null; amount: number | null; months: string | null; nature: string | null; procedure: string | null;
    buyers: Party[]; holders: Party[]; changes: { date: PartialDate | null; subject: string | null; amount: string | null; months: string | null; holders: string | null }[];
  }[];
  files: FileRead[];
};
// name : le nom écrit dans le dépôt. closed : la clôture de l'exercice.
export type Account = { id: string; name: string; closed: PartialDate; source: string; url: string; locator: string };
// Head : la tête du groupe, quand la mère directe n'est pas déclarée.
export type Company = { id: string; name: string; since: string | null; declared: string | null; head: boolean; proof: string; left: string | null };
export type Group = { parents: Company[]; children: Company[] };
export type Accounts = { items: Account[]; files: FileRead[] };
// steps : vide quand aucun chemin n'est trouvé. total : les fonctions qui relient les deux fiches, episodes : les plus récentes.
export type Node = { kind: "personne" | "organisme" | "activité"; id: string; name: string };
export type Path = {
  from: Node; to: Node;
  steps: {
    from: Node; to: Node; total: number; episodes: Episode[]; ties: { kind: string; upward: boolean; on: string | null; seenOn: string | null; proof: string; doubts: Doubt[] }[];
    // Les activités partagées, par type. total : leur nombre. activities : les plus récentes. Les rôles sont vides du côté d'une activité.
    shared: { kind: string; total: number; first: number | null; last: number | null; level: string; activities: { id: string; title: string; date: PartialDate | null; fromRoles: string[]; toRoles: string[] }[]; doubts: Doubt[] }[];
  }[];
  // Les types de lien présents dans les données. chosen : le chemin peut passer par eux.
  kinds: { kind: string; chosen: boolean }[];
};
// Les liens d'un même type entre deux fiches. first et last : leurs années. proof : la pièce la plus récente.
// Une fiche dont le rattachement à une pièce n'est que probable, et pourquoi.
export type Doubt = { id: string; name: string; reasons: string[] };
export type LinkBy = { kind: string; total: number; first: number | null; last: number | null; level: string; proof: string; doubts: Doubt[] };
// total : les fiches reliées par ce type. items : les plus reliées, ou une page quand un seul type est demandé.
export type Links = { card: Node; groups: { kind: string; total: number; items: { card: Node; link: LinkBy }[] }[]; kinds: Path["kinds"] };
export type Common = { from: Node; to: Node; direct: Path["steps"][number]; total: number; items: { card: Node; from: LinkBy[]; to: LinkBy[] }[]; kinds: Path["kinds"] };
// key : « marché:titulaire », ou une fonction, « mandat ». cards : les fiches qui ont ce rôle.
export type Role = { key: string; kind: string; role: string | null; cards: number };
export type Held = Omit<LinkBy, "kind">;
export type Crossings = { roles: Role[]; total: number; items: { card: Node; first: Held; second: Held }[] };
export type Found = {
  kind: "personne" | "organisme"; id: string; name: string; match: string;
  type: string | null; parent: string | null; people: number | null; latest: Episode | null;
};
export type State = {
  online: { id: number; startedAt: string } | null;
  figures: { people: number; organizations: number; unidentified: number; episodes: number; precision: number | null; recall: number | null; manualPrecision: number | null; manualPairs: number | null; associations: number | null; numbered: number | null } | null;
  sources: { source: string; license: string; checkedAt: string; since: string | null; publishedOn: string | null; rows: number | null }[];
};

export const PAGE_SIZE = 100;

// Une source dont le fichier gardé réunit plusieurs fichiers du producteur : son empreinte n’est pas celle du fichier en ligne.
export const extracts: Record<string, string> = {
  groupes: "Demotrack garde un extrait de deux fichiers du registre, de la même date : les liens entre sociétés, et leurs noms avec leur SIREN. L’empreinte est celle de cet extrait.",
};

export const sourceNames: Record<string, string> = {
  "conseil-des-ministres": "Comptes rendus du Conseil des ministres (Élysée)",
  entreprises: "Répertoire SIRENE des entreprises",
  associations: "Répertoire national des associations",
  "sirene-historique": "Historique SIRENE (Insee)",
  groupes: "Registre mondial des entités juridiques (GLEIF)",
  communes: "Répertoire des communes (INSEE et DGCL)",
  operateurs: "Opérateurs de l’État (Direction du budget)",
  bodacc: "Annonces commerciales (BODACC)",
  "parlement-europeen": "Parlement européen (portail de données)",
  "parlement-europeen-textes": "Textes du Parlement européen",
  "parlement-europeen-questions": "Questions des eurodéputés",
  "parlement-europeen-interventions": "Interventions au Parlement européen",
  "parlement-europeen-amendements": "Amendements au Parlement européen",
  "parlement-europeen-votes": "Votes et séances du Parlement européen",
  dila: "Annuaire de l’administration",
  hatvp: "Déclaration à la HATVP",
  assemblee: "Assemblée nationale",
  "assemblee-scrutins": "Scrutins de l’Assemblée nationale",
  "assemblee-dossiers": "Dossiers législatifs (Assemblée nationale)",
  "assemblee-amendements": "Amendements de l’Assemblée nationale",
  "assemblee-amendements-archives": "Amendements de l’Assemblée nationale, 2012-2024",
  senat: "Sénat",
  "senat-tableaux": "Sénat (tableaux des sénateurs)",
  "senat-scrutins": "Scrutins du Sénat",
  marches: "Marchés publics (données essentielles)",
  "comptes-associations": "Comptes déposés (Journal officiel des associations)",
  "comptes-societes": "Comptes déposés (BODACC)",
  "conseillers-regionaux": "Conseillers régionaux (Répertoire national des élus et région Île-de-France)",
  lobbying: "Répertoire du lobbying (HATVP)",
  agendas: "Agendas publics (Élysée et ministères)",
  "rencontres-commission": "Rencontres publiées par la Commission européenne",
  "registre-europeen": "Registre de transparence de l’Union européenne",
  "registre-europeen-personnes": "Personnes accréditées au Parlement européen (registre de transparence)",
  "senat-amendements": "Amendements du Sénat",
  deports: "Registre des déports",
  "assemblee-reunions": "Réunions de l’Assemblée",
  "assemblee-questions": "Questions des députés",
  "assemblee-interventions": "Comptes rendus de l’Assemblée",
  "assemblee-debats": "Comptes rendus de l’Assemblée au Journal officiel, 2011-2022",
  "senat-interventions": "Comptes rendus du Sénat",
  "senat-questions": "Questions des sénateurs",
  jorf: "Journal officiel",
  biographies: "Équipe et biographies de l’Élysée",
  "ecologie-biographies": "Notices des ministres de la Transition écologique",
  "bercy-biographies": "Communiqués de nomination de Bercy",
  "rapports-annuels": "Rapports annuels des grands groupes",
  rne: "Répertoire national des élus",
};

// L'état du service n'appartient à aucun calcul : il est rendu tel quel.
export async function readState(): Promise<State> {
  const response = await fetch(new URL("/api/etat", process.env.DEMOTRACK_API_URL ?? "http://localhost:5080"), { cache: "no-store", signal: AbortSignal.timeout(10_000) });
  if (!response.ok) throw new Error(`Réponse API ${response.status}`);
  return response.json();
}

// Rend null quand la fiche n'existe pas ou n'existe plus.
export const readCore = cache(async <T>(path: string): Promise<T | null> => {
  const response = await fetch(new URL(`/api/${path}`, process.env.DEMOTRACK_API_URL ?? "http://localhost:5080"), {
    cache: "no-store", signal: AbortSignal.timeout(10_000), headers: { Accept: "application/json" },
  });
  if (response.status === 404) return null;
  if (!response.ok) throw new Error(`Réponse API ${response.status}`);
  return (await response.json()).data;
});

export const pathOf = (node: Pick<Node, "kind" | "id">) => `/${{ personne: "personnes", organisme: "organisations", "activité": "preuves" }[node.kind]}/${node.id}`;

export const isId = (id: string) => /^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i.test(id);

// Le calcul ajoute un score à chaque raison. Le visiteur lit la raison seule.
export const explain = (reasons: string[]) => reasons.map((reason) => reason.replace(/ [+−]\d+(,\d+)?/g, "").replaceAll(" ; ", ", ")).join(", ");

// La dernière fonction et sa période, en une ligne : de quoi reconnaître une personne.
export const summarize = (latest: Episode | null) => latest
  ? `${capital(latest.title)}${latest.organization ? `, ${latest.organization.name}` : ""} · ${showPeriod(latest)}` : "Aucune fonction documentée";

export const isActive = (episode: Episode) => episode.state === "en cours" || episode.state === "à venir";

const formats = {
  day: new Intl.DateTimeFormat("fr-FR", { dateStyle: "long", timeZone: "UTC" }),
  month: new Intl.DateTimeFormat("fr-FR", { month: "long", year: "numeric", timeZone: "UTC" }),
  year: new Intl.DateTimeFormat("fr-FR", { year: "numeric", timeZone: "UTC" }),
};

// Une date garde la précision de sa source : « juin 2022 » ne devient jamais « 1er juin 2022 ».
export function showDate({ on, precision }: { on: string; precision: PartialDate["precision"] }, article = "") {
  const text = formats[precision].format(new Date(on)).replace(/^1 /, "1er ");
  return article && precision === "day" ? `${article}${text}` : text;
}

export const showDay = (on: string) => showDate({ on, precision: "day" });

// Les dates où une pièce dit la fonction exercée ne sont pas celles du contrat : elles sont données comme des observations.
export function showPeriod({ start, end, state, firstSeen, seenOn }: Pick<Episode, "start" | "end" | "state" | "firstSeen" | "seenOn">) {
  const seen = firstSeen === seenOn ? `le ${showDay(seenOn)}` : `du ${showDay(firstSeen)} au ${showDay(seenOn)}`;
  if (start && end) return start.on === end.on && start.precision === end.precision ? capital(showDate(start, "le "))
    : `${capital(showDate(start))} – ${showDate(end)}`;
  if (end) return `Jusqu’${end.precision === "day" ? `au ${showDate(end)}` : `en ${showDate(end)}`}`;
  if (state === "terminée") return start ? `Depuis ${showDate(start, "le ")}, terminée à une date inconnue` : `Terminée, dates inconnues`;
  if (state === "à venir") return `À partir ${start!.precision === "day" ? "du" : "de"} ${showDate(start!)}`;
  if (state === "en cours") return start ? `Depuis ${showDate(start, "le ")}` : `Attestée ${seen}, début inconnu`;
  return start ? `Début : ${showDate(start)}, fin inconnue` : `Attestée ${seen}, période exacte inconnue`;
}

export const capital = (text: string) => text.charAt(0).toUpperCase() + text.slice(1);

// Deux écritures qui ne diffèrent que par la casse, les accents ou la ponctuation se valent.
export const plain = (text: string) => text.normalize("NFD").replace(/[^a-z0-9]/gi, "").toLowerCase();
