import { Suspense } from "react";
import { connection } from "next/server";
import Link from "next/link";
import { ArrowRight, ArrowRightLeft, BookOpen, Building2, Compass, FileText, Shapes, UsersRound } from "lucide-react";
import { FeaturedNetwork } from "@/components/network";
import { SearchForm } from "@/components/search-form";
import { readState, type State } from "@/lib/core";

const entries = [
  { href: "/explorer", name: "Explorer", text: "Suivre les liens de fiche en fiche, dans un graphe.", Icon: Compass },
  { href: "/recherche?type=personne", name: "Personnes", text: "Toute une carrière sur une seule fiche.", Icon: UsersRound },
  { href: "/recherche?type=organisme", name: "Organismes", text: "Qui y a exercé, ses marchés, son lobbying.", Icon: Building2 },
  { href: "/passages", name: "Passages", text: "Entre public et privé, entre cabinet et lobbying.", Icon: ArrowRightLeft },
  { href: "/textes", name: "Textes de loi", text: "Leur parcours, leurs votes et leurs amendements.", Icon: FileText },
  { href: "/croisements", name: "Croisements", text: "Les fiches qui ont deux rôles à la fois.", Icon: Shapes },
];

// Sans réponse, l'accueil reste utilisable : seuls les nombres manquent.
async function Figures() {
  const figures: State["figures"] = await readState().then((state) => state.figures, () => null);
  if (!figures) return null;
  return (
    <dl className="indicators indicators-three">
      {([["Personnes", figures.people], ["Organismes", figures.organizations], ["Fonctions et relations datées", figures.episodes]] as const)
        .map(([name, count]) => <div key={name}><dt>{name}</dt><dd>{count.toLocaleString("fr-FR")}</dd></div>)}
    </dl>
  );
}

export default async function HomePage() {
  await connection();
  return (
    <>
      <section className="hero">
        <div className="frame hero-inner">
          <div className="hero-content">
            <p className="overline"><span className="status-dot" /> Annuaire documenté de l’État</p>
            <h1>Qui fait quoi <em>dans l’État&nbsp;?</em></h1>
            <p>Retrouvez qui a exercé quelle fonction publique, où et quand, et ouvrez le document qui l’atteste.</p>
            <SearchForm />
          </div>
          <FeaturedNetwork name="Présidence de la République" />
        </div>
      </section>
      <div className="frame home-body">
        <section aria-labelledby="parcourir">
          <h2 id="parcourir">Parcourir les données</h2>
          <ul className="entries">
            {entries.map(({ href, name, text, Icon }) => (
              <li key={href}><Link href={href} prefetch={false}><Icon size={24} strokeWidth={1.6} aria-hidden="true" /><strong>{name}</strong><span>{text}</span></Link></li>
            ))}
          </ul>
        </section>
        <Suspense fallback={<div className="indicators-waiting" />}><Figures /></Suspense>
        <section className="methods-callout">
          <div className="entity-icon"><BookOpen size={23} strokeWidth={1.65} aria-hidden="true" /></div>
          <div><h2>Remonter aux sources</h2><p>Consultez les documents, la couverture et les règles de rapprochement des identités.</p></div>
          <Link className="text-link" href="/methode">Lire la méthode <ArrowRight size={17} aria-hidden="true" /></Link>
        </section>
      </div>
    </>
  );
}
