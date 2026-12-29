import { BookOpen } from "lucide-react";
import { contact } from "@/components/report";
import { readState, showDay, sourceNames } from "@/lib/core";

export const metadata = { title: "Sources et méthode" };
export const dynamic = "force-dynamic";

const number = new Intl.NumberFormat("fr-FR");
// Les sources dont chaque édition est gardée : leur première date dit la période couverte.
const dated = ["dila", "jorf"];
// Arrondi vers le bas : une précision de 99,97 % ne s'affiche jamais 100 %.
const percent = (value: number) => `${number.format(Math.floor(value * 1000) / 10)} %`;

const uses: Record<string, string> = {
  dila: "Les services de l’État, leur hiérarchie et leurs responsables. Une édition par mois est lue pour le passé. Les responsables n’y sont nommés que depuis août 2023.",
  entreprises: "Le numéro officiel des organismes cités par leur seul nom, quand un seul organisme porte ce nom.",
  "comptes-associations": "Les comptes déposés par les associations et fondations connues : le nom, le numéro SIREN et la date de clôture. Les montants ne sont pas lus.",
  "comptes-societes": "Les comptes déposés par les sociétés connues : le nom, le numéro SIREN et la date de clôture. Un dépôt annulé n’est pas repris.",
  associations: "Le numéro et les dates des associations citées par leur titre exact, quand une seule le porte.",
  groupes: "Les maisons mères et les filiales, d’après ce que chaque société déclare au registre mondial des entités juridiques. Une société sans numéro dans ce registre, ou qui ne déclare rien, n’a pas de lien ici.",
  "sirene-historique": "Les anciens noms des organismes, leur passage du public au privé ou l’inverse, et les sociétés reprises par une autre, aux dates du répertoire SIRENE. Elles s’écartent parfois de la date officielle.",
  communes: "Le numéro officiel des communes, leurs fusions depuis 1943 et leurs intercommunalités.",
  operateurs: "Les opérateurs de l’État, leur programme budgétaire et le ministère qui le porte.",
  bodacc: "Les dirigeants publiés par les entreprises. Ils confirment une fonction déclarée, ou ajoutent un mandat à une personne déjà liée à la société.",
  hatvp: "Les mandats, activités et employeurs que les responsables publics déclarent.",
  "assemblee-scrutins": "Les scrutins publics depuis juillet 2012, avec la position de chaque député nommé. Jusqu’en 2016, une partie des scrutins ne nomme que les députés en désaccord avec leur groupe.",
  "assemblee-dossiers": "Les textes de loi depuis juin 2017, de leur dépôt à leur promulgation, dans les deux chambres, avec leurs rapporteurs. Les réunions et les séances ne sont pas reprises. Le fichier lu est celui de l’Assemblée : environ 85 textes déposés au Sénat depuis 2017 n’y figurent pas.",
  "assemblee-amendements-archives": "Les amendements déposés à l’Assemblée de juillet 2012 à juin 2024, avec leur auteur, leur sort et le texte visé. L’Assemblée publie ces fichiers, mais son serveur les coupe avant la fin : nous lisons la copie d’Eutyn, sous la même licence ouverte. Elle ne donne que le nom de famille des cosignataires, qui ne sont donc reliés à personne.",
  "assemblee-amendements": "Les amendements de la législature en cours, avec leur auteur, leurs cosignataires et le texte visé. Ceux du Gouvernement ne sont attribués à personne.",
  assemblee: "Les députés, leurs mandats, leurs commissions et leurs collaborateurs. Les ministres et leurs périodes. La liste des députés est incomplète avant le 20 juin 2007.",
  senat: "Les sénateurs, leurs mandats, avec la personne remplacée le cas échéant, et leurs commissions.",
  "senat-tableaux": "Les sénateurs, leurs mandats, leurs commissions et leurs groupes politiques, dans d’autres fichiers du Sénat. Un groupe y porte son nom actuel, même pour une date ancienne. Les commissions mixtes paritaires n’y ont pas de nom.",
  "conseillers-regionaux": "Les conseillers régionaux en exercice, leur mandat et leurs fonctions exécutives.",
  lobbying: "Les actions que les représentants d’intérêts déclarent, avec leurs clients et leurs dépenses par exercice, et les personnes qui en sont chargées. Le répertoire ne donne que des catégories de responsables visés : il ne nomme aucune personne rencontrée.",
  agendas: "Les rendez-vous que publient l’Élysée depuis mai 2017, le ministère de l’Éducation nationale et celui de la Recherche. Seules les personnes nommées avec leur fonction sont reprises : « entretien avec le Premier ministre » ne nomme personne ici. Une ligne corrigée garde ses deux écritures, à partir du premier relevé de décembre 2026. Pour Sylvie Retailleau, le fichier de la Recherche contient 1 390 lignes vides. Matignon et les autres ministères refusent la lecture automatique ou ne publient pas de fichier ouvert.",
  "rencontres-commission": "Les rencontres des membres de la Commission européenne, de leurs cabinets et de ses directions avec au moins un organisme français inscrit au registre de transparence, depuis 2014. Un organisme vu au registre seulement avant juin 2022 n’est pas repris : les éditions antérieures ont une autre forme.",
  "registre-europeen": "Les organismes dont le siège est en France, inscrits au registre de transparence de l’Union européenne : leurs domaines, leurs moyens et leurs clients. Un cabinet étranger qui a un client français n’est pas repris. Un organisme absent de la dernière édition est signalé comme tel, sans date de fin.",
  "registre-europeen-personnes": "Les personnes que ces organismes ont fait accréditer au Parlement européen. La date prouve l’activité ce jour-là, sans en donner le début ni la fin.",
  marches: "Les marchés publics, avec leur acheteur, leurs titulaires, leur montant et leurs modifications, tels que publiés. Les fichiers récents ne donnent que le numéro SIRET : un numéro faux n’est rattaché à aucun organisme.",
  "senat-amendements": "Les amendements déposés depuis 2001, avec leur auteur, leurs cosignataires et le texte visé. Ceux du Gouvernement ne sont attribués à personne. Le Sénat ne nomme plus l’auteur d’un amendement retiré avant la séance.",
  "senat-scrutins": "Les scrutins publics depuis octobre 2006, avec la position de chaque sénateur. Le Sénat ne dit pas sur quel texte porte un scrutin : nous le rattachons quand son intitulé cite le titre d’un seul texte.",
  "conseil-des-ministres": "Les nominations et les fins de fonctions annoncées à l’issue du Conseil des ministres, depuis novembre 2022. Une annonce est réunie à son décret quand les deux disent la même fonction au même moment. Sinon, elle reste marquée « annoncée ».",
  deports: "Les décrets qui écartent un ministre d’un sujet pour prévenir un conflit d’intérêts, d’après le registre du Premier ministre, depuis juin 2017.",
  "parlement-europeen": "Les eurodéputés représentant la France, actuels et anciens, avec leurs mandats, leurs fonctions, leurs groupes et leurs commissions. L’appartenance à un parti national ou à un intergroupe n’est pas reprise.",
  "parlement-europeen-textes": "Les rapports et les propositions de résolution du Parlement européen depuis 2019, les avis de ses commissions, et les élus de France qui les ont portés. Leur titre dit aussi sur quoi porte un vote. Un rapporteur fictif, qui suit un texte pour son groupe, n’est pas montré.",
  "parlement-europeen-questions": "Les questions des élus de France à la Commission européenne, au Conseil et au haut représentant depuis 2019, avec la date de la réponse. La réponse à une question orale est donnée en séance : elle n’est pas relevée.",
  "parlement-europeen-interventions": "Les prises de parole et les déclarations écrites des élus de France en séance plénière, depuis juillet 2021 : le Parlement ne publie pas les précédentes sous cette forme. Seul le sujet du débat est montré.",
  "parlement-europeen-amendements": "Les amendements déposés en séance sur les textes de juillet 2019 et après, et ceux déposés en commission. Les signataires sont lus dans le document officiel, d’après leur nom complet. Le sort de l’amendement n’y figure pas. Ceux qui portent sur un texte plus ancien ne sont pas lus.",
  "parlement-europeen-votes": "Les séances plénières et les votes par appel nominal depuis janvier 2019. Tous les votants sont comptés, seuls les élus de France sont nommés. Une correction déclarée après le vote est écrite à côté du vote, sans le remplacer.",
  "assemblee-interventions": "Ce que disent les orateurs en séance publique à l’Assemblée depuis juin 2022 : le sujet, un extrait et le lien vers le passage. Les commissions n’y sont pas.",
  "assemblee-debats": "Ce que disent les députés en séance publique à l’Assemblée d’octobre 2011 à juin 2022, d’après le Journal officiel : le sujet, un extrait et le lien vers le compte rendu. Le fichier ne donne pas le numéro officiel des ministres, ni parfois celui d’un député : leurs propos ne sont alors pas repris. Rien n’est lu avant octobre 2011.",
  "senat-interventions": "Ce que disent les orateurs en séance publique au Sénat depuis mai 2004, avec un extrait et le lien vers le passage. Les commissions n’y sont pas.",
  "assemblee-reunions": "Les réunions de commission et les séances de l’Assemblée depuis juin 2017. Les présents, excusés et absents ne sont montrés que si l’Assemblée publie la liste. Un vote manqué n’est jamais compté comme une absence. L’ordre du jour dit aussi qui a été entendu, avec sa fonction et son organisme ce jour-là.",
  "assemblee-questions": "Les questions orales des députés au Gouvernement depuis juillet 2012 et leurs questions écrites depuis juin 2017 (celles de 2012 à 2017 ne sont lisibles dans aucun fichier ouvert), avec le ministre interrogé, le sujet et la date de la réponse. Leur texte se lit sur le site officiel.",
  "senat-questions": "Les questions des sénateurs au Gouvernement depuis 1978, avec le ministre interrogé, le sujet et la date de la réponse. Leur texte se lit sur le site officiel.",
  jorf: "Les nominations publiées, avec leur date et le texte exact. Les décrets d’attributions, qui placent des administrations sous l’autorité d’un ministre. Les textes qui créent, suppriment, remplacent ou rattachent un service.",
  biographies: "L’équipe du Président de la République et les biographies des présidents de la Ve République, publiées par l’Élysée. Un modèle de langage relève les fonctions, et chaque valeur doit figurer dans la page.",
  "ecologie-biographies": "Le parcours des ministres de la Transition écologique, publié par leur ministère. Un modèle de langage relève les fonctions, et chaque valeur doit figurer dans la page.",
  "bercy-biographies": "Les communiqués des ministères économiques qui annoncent une nomination, avec le parcours de la personne. Un modèle de langage relève les fonctions, et chaque valeur doit figurer dans le communiqué.",
  "rapports-annuels": "Le document d’enregistrement universel de 24 grands groupes cotés, republié par la DILA : les administrateurs, leur parcours et leurs mandats. Un modèle de langage relève les fonctions, et chaque valeur doit figurer dans le rapport. Ils complètent des fiches existantes et n’en créent aucune.",
  rne: "Sert seulement à mesurer notre précision et à savoir quels noms sont courants. Aucune fiche n’en vient.",
};

// La première date lue. Quand une chambre publie plus ancien, la ligne dit pourquoi nous ne le lisons pas.
const periods: [string, [string, string][]][] = [
  ["Assemblée nationale", [
    ["Votes", "Depuis juillet 2012."],
    ["Amendements", "Depuis juillet 2012. Jusqu’en juin 2024, seul l’auteur est relié à sa fiche, pas les cosignataires."],
    ["Questions", "Depuis juillet 2012 pour les questions orales, depuis juillet 2017 pour les questions écrites. L’Assemblée publie les questions écrites plus anciennes, mais son serveur coupe le fichier avant la fin."],
    ["Réunions", "Depuis juin 2017. Le fichier annoncé pour la législature précédente ne contient que des réunions de juin 2017 à décembre 2018."],
    ["Interventions en séance", "Depuis octobre 2011. Avant juin 2022, elles viennent du Journal officiel, sans les propos des ministres, ni parfois ceux d’un député : le fichier ne donne pas leur numéro."]
  ]],
  ["Sénat", [
    ["Votes", "Depuis octobre 2006."],
    ["Amendements", "Depuis octobre 2001."],
    ["Questions", "Depuis février 1978."],
    ["Réunions", "Le Sénat ne publie pas ses réunions en données ouvertes."],
    ["Interventions en séance", "Depuis mai 2004. Les comptes rendus publiés commencent en janvier 2003, mais les premiers ne désignent pas les orateurs."]
  ]]
];

export default async function MethodPage() {
  const { online, figures, sources } = await readState();
  const mail = contact();
  return (
    <div className="frame standard-page">
      <header className="page-heading">
        <div className="overline"><BookOpen size={18} aria-hidden="true" /> Transparence</div>
        <h1>Sources et méthode</h1>
        <p>D’où viennent les informations, comment nous réunissons ce qui concerne une même personne, et ce qui peut être faux.</p>
      </header>
      {figures && online && (
        <dl className="indicators indicators-three">
          <div><dt>Personnes</dt><dd>{number.format(figures.people)}</dd></div>
          <div><dt>Organismes</dt><dd>{number.format(figures.organizations)}</dd></div>
          <div><dt>Fonctions documentées</dt><dd>{number.format(figures.episodes)}</dd></div>
        </dl>
      )}
      {online && <p className="note search-more">Version en ligne calculée le {showDay(online.startedAt)}.</p>}
      <div className="methods-layout method-body">
        <nav className="method-index" aria-label="Dans cette page">
          <a href="#sources">Les sources</a>
          <a href="#rapprochement">Une personne, une fiche</a>
          <a href="#precision">Notre précision</a>
          <a href="#limites">Les limites</a>
          <a href="#rectification">Corriger ou retirer</a>
        </nav>
        <div className="prose">
          <section id="sources">
            <h2>Les sources</h2>
            <p>Nous n’utilisons que des données publiques, publiées sous licence ouverte. Chaque fichier lu est conservé avec sa date et son empreinte. Chaque fait renvoie à l’endroit du fichier qui l’atteste.</p>
            <ul className="imports">
              {sources.map((source) => (
                <li key={source.source}>
                  <div className="card-title"><h3>{sourceNames[source.source] ?? source.source}</h3></div>
                  <p>{uses[source.source]}</p>
                  <dl className="metadata">
                    {dated.includes(source.source) && source.since && source.since !== source.publishedOn && <div><dt>Période couverte</dt><dd>Depuis le {showDay(source.since)}</dd></div>}
                    <div><dt>Dernière édition</dt><dd>{source.publishedOn ? showDay(source.publishedOn) : "Non datée"}</dd></div>
                    <div><dt>Vérifiée le</dt><dd>{showDay(source.checkedAt)}</dd></div>
                    <div><dt>Volume</dt><dd>{source.rows ? `${number.format(source.rows)} lignes` : "Mesure seulement"}</dd></div>
                    <div className="metadata-full"><dt>Licence</dt><dd>{source.license}</dd></div>
                  </dl>
                </li>
              ))}
            </ul>
            <h3>L’activité des parlementaires, depuis quand ?</h3>
            <p>Sauf mention contraire, c’est la première date publiée en données ouvertes par chaque chambre.</p>
            {periods.map(([chamber, lines]) => (
              <div key={chamber}>
                <h4>{chamber}</h4>
                <dl className="definitions">{lines.map(([what, since]) => <div key={what}><dt>{what}</dt><dd>{since}</dd></div>)}</dl>
              </div>
            ))}
          </section>
          <section id="rapprochement">
            <h2>Une personne, une fiche</h2>
            <p>Le même nom peut désigner plusieurs personnes, et une même personne apparaît dans des dizaines de documents. Chaque nuit, un programme compare toutes les mentions de même nom.</p>
            <dl className="definitions">
              <div><dt>Ce qui réunit</dt><dd>Un identifiant officiel commun suffit. Sinon, le programme additionne des indices : un nom rare, le même ministère, le même corps, le même organisme, une fonction précédente citée dans l’acte.</dd></div>
              <div><dt>Ce qui sépare</dt><dd>Deux dates de naissance différentes, deux identifiants officiels différents ou plus de soixante ans entre deux faits. La date de naissance ne sert qu’au calcul et n’est jamais publiée.</dd></div>
              <div><dt>Établi</dt><dd>Un identifiant officiel, ou des indices qui laissent moins d’une chance sur cent de se tromper. Rien n’est signalé sur la fiche.</dd></div>
              <div><dt>Probable</dt><dd>Entre neuf chances sur dix et quatre-vingt-dix-neuf sur cent d’avoir raison. L’étape porte la marque « Probable » et dit pourquoi.</dd></div>
              <div><dt>Homonyme possible</dt><dd>En dessous, les fiches restent séparées. Chacune renvoie à l’autre.</dd></div>
              <div><dt>Le secteur d’un organisme</dt><dd>Il suit la forme juridique inscrite au répertoire SIRENE. Une entreprise publique constituée en société est donc classée dans le privé. Sans forme connue, un modèle de langage le déduit du nom, et le secteur est « probable ».</dd></div>
            </dl>
          </section>
          <section id="precision">
            <h2>Notre précision</h2>
            {figures?.precision != null && figures.recall != null ? <>
              <p>À chaque calcul, le programme s’exerce sur les élus du Répertoire national, sans voir leur date de naissance. Elle sert ensuite à corriger la copie.</p>
              <dl className="definitions">
                <div><dt>{percent(figures.precision)} de rapprochements justes</dt><dd>Quand deux mentions sont réunies, il s’agit bien de la même personne dans cette proportion.</dd></div>
                <div><dt>{percent(figures.recall)} de rapprochements trouvés</dt><dd>Le reste demeure sur deux fiches séparées, par prudence.</dd></div>
              </dl>
              <p>Les élus portent un nom complet et un territoire. Les documents plus pauvres peuvent donner de moins bons résultats.</p>
            </> : <p>La précision n’a pas encore été mesurée sur cette version.</p>}
            {figures?.manualPrecision != null && <p>{number.format(figures.manualPairs ?? 0)} paires du Journal officiel ont aussi été contrôlées une à une, la plupart par un modèle de langage à partir des pièces et de la presse : {percent(figures.manualPrecision)} de rapprochements justes.</p>}
          </section>
          <section id="limites">
            <h2>Les limites</h2>
            <dl className="definitions">
              <div><dt>Une fiche n’est jamais complète</dt><dd>Elle montre ce que disent les documents lus. Une fonction absente n’est pas une fonction cachée.</dd></div>
              <div><dt>Une date manquante reste manquante</dt><dd>Une personne qui disparaît d’un annuaire n’a pas forcément quitté son poste. Sans document qui atteste la fin, nous écrivons « fin inconnue ».</dd></div>
              <div><dt>Un passage entre public et privé se lit dans les dates</dt><dd>Il n’est cité que si les dates donnent l’ordre des deux fonctions. Il reste « probable » quand la fin de la première n’est pas écrite, ou quand un organisme n’est relié que par son nom. Le répertoire des représentants d’intérêts ne date pas les personnes : l’ordre reste alors inconnu.</dd></div>
              <div><dt>Les déclarations engagent leur auteur</dt><dd>Les activités déclarées à la HATVP sont reprises telles quelles, fautes de frappe comprises.</dd></div>
              {figures && <div><dt>Certains organismes ne sont qu’un nom</dt><dd>{number.format(figures.unidentified)} organismes cités dans une déclaration ou un acte ne sont pas encore reliés à un référentiel officiel. Un même organisme peut donc avoir plusieurs fiches.</dd></div>}
              {!!figures?.associations && <div><dt>{percent((figures.numbered ?? 0) / figures.associations)} des associations citées ont un numéro officiel</dt><dd>Il s’agit de celles qu’une personne déclare comme employeur, ou un lobbyiste comme cliente : {number.format(figures.numbered ?? 0)} sur {number.format(figures.associations)}. Une association n’est reliée au répertoire que si son nom exact n’y est porté que par elle.</dd></div>}
            </dl>
          </section>
          <section id="rectification">
            <h2>Corriger ou retirer</h2>
            <p>Indiquez l’adresse de la page, ce qui est faux et, si vous l’avez, un document qui le montre. Un retrait prend effet tout de suite et résiste aux calculs suivants.</p>
            {mail ? <p><a className="text-link" href={`mailto:${mail}`}>{mail}</a></p>
              : <p>Cette installation n’affiche pas encore d’adresse de contact.</p>}
          </section>
        </div>
      </div>
    </div>
  );
}
