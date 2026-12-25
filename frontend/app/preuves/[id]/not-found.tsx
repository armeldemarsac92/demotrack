import Link from "next/link";

export default function MissingProof() {
  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <h1>Cette pièce n’est plus en ligne</h1>
        <p>Elle a été retirée à la demande d’une personne, ou remplacée par une version plus récente. Les faits qu’elle était seule à attester ont disparu avec elle.</p>
      </header>
      <Link className="button button-primary" href="/recherche">Chercher une personne ou un organisme</Link>
    </div>
  );
}
