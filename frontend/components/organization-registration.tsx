import { EvidenceList } from "@/components/evidence";
import { getApi, type OrganizationIdentity } from "@/lib/api";

export async function OrganizationRegistrationIdentity({ id }: { id: string }) {
  let identity: OrganizationIdentity | null;
  try {
    identity = await getApi<OrganizationIdentity>(`/api/canonical/entities/${encodeURIComponent(id)}/identity`);
  } catch {
    return <p role="status">Les justificatifs d’identité de l’organisation sont momentanément indisponibles.</p>;
  }
  if (!identity || identity.state === "source_identity") return null;
  if (identity.state === "ambiguous") return <section className="profile-section">
    <h2>Identité de l’organisation</h2>
    <p>Plusieurs inscriptions sont en concurrence. Cette fiche reste indépendante.</p>
  </section>;

  return <section className="profile-section">
    <h2>Identité par inscription officielle</h2>
    <p>Les pièces ci-dessous associent ces fiches à la même inscription dans un registre officiel.</p>
    {identity.links.map(link => {
      const canonical = identity.identities.find(entry => entry.id === link.canonicalId);
      const alias = identity.identities.find(entry => entry.id === link.aliasId);
      if (!canonical || !alias) return null;
      const legalUnit = link.method === "exact_legal_unit_siren";
      return <div key={`${link.method}:${link.canonicalId}:${link.aliasId}:${link.referenceId}`}>
        <dl className="metadata">
          <div><dt>Autorité d’inscription</dt><dd>{link.authority}</dd></div>
          <div><dt>{legalUnit ? "SIREN" : "Identifiant d’inscription"}</dt><dd>{link.identifier}</dd></div>
        </dl>
        <h3>{canonical.name}</h3>
        <p>{legalUnit ? "Inscription attestée" : "Fiche de référence"} · {link.sources[0].producer}</p>
        <EvidenceList sources={[link.sources[0]]} label={legalUnit ? "Voir la preuve d’identité" : "Voir la preuve de la fiche de référence"} />
        <h3>{alias.name}</h3>
        <p>{legalUnit ? "Inscription attestée" : "Fiche rapprochée"} · {link.sources[1].producer}</p>
        <EvidenceList sources={[link.sources[1]]} label={legalUnit ? "Voir la preuve d’identité" : "Voir la preuve de la fiche rapprochée"} />
      </div>;
    })}
  </section>;
}
