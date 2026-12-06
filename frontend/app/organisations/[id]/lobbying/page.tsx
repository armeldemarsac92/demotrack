import Link from "next/link";
import { notFound } from "next/navigation";
import { Empty, Pagination } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { entityPath, getApi, readEntitySegment, readPage, readParam, type LobbyingActivity, type LobbyingClient, type LobbyingExercise, type Organization, type Paged, type Query, withQuery } from "@/lib/api";
import { formatDate } from "@/lib/format";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

function Exercise({ exercise }: { exercise: LobbyingExercise }) {
  return (
    <>
      <p>Exercice du {formatDate(exercise.startsAt)} au {formatDate(exercise.endsAt)}</p>
      {exercise.expenseBandEuro && <p>Tranche de dépenses déclarée · {exercise.expenseBandEuro}</p>}
      <EvidenceList sources={exercise.sources} />
    </>
  );
}

function Activity({ activity }: { activity: LobbyingActivity }) {
  return (
    <>
      <h2>{activity.subject}</h2>
      {activity.domains.length > 0 && <p>{activity.domains.join(" · ")}</p>}
      <p>Publication le {formatDate(activity.publishedAt)}</p>
      <Exercise exercise={activity.exercise} />
      {activity.actions.map((action, index) => (
        <div key={index}>
          <dl className="metadata">
            {action.types.length > 0 && <div><dt>Actions déclarées</dt><dd>{action.types.join(" · ")}</dd></div>}
            {action.publicOfficialCategories.length > 0 && <div><dt>Catégories de responsables visés</dt><dd>{action.publicOfficialCategories.join(" · ")}</dd></div>}
            {action.decisionTypes.length > 0 && <div><dt>Types de décisions</dt><dd>{action.decisionTypes.join(" · ")}</dd></div>}
            {action.beneficiaries.length > 0 && <div><dt>Bénéficiaires déclarés</dt><dd>{action.beneficiaries.join(" · ")}</dd></div>}
          </dl>
          <EvidenceList sources={action.sources} />
        </div>
      ))}
      <EvidenceList sources={activity.sources} label="Preuve de l’activité déclarée" />
    </>
  );
}

export const metadata = { title: "Représentation d’intérêts" };

export default async function LobbyingPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();
  const query = await searchParams;
  const page = readPage(query);
  const selected = readParam(query, "vue");
  const view = selected === "exercices" || selected === "clients" ? selected : undefined;
  const endpoint = `/api/organizations/${encodeURIComponent(id)}`;
  const suffix = view === "exercices" ? "/exercises" : view === "clients" ? "/clients" : "";
  const [organization, result] = await Promise.all([
    getApi<Organization>(endpoint),
    getApi<Paged<LobbyingActivity | LobbyingExercise | LobbyingClient>>(
      withQuery(`${endpoint}/lobbying${suffix}`, { page, pageSize: 15 })),
  ]);
  if (!organization || !result) notFound();
  const path = `${entityPath(organization)}/lobbying`;
  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={entityPath(organization)}>{organization.name}</Link>
      <header className="page-heading">
        <h1>Représentation d’intérêts</h1>
        <p>Les activités et les périodes sont déclarées par l’organisation à la HATVP.</p>
      </header>
      <nav className="filters" aria-label="Répertoire HATVP">
        <Link className="filter" href={path} aria-current={!view ? "page" : undefined}>Activités</Link>
        <Link className="filter" href={withQuery(path, { vue: "exercices" })} aria-current={view === "exercices" ? "page" : undefined}>Exercices</Link>
        <Link className="filter" href={withQuery(path, { vue: "clients" })} aria-current={view === "clients" ? "page" : undefined}>Clients déclarés</Link>
      </nav>
      {!result.items.length ? <Empty>Aucun élément déclaré sur cette page.</Empty> : (
        <ol className="timeline">
          {result.items.map((item) => (
            <li key={item.id}>
              {"subject" in item ? <Activity activity={item} />
                : "name" in item ? <>
                  <h2>{item.name}</h2>
                  {item.isFormer && <p>Ancien client déclaré</p>}
                  <EvidenceList sources={item.sources} />
                </> : <Exercise exercise={item} />}
            </li>
          ))}
        </ol>
      )}
      <Pagination result={result} path={path} query={{ vue: view }} />
    </div>
  );
}
