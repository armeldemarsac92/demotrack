"use client";

import Link from "next/link";

export default function ErrorPage({ reset }: { reset: () => void }) {
  return (
    <div className="frame standard-page">
      <header className="page-heading">
        <h1>Données indisponibles</h1>
        <p>La page n’a pas pu être chargée. Vous pouvez réessayer dans un instant.</p>
      </header>
      <div className="actions">
        <button className="button button-primary" type="button" onClick={reset}>Réessayer</button>
        <Link className="button button-outline" href="/">Retour à l’accueil</Link>
      </div>
    </div>
  );
}
