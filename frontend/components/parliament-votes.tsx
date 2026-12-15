import Link from "next/link";
import { Empty } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import type { Vote } from "@/lib/api";
import { displayStatus } from "@/lib/format";

const labels = { pour: "Pour", contre: "Contre", abstention: "Abstention", "non-votant": "Non-votant" };

export function VotePosition({ vote, children }: { vote: Vote; children: React.ReactNode }) {
  return (
    <>
      <div className="position-tags">
        <span className="tag">{displayStatus(vote.position, labels)}</span>
        {vote.byDelegation && vote.position !== "non-votant" && <span className="tag">Par délégation</span>}
      </div>
      {children}
      {vote.mandateId && <p>Mandat publié · {vote.mandateId}</p>}
      {vote.sourceStatus && <p>Statut publié · {vote.sourceStatus}</p>}
      {vote.delegatorId && <p>Identifiant de la personne délégante · {vote.delegatorId}</p>}
      {vote.positionReasonCode && <p>Code publié pour la position · {vote.positionReasonCode}</p>}
      <EvidenceList sources={vote.sources} />
    </>
  );
}

export function VotePageRestart({ message, path }: { message: string; path: string }) {
  return <Empty>{message} <Link href={path}>Revenir à la première page</Link>.</Empty>;
}
