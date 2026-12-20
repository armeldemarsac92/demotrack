import { ArrowUpRight, BookOpen } from "lucide-react";
import Link from "next/link";
import { ImportRuns, Indicators, SourceChecks } from "@/components/coverage";
import { Empty } from "@/components/directory";
import { type GraphQuality, type ImportRun, type SourceCheck, type Statistics, readApi } from "@/lib/api";
import { formatDate, formatNumber } from "@/lib/format";

export const metadata = { title: "Sources et méthode" };
export const dynamic = "force-dynamic";

const dailyIssueReasons = {
  announced: "Édition annoncée, en attente d’intégration.",
  "archive-unavailable": "Archive indisponible auprès de la DILA.",
  "invalid-edition": "Édition impossible à valider.",
};

type JorfCoverage = {
  items: { documentId: string; coverageStart: string; coverageEnd: string; filename: string }[];
  dailyIssues?: { filename: string; outcome: keyof typeof dailyIssueReasons }[];
};

export default async function MethodPage() {
  const [statistics, freshness, jorfCoverage, quality] = await Promise.allSettled([
    readApi<Statistics>("/api/statistics"),
    readApi<{ items: ImportRun[]; checks?: SourceCheck[] }>("/api/data-freshness"),
    readApi<JorfCoverage>("/api/jorf/coverage"),
    readApi<GraphQuality>("/api/quality"),
  ]);
  const dailyIssues = jorfCoverage.status === "fulfilled" ? jorfCoverage.value.dailyIssues ?? [] : [];
  const contact = process.env.DEMOTRACK_RECTIFICATION_EMAIL?.trim();
  return (
    <div className="frame standard-page">
      <header className="page-heading">
        <div className="overline"><BookOpen size={18} aria-hidden="true" /> Transparence</div>
        <h1>Sources et méthode</h1>
        <p>Demotrack facilite la vérification des liens professionnels et institutionnels à partir de documents identifiables.</p>
        <Link className="text-link" href="/sources">Parcourir le catalogue des sources</Link>
      </header>
      <div className="methods-layout">
        <nav className="method-index" aria-label="Dans cette page">
          <a href="#couverture">Couverture</a>
          <a href="#identites">Identités et preuves</a>
          <a href="#rectification">Rectification</a>
        </nav>
        <div className="prose">
          <section id="couverture">
            <h2>Couverture et mises à jour</h2>
            <p>La première source est le Référentiel de l’organisation administrative de l’État. La Direction de l’information légale et administrative (DILA) y publie des services, leurs rattachements et les responsables indiqués dans l’annuaire.</p>
            <p><a className="text-link" href="https://www.data.gouv.fr/datasets/referentiel-de-lorganisation-administrative-de-letat">Consulter le référentiel de la DILA <ArrowUpRight size={16} aria-hidden="true" /></a></p>
            <p>La couverture dépend des sources disponibles et des faits qu’elles documentent. Les indicateurs comptent les fiches de Demotrack. Plusieurs fiches peuvent correspondre à la même personne ou organisation lorsque les identifiants diffèrent entre sources. Le suivi indique la version à la source et le dernier import réussi.</p>
            {statistics.status === "fulfilled" ? <Indicators statistics={statistics.value} /> : <Empty>Les chiffres de couverture sont temporairement indisponibles.</Empty>}
            <h3>Derniers imports par source</h3>
            {freshness.status === "fulfilled" ? <ImportRuns runs={freshness.value.items} /> : <Empty>Le suivi des imports est temporairement indisponible.</Empty>}
            <h3>Derniers contrôles des producteurs</h3>
            {freshness.status === "fulfilled" ? <SourceChecks checks={freshness.value.checks ?? []} /> : <Empty>Le suivi des contrôles est temporairement indisponible.</Empty>}
            <p>Le registre national des entreprises de l’INPI nécessite un accès dédié. Les pièces CADA sont intégrées à réception et examinées avant publication.</p>
            {quality.status === "fulfilled" && (
              <>
                <h3>Dernier contrôle de cohérence</h3>
                <p>Le {formatDate(quality.value.checkedAt)}, le contrôle a relevé {formatNumber(quality.value.contradictoryDates)} périodes contradictoires et {formatNumber(quality.value.unresolvedIdentityGroups)} groupes de mentions à vérifier.</p>
              </>
            )}
            <h3>Périodes traitées dans les stocks JORF</h3>
            <p>Les dates indiquent la période de publication parcourue. Les actes retenus dépendent des formats et des mesures que l’importateur sait reconnaître.</p>
            {jorfCoverage.status === "rejected" ? <Empty>Le suivi des périodes de stock est temporairement indisponible.</Empty> : jorfCoverage.value.items.length > 0 ? (
              <dl className="definitions">
                {jorfCoverage.value.items.map(window => (
                  <div key={window.documentId}>
                    <dt>Du {formatDate(window.coverageStart)} au {formatDate(window.coverageEnd)}</dt>
                    <dd>{window.filename}</dd>
                  </div>
                ))}
              </dl>
            ) : <Empty>Aucune période de stock publiée.</Empty>}
            {dailyIssues.length > 0 && (
              <>
                <h3>Éditions quotidiennes du JORF</h3>
                <p>{dailyIssues.every(issue => issue.outcome === "announced")
                  ? "Des éditions quotidiennes annoncées sont en attente de rattrapage."
                  : "La couverture des éditions quotidiennes est incomplète."}</p>
                <details open={dailyIssues.length <= 3}>
                  <summary>Fichiers concernés</summary>
                  <dl className="definitions">
                    {dailyIssues.map(issue => (
                      <div key={issue.filename}>
                        <dt>{issue.filename}</dt>
                        <dd>{dailyIssueReasons[issue.outcome]}</dd>
                      </div>
                    ))}
                  </dl>
                </details>
              </>
            )}
          </section>
          <section id="identites">
            <h2>Identités et preuves</h2>
            <p>Une fiche conserve l’identité telle qu’elle est documentée. Deux noms identiques signalent un homonyme possible. Un rapprochement exige une corroboration professionnelle, par exemple un identifiant fiable ou des éléments documentés concordants.</p>
            <p>Pour les conseillers régionaux, nous comparons les noms, la fonction, la région et la date exacte de début du mandat dans deux publications indépendantes. Si les dates divergent ou si plusieurs personnes restent possibles, les fiches restent distinctes. Les pièces du rapprochement permettent de vérifier chaque publication.</p>
            <p>Une notice biographique peut résumer plusieurs mandats parlementaires. Nous comparons le nom, la chambre et les bornes de la période aux mandats du registre, en respectant la précision des dates. Le lecteur peut consulter chaque mandat pour repérer les interruptions. Une fonction absente d’une nouvelle notice reste documentée par sa source antérieure, sauf correction ou retrait.</p>
            <p>Pour rapprocher une mention issue d’une audition parlementaire d’une fiche issue d’un annuaire officiel, nous vérifions la concordance du nom, du rôle et de l’organisme. Les pièces permettent de consulter séparément la fonction dans l’annuaire, l’affiliation citée et les organismes associés. Deux rôles attribués à une seule personne dans la même ligne vérifiée d’une annexe d’audition peuvent aussi être rapprochés.</p>
            <p>La date de l’audition désigne la séance lorsqu’elle est établie. La publication du rapport peut être datée séparément. La période d’exercice de l’affiliation citée reste indéterminée dans cette pièce.</p>
            <dl className="definitions">
              <div><dt>Fait documenté</dt><dd>Information qu’un document atteste directement, comme un rattachement administratif.</dd></div>
              <div><dt>Déclaration</dt><dd>Information qu’une personne ou une organisation a déclarée et qui figure dans un document publié.</dd></div>
              <div><dt>Rapprochement</dt><dd>Lien établi entre des mentions après examen des éléments qui corroborent l’identité.</dd></div>
            </dl>
            <p>Une fonction observée provient d’une photographie du référentiel. Cette observation renseigne la présence dans le document à une date donnée. Le début et la fin restent inconnus quand les sources ne les précisent pas.</p>
            <Link className="text-link" href="/mesures">Consulter les déports et les avis déontologiques</Link>
          </section>
          <section id="rectification">
            <h2>Rectification et retrait</h2>
            <p>Pour signaler une erreur, indiquez le lien de la fiche, le fait concerné et, si vous l’avez, la référence qui permet de le vérifier. Pour exercer vos droits ou demander un retrait, utilisez le même canal.</p>
            {contact && /^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(contact)
              ? <p><a className="text-link" href={`mailto:${encodeURIComponent(contact).replace("%40", "@")}`}>Contacter l’équipe Demotrack <ArrowUpRight size={16} aria-hidden="true" /></a></p>
              : <p>Adressez la demande au responsable de cette instance. Cette instance n’affiche pas d’adresse de contact.</p>}
            <p><a className="text-link" href="https://www.cnil.fr/fr/recommandations-reutilisateurs-donnees-internet">Recommandations de la CNIL sur la réutilisation des données <ArrowUpRight size={16} aria-hidden="true" /></a></p>
          </section>
        </div>
      </div>
    </div>
  );
}
