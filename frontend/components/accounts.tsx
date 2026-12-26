import Link from "next/link";
import { ArrowUpRight } from "lucide-react";
import { showDate, sourceNames, type Account } from "@/lib/core";

export function AccountRows({ accounts }: { accounts: Account[] }) {
  return (
    <ul className="hierarchy">
      {accounts.map((account) => (
        <li key={account.url}>
          Exercice clos le {showDate(account.closed)}, sous le nom <strong>{account.name}</strong>
          <p className="note"><a className="text-link" href={account.url} rel="noreferrer">{sourceNames[account.source]}<span className="visually-hidden">, exercice clos le {showDate(account.closed)}</span><ArrowUpRight size={15} aria-hidden="true" /></a>, {account.locator} du fichier lu</p>
          <p><Link className="text-link" href={`/preuves/${account.id}`} prefetch={false}>Pièce<span className="visually-hidden"> : comptes clos le {showDate(account.closed)}</span></Link></p>
        </li>
      ))}
    </ul>
  );
}
