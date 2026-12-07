import { getApi, type Evidence } from "@/lib/api";

type IdentityDocument = {
  url: string;
  key?: string;
  locator?: string;
};

type IdentityLink = {
  aliasId: string;
  method: "nominal_document" | "exact_provider_id" | "exact_hatvp_parliament_declaration";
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
};

const labels = {
  nominal_document: "Voir le rapprochement avec l’acte de nomination",
  exact_provider_id: "Voir le rapprochement par identifiant parlementaire",
  exact_hatvp_parliament_declaration: "Voir le rapprochement avec la déclaration HATVP",
};

const producers: Record<string, string> = {
  assemblee: "Assemblée nationale",
  "assemblee-archives": "Assemblée nationale",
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
