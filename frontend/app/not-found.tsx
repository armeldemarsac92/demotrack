import Link from "next/link";

export default function NotFound() {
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
