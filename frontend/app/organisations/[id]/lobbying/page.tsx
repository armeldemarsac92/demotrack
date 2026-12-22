import Link from "next/link";
import { notFound, redirect } from "next/navigation";
import { CursorPagination, Empty, Pagination } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { entityPath, getApi, isCanonicalEntityId, readEntitySegment, readPage, readParam, type LobbyingActivity, type LobbyingClient, type LobbyingExercise, type Paged, type Query, withQuery } from "@/lib/api";
import { organizationSiren, readLegalUnitProfile, readOrganizationLegalUnit } from "@/lib/canonical-legal-units";
import { lobbyingClientStatus, lobbyingCursor, readCanonicalLobbying } from "@/lib/canonical-lobbying";
import { formatCivilDate, formatDate } from "@/lib/format";
import { legacyProfileEndpoint, readProfileEntity } from "@/lib/profile-reads";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

function Exercise({ exercise, nested = false }: { exercise: LobbyingExercise; nested?: boolean }) {
  const period = <>Exercice du {formatDate(exercise.startsAt)} au {formatDate(exercise.endsAt)}</>;
  return (
    <>
      {nested ? <p>{period}</p> : <h2>{period}</h2>}
      {exercise.publishedAt && <p>Publication le {formatDate(exercise.publishedAt)}</p>}
      {exercise.expenseBandEuro && <p>Tranche de dépenses déclarée · {exercise.expenseBandEuro}</p>}
      {exercise.sources.length > 0 && <EvidenceList sources={exercise.sources} label="Voir la preuve de l’exercice déclaré" />}
    </>
  );
}

function Activity({ activity }: { activity: LobbyingActivity }) {
  return (
    <>
      <h2>{activity.subject}</h2>
      {activity.domains.length > 0 && <p>{activity.domains.join(" · ")}</p>}
      {activity.publishedAt && <p>Publication le {formatDate(activity.publishedAt)}</p>}
      <Exercise exercise={activity.exercise} nested />
      {activity.actions.map((action, index) => (
        <div key={index}>
          <dl className="metadata">
            {action.types.length > 0 && <div><dt>Actions déclarées</dt><dd>{action.types.join(" · ")}</dd></div>}
            {action.publicOfficialCategories.length > 0 && <div><dt>Catégories de responsables visés</dt><dd>{action.publicOfficialCategories.join(" · ")}</dd></div>}
            {action.decisionTypes.length > 0 && <div><dt>Types de décisions</dt><dd>{action.decisionTypes.join(" · ")}</dd></div>}
            {action.beneficiaries.length > 0 && <div><dt>Bénéficiaires déclarés</dt><dd>{action.beneficiaries.join(" · ")}</dd></div>}
          </dl>
          {action.sources.length > 0 && <EvidenceList sources={action.sources} />}
        </div>
      ))}
      <EvidenceList sources={activity.sources} label="Preuve de l’activité déclarée" />
    </>
  );
}

function Client({ client }: { client: LobbyingClient }) {
  const { name, clientOrganizationId, identifierType, externalId, isFormer, addedAt, deactivatedAt, ceasedOn, sources } = client;
  return (
    <>
      <h2>{clientOrganizationId
        ? <Link className="text-link" href={entityPath({ kind: "organization", id: clientOrganizationId })}>{name}</Link>
        : name}</h2>
      <p>{lobbyingClientStatus(isFormer)}</p>
      {externalId && <p>{identifierType || "Identifiant déclaré"} · {externalId}</p>}
      {addedAt && <p>Ajout au répertoire le {formatCivilDate(addedAt)}</p>}
      {deactivatedAt && <p>Désactivation dans le répertoire le {formatCivilDate(deactivatedAt)}</p>}
      {ceasedOn && <p>Date de cessation déclarée dans le répertoire · {formatCivilDate(ceasedOn)}</p>}
      <EvidenceList sources={sources} label="Voir la preuve du client déclaré" />
    </>
  );
}

export const metadata = { title: "Représentation d’intérêts" };

export default async function LobbyingPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();
  const query = await searchParams;
  const page = readPage(query);
  const after = lobbyingCursor(readParam(query, "after"));
  const numbered = !after && !!readParam(query, "page");
  const selected = readParam(query, "vue");
  const view = selected === "exercices" || selected === "clients" ? selected : undefined;
  const siren = organizationSiren(id);
  const legalUnitProfile = siren ? await readLegalUnitProfile(siren) : null;
  if (siren && !legalUnitProfile) notFound();
  const direct = siren ? null : await readCanonicalLobbying(id, view === "exercices" ? "exercises" : view ?? "activities", after);
  const profile = siren || (direct && (!isCanonicalEntityId(id) || direct.organization.id === id))
    ? null : await readProfileEntity(id, "organization", "canonical");
  const registration = profile?.canonical
    ? await readOrganizationLegalUnit(profile.canonical).catch(() => null) : null;
  const legalUnit = legalUnitProfile?.legalUnit ?? (registration?.identifierProof.relation === "register" ? registration.legalUnit : null);
  const registrants = legalUnit?.lobbyingOrganizations ?? [];
  if (legalUnit && (siren || !registrants.some(entry => entry.id === profile?.canonical?.id))) {
    if (registrants.length === 1) {
      redirect(withQuery(`${entityPath(registrants[0])}/lobbying`, { vue: view, after, page: numbered ? page : undefined }));
    }
    return <div className="frame standard-page narrow">
      <Link className="back-link" href={entityPath({ kind: "organization", id })}>{legalUnit.name}</Link>
      <header className="page-heading">
        <h1>Représentation d’intérêts</h1>
        <p>Déclarants rattachés par identité juridique à {legalUnit.name}.</p>
      </header>
      {registrants.length ? <ul className="timeline">
        {registrants.map(registrant => <li key={registrant.id}>
          <Link className="text-link" href={withQuery(`${entityPath(registrant)}/lobbying`, { vue: view })}>{registrant.name}</Link>
        </li>)}
      </ul> : <Empty>Aucun déclarant attesté pour cette unité légale.</Empty>}
    </div>;
  }
  const endpointId = direct?.organization.id ?? id;
  const canonical = numbered ? null : direct;
  const endpoint = legacyProfileEndpoint(endpointId, "organization");
  const suffix = view === "exercices" ? "/exercises" : view === "clients" ? "/clients" : "";
  const legacy = canonical ? null : await getApi<Paged<LobbyingActivity | LobbyingExercise | LobbyingClient>>(
    withQuery(`${endpoint}/lobbying${suffix}`, { page, pageSize: 15 }));
  const organization = direct?.organization ?? profile?.canonical ?? profile?.legacy;
  const items = canonical?.items ?? legacy?.items;
  if (!organization || !items) notFound();
  const profilePath = entityPath({ kind: "organization", id: canonical?.organization.id ?? endpointId });
  const path = `${profilePath}/lobbying`;
  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={profilePath}>{organization.name}</Link>
      <header className="page-heading">
        <h1>Représentation d’intérêts</h1>
        <p>{view === "clients"
          ? "L’organisation déclare ces clients dans le répertoire de la HATVP."
          : "Les activités et les périodes sont déclarées dans le répertoire de la HATVP."}</p>
      </header>
      <nav className="filters" aria-label="Répertoire HATVP">
        <Link className="filter" href={path} aria-current={!view ? "page" : undefined}>Activités</Link>
        <Link className="filter" href={withQuery(path, { vue: "exercices" })} aria-current={view === "exercices" ? "page" : undefined}>Exercices</Link>
        <Link className="filter" href={withQuery(path, { vue: "clients" })}
          aria-current={view === "clients" ? "page" : undefined}>Clients déclarés</Link>
      </nav>
      {!items.length ? <Empty>Aucun élément déclaré sur cette page.</Empty> : (
        <ol className="timeline">
          {items.map((item) => (
            <li key={item.id}>
              {"subject" in item ? <Activity activity={item} />
                : "name" in item ? <Client client={item} /> : <Exercise exercise={item} />}
            </li>
          ))}
        </ol>
      )}
      {canonical ? <CursorPagination path={path} query={{ vue: view }} after={after} next={canonical.next} />
        : legacy && <Pagination result={legacy} path={path} query={{ vue: view }} />}
    </div>
  );
}
