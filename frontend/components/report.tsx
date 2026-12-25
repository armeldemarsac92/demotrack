import Link from "next/link";
import { Flag } from "lucide-react";

export const contact = () => process.env.DEMOTRACK_RECTIFICATION_EMAIL?.trim();

// Un message déjà adressé, avec la fiche concernée. Sans adresse de contact, la marche à suivre.
export function ReportError({ path }: { path: string }) {
  const to = contact();
  const label = <><Flag size={15} aria-hidden="true" /> Signaler une erreur sur cette page</>;
  return <p className="report">{to
    ? <a className="text-link" href={`mailto:${to}?subject=${encodeURIComponent("Erreur sur Demotrack")}&body=${encodeURIComponent(`Page : ${path}\n\nCe qui est faux :\n\nCe qui le montre :\n`)}`}>{label}</a>
    : <Link className="text-link" href="/methode#rectification">{label}</Link>}</p>;
}
