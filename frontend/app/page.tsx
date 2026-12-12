import Link from "next/link";
import { ArrowRight, BookOpen, Building2, Database, FileText, GitFork, UsersRound } from "lucide-react";
import { Suspense } from "react";
import { Indicators, latestPublication } from "@/components/coverage";
import { Empty, EntityRows } from "@/components/directory";
import { SearchForm } from "@/components/search-form";
import { readCanonicalDirectory } from "@/lib/canonical-directory";
import { readCanonicalPublicationStatus, readCanonicalStatistics } from "@/lib/canonical-publication";
import { formatDate } from "@/lib/format";

export const dynamic = "force-dynamic";

function HeroDiagram() {
  return (
    <div className="hero-diagram" aria-hidden="true">
      <div className="diagram-center"><Building2 size={37} strokeWidth={1.3} /></div>
      <div className="diagram-arm diagram-arm-top"><span><GitFork size={24} strokeWidth={1.5} /></span></div>
      <div className="diagram-arm diagram-arm-middle"><span><UsersRound size={24} strokeWidth={1.5} /></span></div>
      <div className="diagram-arm diagram-arm-bottom"><span><FileText size={24} strokeWidth={1.5} /></span></div>
    </div>
  );
}

export default async function HomePage() {
  const statistics = readCanonicalStatistics().catch(() => null);
  const [freshness, directory] = await Promise.allSettled([
    readCanonicalPublicationStatus(),
    readCanonicalDirectory("organization", "roots", undefined, 4),
  ]);
  const publicationData = freshness.status === "fulfilled" ? freshness.value : null;
  const administrations = directory.status === "fulfilled" ? directory.value?.items : null;
  const lastPublishedAt = publicationData && latestPublication(publicationData.items);

  return (
    <>
      <section className="hero">
        <div className="frame hero-inner">
          <div className="hero-content">
            <p className="overline"><span className="status-dot" /> Annuaire documenté de l’État</p>
            <h1>Qui fait quoi <em>dans l’État&nbsp;?</em></h1>
            <p>Explorez les administrations françaises, les personnes qui y exercent des fonctions et les documents qui en attestent.</p>
            <SearchForm hero />
          </div>
          <HeroDiagram />
        </div>
      </section>
      <div className="frame home-body">
        <section className="home-section" aria-labelledby="couverture">
          <div className="section-lead">
            <div>
              <p className="overline"><Database size={16} aria-hidden="true" /> Données publiées</p>
              <h2 id="couverture">Sur Demotrack</h2>
            </div>
            <div className="freshness">
              {!publicationData ? "Suivi des publications indisponible"
                : lastPublishedAt ? <>Dernière publication le {formatDate(lastPublishedAt)}</>
                  : publicationData.items.some((item) => item.hasPublication) ? "Données publiées" : "Aucune publication enregistrée"}
            </div>
          </div>
          <Suspense fallback={<p className="empty" role="status">Chargement des chiffres de couverture…</p>}>
            <CoverageIndicators statistics={statistics} />
          </Suspense>
        </section>
        <section className="home-section" aria-labelledby="administrations">
          <div className="section-lead">
            <div>
              <p className="overline"><Building2 size={17} aria-hidden="true" /> Annuaire</p>
              <h2 id="administrations">Entrer par une administration</h2>
            </div>
            <Link className="button button-outline" href="/annuaire">Parcourir l’annuaire <ArrowRight size={17} aria-hidden="true" /></Link>
          </div>
          {!administrations ? <Empty>L’annuaire est temporairement indisponible.</Empty> : (administrations.length > 0
            ? <EntityRows entities={administrations} />
            : <Empty>Aucune administration disponible à ce niveau de l’annuaire.</Empty>)}
        </section>
        <section className="methods-callout">
          <div className="entity-icon"><BookOpen size={23} strokeWidth={1.65} aria-hidden="true" /></div>
          <div><h2>Remonter aux sources</h2><p>Consultez les documents, la couverture et les règles de rapprochement des identités.</p></div>
          <Link className="text-link" href="/methode">Lire la méthode <ArrowRight size={17} aria-hidden="true" /></Link>
        </section>
      </div>
    </>
  );
}

async function CoverageIndicators({ statistics }: { statistics: ReturnType<typeof readCanonicalStatistics> }) {
  const data = await statistics;
  return data ? <Indicators statistics={data} /> : <Empty>Les chiffres de couverture sont temporairement indisponibles.</Empty>;
}
