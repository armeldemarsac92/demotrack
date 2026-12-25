import { Accessibility } from "lucide-react";
import { contact } from "@/components/report";

export const metadata = { title: "Accessibilité" };
// L'adresse de contact est lue au démarrage du site, pas à sa construction.
export const dynamic = "force-dynamic";

export default function AccessibilityPage() {
  const mail = contact();
  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <div className="overline"><Accessibility size={18} aria-hidden="true" /> Déclaration</div>
        <h1>Accessibilité</h1>
        <p>Demotrack doit pouvoir s’utiliser au clavier, avec un lecteur d’écran et sur téléphone.</p>
      </header>
      <div className="prose">
        <section>
          <h2>État</h2>
          <p><strong>Non conforme.</strong> Aucun audit complet n’a été fait selon le référentiel général d’amélioration de l’accessibilité (RGAA 4.1). Sans audit, nous ne pouvons pas annoncer mieux, même quand nos propres contrôles passent.</p>
        </section>
        <section>
          <h2>Ce que nous vérifions</h2>
          <p>Ces contrôles sont relancés à chaque modification du site, sur ordinateur et sur écran de téléphone.</p>
          <ul>
            <li>Chercher une personne, lire sa carrière et ouvrir une pièce, sans souris.</li>
            <li>Chercher un organisme et ouvrir la fiche d’une personne qui y a exercé, sans souris.</li>
            <li>L’élément sélectionné au clavier est toujours visible et entouré.</li>
            <li>Un outil automatique (axe) cherche les défauts de contraste, de titres, de listes et de formulaires sur chaque type de page.</li>
          </ul>
        </section>
        <section>
          <h2>Ce qui reste à faire</h2>
          <ul>
            <li>Un essai avec un vrai lecteur d’écran, par une personne qui s’en sert tous les jours.</li>
            <li>Un audit complet. Un outil automatique ne trouve qu’une partie des défauts.</li>
            <li>Les documents officiels liés depuis les fiches ne dépendent pas de nous. Certains ne sont pas accessibles.</li>
          </ul>
        </section>
        <section>
          <h2>Signaler un obstacle</h2>
          <p>Dites-nous quelle page pose problème et avec quel matériel.</p>
          {mail ? <p><a className="text-link" href={`mailto:${mail}?subject=${encodeURIComponent("Accessibilité de Demotrack")}`}>{mail}</a></p>
            : <p>Cette installation n’affiche pas encore d’adresse de contact.</p>}
          <p>Sans réponse satisfaisante, vous pouvez saisir le <a className="text-link" href="https://formulaire.defenseurdesdroits.fr/">Défenseur des droits</a>.</p>
          <p className="note">Déclaration établie le 25 décembre 2026.</p>
        </section>
      </div>
    </div>
  );
}
