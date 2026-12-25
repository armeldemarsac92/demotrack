import Link from "next/link";
import { ArrowRight, BookOpen, Building2, FileText, GitFork, UsersRound } from "lucide-react";
import { SearchForm } from "@/components/search-form";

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

export default function HomePage() {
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
          <HeroDiagram />
        </div>
      </section>
      <div className="frame home-body">
        <section className="methods-callout">
          <div className="entity-icon"><BookOpen size={23} strokeWidth={1.65} aria-hidden="true" /></div>
          <div><h2>Remonter aux sources</h2><p>Consultez les documents, la couverture et les règles de rapprochement des identités.</p></div>
          <Link className="text-link" href="/methode">Lire la méthode <ArrowRight size={17} aria-hidden="true" /></Link>
        </section>
      </div>
    </>
  );
}
