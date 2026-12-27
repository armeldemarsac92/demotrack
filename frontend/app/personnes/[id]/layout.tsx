import type { ReactNode } from "react";
import { UserRound } from "lucide-react";
import { Tabs } from "@/components/tabs";
import { declared, readPerson, type PersonProps } from "@/lib/person";

// L'en-tête et les onglets d'une fiche. Un onglet vide n'est pas proposé.
export default async function PersonLayout(props: PersonProps & { children: ReactNode }) {
  const person = await readPerson(props);
  const tabs: [string, string][] = [["", "Carrière"]];
  if (person.colleagues) tabs.push(["collegues", "Collègues possibles"]);
  if (declared(person).length > 0) tabs.push(["interets", "Intérêts déclarés"]);
  if (person.votes) tabs.push(["votes", "Votes"]);
  if (person.amendments) tabs.push(["amendements", "Amendements"]);
  if (person.questions) tabs.push(["questions", "Questions"]);
  if (person.speeches) tabs.push(["interventions", "Interventions"]);
  if (person.works) tabs.push(["travaux-europeens", "Travaux au Parlement européen"]);
  if (person.presences) tabs.push(["presences", "Présences"]);
  return (
    <div className="frame standard-page">
      <header className="page-heading">
        <div className="overline"><UserRound size={18} aria-hidden="true" /> Personne</div>
        <h1>{person.name}</h1>
        {person.usageName && <p>Nom d’usage : {person.usageName}</p>}
      </header>
      {tabs.length > 1 && <Tabs base={`/personnes/${person.id}`} tabs={tabs} />}
      {props.children}
    </div>
  );
}
