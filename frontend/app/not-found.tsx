import Link from "next/link";
import { connection } from "next/server";

// A withdrawn reference or a pending edition can become available again.
export default async function NotFound() {
  await connection();
  return (
    <div className="frame standard-page">
      <header className="page-heading">
        <h1>Page introuvable</h1>
        <p>Cette adresse ne correspond à aucune page ou fiche disponible.</p>
      </header>
      <Link className="button button-primary" href="/recherche">Rechercher dans Demotrack</Link>
    </div>
  );
}
