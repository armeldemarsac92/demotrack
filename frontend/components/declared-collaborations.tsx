import Link from "next/link";
import { CursorPagination, Empty, Pagination } from "@/components/directory";
import { DeclaredDate, EvidenceList } from "@/components/evidence";
import { entityPath } from "@/lib/api";
import { type DeclaredCollaborationsPage } from "@/lib/canonical-declared-collaborations";
import { formatDate } from "@/lib/format";

export const declaredCollaborationsTitle = "Collaborations déclarées";
export const declaredCollaborationsDescription = "Ces emplois figurent dans les déclarations d’intérêts publiées par la HATVP. Les mandats de l’Assemblée nationale et du Sénat permettent de vérifier l’identité du parlementaire cité et la période.";

const chamberNames: Record<string, string> = { assemblee: "Assemblée nationale", senat: "Sénat" };

export function DeclaredCollaborations({ page, path, query, after, profile = false }: {
  page: DeclaredCollaborationsPage;
  path: string;
  query?: Record<string, string | undefined>;
  after?: string;
  profile?: boolean;
}) {
  const Heading = profile ? "h2" : "h3";
  return (
    <>
      {page.items.length === 0 ? <Empty>Aucune collaboration déclarée retrouvée sur cette page.</Empty> : (
        <ol className="timeline">
          {page.items.map((item) => {
            const chamber = item.chamber && chamberNames[item.chamber];
            return (
              <li key={item.id}>
                <Heading>{item.employee ? (
                  <Link className="text-link" href={entityPath(item.employee)} prefetch={false}>{item.employee.name}</Link>
                ) : item.title}</Heading>
                {item.employee && <p>{item.title}</p>}
                {!profile && item.employer && (
                  <p>Parlementaire employeur · <Link className="text-link" href={entityPath(item.employer)} prefetch={false}>{item.employer.name}</Link>{chamber && ` · ${chamber}`}</p>
                )}
                <dl className="position-dates">
                  <div><dt>Début déclaré</dt><dd><DeclaredDate value={item.startedOn} precision={item.startedPrecision} /></dd></div>
                  <div><dt>Fin déclarée</dt><dd><DeclaredDate value={item.endedOn} precision={item.endedPrecision} /></dd></div>
                </dl>
                {item.observedAt && <p>Déclaration observée le {formatDate(item.observedAt)}.</p>}
                <EvidenceList sources={item.sources} label={item.sources.length > 1 ? "Voir la déclaration et les références parlementaires" : undefined} />
              </li>
            );
          })}
        </ol>
      )}
      {page.numbered ? <Pagination result={page.numbered} path={path} query={query ?? {}} /> : (
        <CursorPagination path={path} query={query} after={after} next={page.next} />
      )}
    </>
  );
}
