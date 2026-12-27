import Link from "next/link";
import { ArrowUpRight } from "lucide-react";
import { Doubts } from "@/components/doubts";
import { showDate, type Recusal } from "@/lib/core";

// Les sujets qu'un décret a retirés à un ministre, avec le texte officiel et la pièce.
export function Recusals({ recusals }: { recusals: Recusal[] }) {
  return (
    <section className="profile-section" aria-labelledby="deports">
      <h2 id="deports">Sujets confiés à un autre ministre</h2>
      <p>Pour prévenir un conflit d’intérêts, un décret peut écarter un ministre d’un sujet. Ce n’est pas une faute : la loi le demande.</p>
      <ul className="hierarchy">
        {recusals.map((item) => (
          <li key={item.id}>
            <strong>{item.office.charAt(0).toUpperCase() + item.office.slice(1)}</strong>
            <p className="note">Décret signé{item.signed && ` le ${showDate(item.signed)}`}{item.ended ? `, abrogé${item.end ? ` le ${showDate(item.end)}` : ""}` : ". Aucune abrogation connue"}.
              {item.repeal && <>{" "}<Link className="text-link" href={`/preuves/${item.repeal}`} prefetch={false}>Décret qui l’abroge<span className="visually-hidden"> : {item.ended}</span></Link></>}</p>
            <Doubts doubts={item.doubts} />
            <p>{item.text}</p>
            <p>
              <a className="text-link" href={item.url} rel="noreferrer">Texte officiel<span className="visually-hidden"> : {item.title}</span><ArrowUpRight size={15} aria-hidden="true" /></a>{" "}
              <Link className="text-link" href={`/preuves/${item.id}`} prefetch={false}>Pièce<span className="visually-hidden"> : {item.title}</span></Link>
            </p>
            {item.missing && <p className="note">Lien du registre : {item.missing}.</p>}
          </li>
        ))}
      </ul>
    </section>
  );
}
