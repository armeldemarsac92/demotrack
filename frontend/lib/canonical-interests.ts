import { getApi, withQuery } from "@/lib/api";
import { canonicalEvidence, canonicalReference, type CanonicalSource } from "@/lib/canonical-graph";

export type CanonicalInterest = CanonicalSource & {
  evidenceId: number;
  title: string;
  revision: number;
  assertionKind: "declaration";
  filedValue: string | null;
  filedPrecision: string | null;
  capitalPercentage: string | null;
  shareCount: string | null;
  valuationEuro: string | null;
  declarationUrl: string | null;
};

const interestIntegers = new Intl.NumberFormat("fr-FR");

export function formatInterestQuantity(value: string) {
  const [whole, fraction = ""] = value.split(".");
  const integer = interestIntegers.format(BigInt(whole));
  const decimals = fraction.replace(/0+$/, "");
  return decimals ? `${integer},${decimals}` : integer;
}

export function interestCursor(value: string) {
  if (/^[1-9]\d{0,18}$/.test(value) && BigInt(value) <= 9223372036854775807n) return value;
}

export function readCanonicalInterests(id: string, after?: string, limit = 15) {
  return getApi<{ items: CanonicalInterest[]; next: number | null }>(withQuery(
    `/api/canonical/entities/${encodeURIComponent(id)}/interests`, { after, limit },
  ));
}

export function interestEvidence(interest: CanonicalInterest) {
  return {
    ...canonicalEvidence({ ...interest, publicReferenceId: canonicalReference(interest, "interest") }),
    filedAt: interest.filedValue,
    recordUrl: interest.declarationUrl,
  };
}
