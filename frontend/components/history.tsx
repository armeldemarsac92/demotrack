import Link from "next/link";
import { FileText } from "lucide-react";
import { Doubts } from "@/components/doubts";
import { showDay, type Doubt, type Organization, type Reference } from "@/lib/core";

// on : le jour du fait, ou le dernier jour où on l’a constaté. proofs : les pièces qui l’attestent.
type Happening = { on: string; when: string; what: string; other?: Reference; proofs: string[]; doubts: Doubt[] };

const doubtsOf = (item: object) => ("doubts" in item ? (item.doubts as Doubt[]) : []);

// Ce qui est daté dans la vie d’un organisme, du plus ancien au plus récent. Rien n’est déduit : sans date, le fait reste dans les autres rubriques.
export function historyOf({ formerNames, replaces, replacedBy, formerParents, moves, listedNames }: Organization): Happening[] {
  // Deux fiches reliées par un texte et par SIRENE ne donnent qu’une ligne : celle du texte, qui cite son article.
  const told = new Set(moves.filter((move) => move.kind === "remplacement").map((move) => move.other?.id));
  return [
    ...listedNames.map((listed) => ({
      on: listed.from, when: listed.from === listed.to ? `Dans l’annuaire du ${showDay(listed.from)}` : `Dans l’annuaire, du ${showDay(listed.from)} au ${showDay(listed.to)}`,
      what: listed.organization?.name === listed.name ? "Porte le nom" : `Porte le nom « ${listed.name} »${listed.organization ? ", sur la fiche" : ""}`, other: listed.organization ?? undefined, proofs: listed.proofs, doubts: [],
    })),
    ...formerNames.map((former) => ({
      on: former.until, when: former.from ? `Du ${showDay(former.from)} au ${showDay(former.until)}` : `Jusqu’au ${showDay(former.until)}`,
      what: `Porte le nom « ${former.name} »`, proofs: [former.id], doubts: [],
    })),
    ...replaces.filter((old) => !told.has(old.id)).map((old) => ({ on: old.on, when: `Le ${showDay(old.on)}`, what: "Remplace", other: old, proofs: old.proofs, doubts: doubtsOf(old) })),
    ...replacedBy.filter((next) => !told.has(next.id)).map((next) => ({ on: next.on, when: `Le ${showDay(next.on)}`, what: "Remplacé par", other: next, proofs: next.proofs, doubts: doubtsOf(next) })),
    ...formerParents.map((parent) => ({ on: parent.seenOn, when: `Jusqu’au ${showDay(parent.seenOn)} au moins`, what: "Rattaché à", other: parent, proofs: parent.proofs, doubts: parent.doubts })),
    ...moves.map((move) => ({
      on: move.on, when: move.effective ? `Le ${showDay(move.on)}` : `Texte publié le ${showDay(move.on)}`,
      what: { "création": "Créé", suppression: "Supprimé", remplacement: move.newer ? "Remplace" : "Remplacé par", "rattachement par texte": "Rattaché à" }[move.kind] ?? move.kind,
      other: move.other ?? undefined, proofs: [move.proof], doubts: move.doubts,
    })),
  ].sort((a, b) => a.on.localeCompare(b.on));
}

export function History({ organization }: { organization: Organization }) {
  const items = historyOf(organization);
  if (items.length === 0) return null;
  const own = items.flatMap((item) => item.doubts).filter((doubt) => doubt.id === organization.id);
  return (
    <section className="profile-section" aria-labelledby="histoire">
      <h2 id="histoire">Histoire</h2>
      <p>Noms, tutelles et remplacements datés par une pièce, du plus ancien au plus récent. Un changement sans pièce lue ici n’y figure pas.</p>
      {organization.listedNames.length > 0 && <p className="note">L’annuaire de l’administration garde le même numéro à un service qui change de nom. Il arrive aussi qu’il donne ce numéro à un autre service.</p>}
      <Doubts doubts={own} />
      <ol className="timeline">
        {items.map((item) => (
          <li key={`${item.proofs[0]} ${item.what} ${item.other?.id ?? ""}`}>
            <p className="note">{item.when}</p>
            <p>{item.what}{item.other && <> <Link className="text-link" href={`/organisations/${item.other.id}`} prefetch={false}>{item.other.name}</Link></>}</p>
            <Doubts doubts={item.doubts.filter((doubt) => doubt.id !== organization.id)} />
            <p className="proof-links"><FileText size={15} aria-hidden="true" />{item.proofs.map((proof, i) => (
              <Link key={proof} className="text-link" href={`/preuves/${proof}`} prefetch={false}>Pièce{item.proofs.length > 1 && ` ${i + 1}`}<span className="visually-hidden"> : {item.what} {item.other?.name}</span></Link>
            ))}</p>
          </li>
        ))}
      </ol>
      {organization.formerNames.length > 0 && organization.siren && <p className="note">Anciens noms : <a className="text-link" href={`https://annuaire-entreprises.data.gouv.fr/entreprise/${organization.siren}`} rel="noreferrer">base SIRENE, Insee</a></p>}
    </section>
  );
}

// Les successeurs directs. Plusieurs : l’organisme a été divisé, le visiteur choisit.
export const successors = ({ replacedBy, moves }: Organization): Reference[] =>
  [...new Map([...replacedBy, ...moves.filter((move) => move.kind === "remplacement" && !move.newer).flatMap((move) => move.other ?? [])].map(({ id, name }) => [id, { id, name }])).values()];

// La fiche qui porte aujourd’hui le numéro de ce service dans l’annuaire, sous un autre nom.
export const continuedAs = ({ listedNames }: Organization): Reference | null =>
  listedNames.toSorted((a, b) => a.to.localeCompare(b.to)).at(-1)?.organization ?? null;
