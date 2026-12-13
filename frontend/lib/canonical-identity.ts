import { getApi, type Evidence } from "@/lib/api";

type IdentityDocument = {
  url: string;
  key?: string;
  locator?: string;
};

type DocumentaryProof = {
  kind: keyof typeof proofLabels;
  observationId: number;
  key: string;
  producer: string;
  document: string;
  license: string;
  version: string;
  collectedAt: string;
  locator: string;
  url: string;
  documentUrl: string;
  contextLocator: string | null;
  excerpt?: string | null;
};

type IdentityLink = {
  aliasId: string;
  method: keyof typeof labels;
  evidenceBasis?: "document_reference" | "independent_appointment" | "named_document_citation" | null;
  ruleVersion: number;
  referenceId: string | null;
  canonicalEvidenceId: number;
  canonicalDocumentKey: string;
  canonicalSource: string;
  canonicalLocator: string;
  aliasEvidenceId: number;
  aliasDocumentKey: string;
  aliasSource: string;
  aliasLocator: string;
  claimLocator: string | null;
  decisionLocator: string | null;
  hatvpProof: {
    index: IdentityDocument;
    xml: IdentityDocument & { uuidLocator: string; versionLocator: string };
    filing: IdentityDocument;
    actor: IdentityDocument;
  } | null;
  documentaryProofs?: DocumentaryProof[] | null;
};

const labels = {
  nominal_document: "Voir le rapprochement avec l’acte de nomination",
  named_document_citation: "Voir les deux avis de mobilité liés",
  exact_provider_id: "Voir le rapprochement par identifiant parlementaire",
  exact_hatvp_parliament_declaration: "Voir le rapprochement avec la déclaration HATVP",
  government_appointment: "Voir les pièces du rapprochement gouvernemental",
  senate_biography_mandates: "Voir la notice et les mandats du Sénat",
  lobbying_documented_management: "Voir les pièces du rapprochement avec le répertoire HATVP",
  documented_parliamentary_career: "Voir les pièces du parcours après l’Assemblée",
  lobbying_documented_cabinet: "Voir les preuves du parcours après le cabinet",
  official_position_affiliation: "Voir les deux preuves officielles de la fonction",
  official_holder_attestation: "Voir les nominations et le décret d’attributions",
};

const proofLabels = {
  directory_affiliation: ["Affectation dans l’annuaire de l’État", "administrative"],
  hearing_affiliation: ["Fonction attestée en audition à l’Assemblée nationale", "parliamentary-record"],
  official_affiliation_reference: ["Affectation officielle de référence", "administrative"],
  official_affiliation_mention: ["Fonction citée dans le document officiel", "administrative"],
  former_office: ["Fonction antérieure documentée par la HATVP", "administrative"],
  appointment: ["Acte de nomination au Journal officiel", "official-act"],
  appointment_issuer: ["Autorité et signature de l’acte", "official-act"],
  official_holder_attestation: ["Décret d’attributions au Journal officiel", "official-act"],
  declaration: ["Identité dans la déclaration HATVP", "declaration"],
  declared_mandate: ["Début du mandat déclaré à la HATVP", "declaration"],
  senate_member: ["Fiche parlementaire de référence", "parliamentary-record"],
  official_biography: ["Notice biographique officielle", "institutional-biography"],
  first_senate_mandate: ["Premier mandat attesté par le Sénat", "parliamentary-record"],
  last_senate_mandate: ["Dernier mandat attesté par le Sénat", "parliamentary-record"],
  lobbying_registry_organization: ["Organisation inscrite au répertoire HATVP", "declaration"],
  lobbying_registry_management: ["Fonction dirigeante déclarée au répertoire HATVP", "declaration"],
  lobbying_registry_representation: ["Fonction de représentation déclarée au répertoire HATVP", "declaration"],
  publisher_management: ["Fonction dirigeante annoncée par l’association", "administrative"],
  publisher_siren: ["SIREN dans la déclaration publiée par l’association", "declaration"],
  publisher_biography: ["Biographie jointe au communiqué", "institutional-biography"],
  former_ministerial_office: ["Fonction ministérielle aux Archives nationales", "administrative"],
  former_ministerial_cabinet: ["Période en cabinet documentée par la HATVP", "administrative"],
  cabinet_mobility_opinion: ["Avis de mobilité de la HATVP", "official-act"],
  cited_opinion_subject: ["Avis de mobilité cité", "official-act"],
  citing_opinion_subject: ["Avis de mobilité qui cite le précédent", "official-act"],
  cabinet_mobility_employment: ["Emploi attesté dans l’avis de la HATVP", "official-act"],
  cabinet_report_role: ["Fonction attestée dans le rapport parlementaire", "parliamentary-record"],
  cabinet_report_organization: ["Organisation citée dans le rapport parlementaire", "parliamentary-record"],
  cabinet_report_actor: ["Personne entendue dans le rapport parlementaire", "parliamentary-record"],
  cabinet_publication_role: ["Fonction citée dans la publication professionnelle", "declaration"],
  cabinet_publication_organization: ["Organisation citée dans la publication professionnelle", "declaration"],
  cabinet_publication_actor: ["Personne nommée dans la publication professionnelle", "declaration"],
  cabinet_employer_role: ["Fonction publiée par l’employeur", "declaration"],
  cabinet_employer_organization: ["SIREN dans les mentions légales du site employeur", "declaration"],
  cabinet_employer_actor: ["Identité dans la page d’équipe de l’employeur", "declaration"],
  cabinet_registry_siren: ["SIREN vérifié dans l’Annuaire des entreprises", "administrative"],
  documented_organization_branch: ["Rattachement de la branche attesté par la HATVP", "official-act"],
  assembly_archive_mandate: ["Mandat dans la fiche de l’Assemblée nationale", "parliamentary-record"],
  assembly_actor: ["Identité dans l’export de l’Assemblée nationale", "parliamentary-record"],
  assembly_export_mandate: ["Mandat dans l’export de l’Assemblée nationale", "parliamentary-record"],
};

const producers: Record<string, string> = {
  assemblee: "Assemblée nationale",
  "assemblee-archives": "Assemblée nationale",
  "assemblee-hearings": "Assemblée nationale",
  dila: "Direction de l’information légale et administrative",
  hatvp: "Haute Autorité pour la transparence de la vie publique",
  jorf: "Journal officiel de la République française",
  senat: "Sénat",
};

function identityEvidence(
  source: string, id: string, title: string, document: Partial<IdentityDocument>, nature: string,
): Evidence {
  return {
    id,
    producer: producers[source] ?? "Producteur non précisé",
    dataset: source,
    externalId: document.key ?? "Non précisée",
    title,
    url: document.url ?? "",
    locator: document.locator,
    nature,
    license: "",
    collectedAt: "",
  };
}

function identitySources(link: IdentityLink): Evidence[] {
  const { hatvpProof, method } = link;
  if (link.documentaryProofs || (method === "nominal_document" && link.evidenceBasis === "independent_appointment") ||
      method === "named_document_citation" ||
      method === "government_appointment" || method === "senate_biography_mandates" ||
      method === "lobbying_documented_management" || method === "documented_parliamentary_career" ||
      method === "lobbying_documented_cabinet" || method === "official_position_affiliation" ||
      method === "official_holder_attestation") {
    return (link.documentaryProofs ?? []).map((proof) => {
      const [title, nature] = proofLabels[proof.kind] ?? [proof.document, "official-act"];
      return {
        id: String(proof.observationId),
        title,
        nature,
        producer: proof.producer,
        dataset: proof.document,
        externalId: proof.key,
        version: proof.version,
        license: proof.license,
        collectedAt: proof.collectedAt,
        locator: proof.locator,
        locators: proof.contextLocator ? [proof.locator, proof.contextLocator] : undefined,
        excerpt: proof.excerpt ?? undefined,
        url: proof.documentUrl,
        recordUrl: proof.url,
      };
    });
  }

  if (method === "exact_hatvp_parliament_declaration" && hatvpProof) {
    const { index, xml, filing, actor } = hatvpProof;
    return [
      identityEvidence("hatvp", "index", "Registre des déclarations", index, "administrative"),
      {
        ...identityEvidence("hatvp", "xml", "Déclaration HATVP au format XML", xml, "declaration"),
        locators: [xml.uuidLocator, xml.versionLocator],
      },
      identityEvidence("hatvp", "filing", "Déclaration dans l’export HATVP", {
        ...filing, key: link.aliasDocumentKey,
      }, "declaration"),
      identityEvidence(link.canonicalSource, "actor", "Fiche parlementaire de référence", {
        ...actor, key: link.canonicalDocumentKey,
      }, "parliamentary-record"),
    ];
  }

  const nominal = method === "nominal_document";
  const reference = /^(?:JORFTEXT\d{12}#)?(JORFARTI\d{12})$|^(JORFTEXT\d{12})$/.exec(link.referenceId ?? "");
  const officialId = reference?.[1] ?? reference?.[2];
  return [
    identityEvidence(link.canonicalSource, String(link.canonicalEvidenceId),
      nominal ? "Affectation dans l’annuaire de l’État" : "Fiche parlementaire de référence", {
        key: link.canonicalDocumentKey,
        locator: link.claimLocator ?? link.canonicalLocator,
      }, nominal ? "administrative" : "parliamentary-record"),
    identityEvidence(link.aliasSource, String(link.aliasEvidenceId),
      nominal ? "Acte de nomination au Journal officiel" :
        method === "exact_provider_id" ? "Mention parlementaire rapprochée" : "Déclaration HATVP", {
        key: nominal ? link.referenceId ?? link.aliasDocumentKey : link.aliasDocumentKey,
        locator: link.decisionLocator ?? link.aliasLocator,
        url: nominal && officialId ? `https://www.legifrance.gouv.fr/jorf/id/${officialId}` : undefined,
      }, nominal ? "official-act" : method === "exact_provider_id" ? "parliamentary-record" : "declaration"),
  ];
}

export async function readCanonicalIdentity(id: string) {
  const identity = await getApi<{ links: IdentityLink[] }>(`/api/canonical/entities/${encodeURIComponent(id)}/identity`);
  return identity?.links.map((link) => ({
    key: `${link.aliasId}:${link.method}:${link.canonicalEvidenceId}:${link.aliasEvidenceId}:${link.ruleVersion}`,
    label: labels[link.method],
    sources: identitySources(link),
  })) ?? [];
}
