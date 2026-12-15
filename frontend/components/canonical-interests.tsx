import Link from "next/link";
import { EvidenceList } from "@/components/evidence";
import { canonicalEvidence } from "@/lib/source-evidence";
import { externalLink, sourcePath } from "@/lib/api";
import { formatInterestQuantity, type CanonicalInterest } from "@/lib/canonical-interests";
import { formatCivilDate } from "@/lib/format";

export const declaredInterestsTitle = "Participations financières déclarées";
export const declaredInterestsDescription = "Ces participations financières directes figurent dans les déclarations d’intérêts publiées par la HATVP. Le nom de chaque émetteur est repris tel que l’a indiqué le déclarant.";

export function DeclaredInterests({ items, heading: Heading }: { items: CanonicalInterest[]; heading: "h2" | "h3" }) {
  return (
    <ol className="timeline">
      {items.map((item) => {
        const declarationUrl = externalLink(item.declarationUrl);
        return (
          <li key={item.evidenceId}>
            <div className="position-tags"><span className="tag">Déclaration publiée</span></div>
            <Heading className="interest-title">{item.title}</Heading>
            <dl className="position-dates">
              <div><dt>Date de dépôt</dt><dd>{item.filedValue
                ? formatCivilDate(item.filedValue, item.filedPrecision) : "Non renseignée"}</dd></div>
              {item.capitalPercentage != null && <div><dt>Part du capital</dt><dd>{formatInterestQuantity(item.capitalPercentage)} %</dd></div>}
              {item.shareCount != null && <div><dt>Nombre de parts</dt><dd>{formatInterestQuantity(item.shareCount)}</dd></div>}
              {item.valuationEuro != null && <div><dt>Valeur déclarée</dt><dd>{formatInterestQuantity(item.valuationEuro)} €</dd></div>}
            </dl>
            <EvidenceList label="Voir la preuve de la participation" sources={[{
              ...canonicalEvidence(item), excerpt: item.title, revision: item.revision, filedAt: item.filedValue,
              declarationId: item.declarationId, declarationVersion: item.declarationVersion, recordUrl: item.declarationUrl,
            }]} />
            {item.declarationReference && (
              <p><Link className="text-link" href={sourcePath(item.declarationReference)} prefetch={false}>Voir la preuve du dépôt</Link></p>
            )}
            {declarationUrl && <p><a className="text-link" href={declarationUrl}>Consulter la déclaration HATVP</a></p>}
          </li>
        );
      })}
    </ol>
  );
}

export function CanonicalInterestsPreview({ items, path }: { items: CanonicalInterest[]; path: string }) {
  return (
    <section className="profile-section" aria-labelledby="interets-title">
      <h2 id="interets-title">{declaredInterestsTitle}</h2>
      <p>{declaredInterestsDescription}</p>
      <DeclaredInterests items={items} heading="h3" />
      <Link className="text-link" href={`${path}/interets`} prefetch={false}>Voir toutes les participations déclarées</Link>
    </section>
  );
}
