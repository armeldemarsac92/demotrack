import { explain, type Doubt } from "@/lib/core";

// Pourquoi un rattachement n'est que probable, fiche par fiche.
export function Doubts({ doubts }: { doubts: Doubt[] }) {
  return doubts.map((doubt) => (
    <p className="note" key={doubt.id}>Rattachement probable de <strong>{doubt.name}</strong>{doubt.reasons.length > 0 && ` : ${explain(doubt.reasons)}`}.</p>
  ));
}
