import { EvidenceList } from "@/components/evidence";
import { getApi, type Evidence, type OrganizationIdentity } from "@/lib/api";

type Registration = OrganizationIdentity["links"][number];

function registrations(links: Registration[]) {
  const groups = new Map<string, { link: Registration; canonical: Map<string, Evidence>; alias: Map<string, Evidence> }>();
  for (const link of links) {
    const key = JSON.stringify([link.method, link.ruleVersion, link.canonicalId, link.aliasId, link.referenceId]);
    let group = groups.get(key);
    if (!group) {
      group = { link, canonical: new Map(), alias: new Map() };
      groups.set(key, group);
    }
    const [canonical, alias] = link.sources;
    group.canonical.set(canonical.id, canonical);
    group.alias.set(alias.id, alias);
  }
  return groups;
}

function IdentityProofs({ sources, label, proofLabel }: {
  sources: Map<string, Evidence>;
  label: string;
  proofLabel: string;
}) {
  const pieces = Array.from(sources.values()).sort((a, b) =>
    (b.publishedAt ?? "").localeCompare(a.publishedAt ?? "") || a.externalId.localeCompare(b.externalId));
  return <>
    <p>{label} · {Array.from(new Set(pieces.map(piece => piece.producer))).join(", ")}</p>
    <EvidenceList sources={pieces} label={pieces.length === 1 ? proofLabel : undefined} />
  </>;
}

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
    {Array.from(registrations(identity.links), ([key, group]) => {
      const { link } = group;
      const canonical = identity.identities.find(entry => entry.id === link.canonicalId);
      const alias = identity.identities.find(entry => entry.id === link.aliasId);
      if (!canonical || !alias) return null;
      const legalUnit = link.method === "exact_legal_unit_siren";
      return <div key={key}>
        <dl className="metadata">
          <div><dt>Autorité d’inscription</dt><dd>{link.authority}</dd></div>
          <div><dt>{legalUnit ? "SIREN" : "Identifiant d’inscription"}</dt><dd>{link.identifier}</dd></div>
        </dl>
        <h3>{canonical.name}</h3>
        <IdentityProofs sources={group.canonical}
          label={legalUnit ? "Inscription attestée" : "Fiche de référence"}
          proofLabel={legalUnit ? "Voir la preuve d’identité" : "Voir la preuve de la fiche de référence"} />
        <h3>{alias.name}</h3>
        <IdentityProofs sources={group.alias}
          label={legalUnit ? "Inscription attestée" : "Fiche rapprochée"}
          proofLabel={legalUnit ? "Voir la preuve d’identité" : "Voir la preuve de la fiche rapprochée"} />
      </div>;
    })}
  </section>;
}
