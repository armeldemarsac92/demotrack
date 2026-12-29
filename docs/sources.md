# Sources et limites de couverture

Le [catalogue des schémas et jointures](catalogue-des-sources.md) décrit les champs lus et les clés vérifiées sur les échantillons officiels.

## DILA

Le connecteur lit le dernier export JSON complet du Référentiel de l’organisation administrative de l’État. Le producteur est Service-Public.gouv.fr / DILA. La Licence ouverte Etalab 2.0 et les conditions du jeu de données demandent le nom du fichier, sa date et son URL longue de téléchargement. Les preuves conservent ces éléments et le chemin JSON de l’enregistrement.

Les liens hiérarchiques publiés proviennent de `type_hierarchie = "Service Fils"`. Les rubriques sont identifiées avec `type_repertoire` et leurs liens sont affichés comme classement dans l’annuaire. `Autre hiérarchie` ne suffit pas à établir une relation parent–enfant. Les affectations sans identité et fonction explicites ne donnent pas de fiche. La date de modification d’un service ne date pas la prise de poste d’une personne. Les annuaires locaux ne sont pas lus. D’anciennes éditions de l’annuaire national le sont, pour dater les fonctions passées. [Référentiel DILA](https://www.data.gouv.fr/datasets/referentiel-de-lorganisation-administrative-de-letat)

## Déclarations HATVP

Le connecteur lit le fichier XML global et garde les seules rubriques professionnelles : mandats, activités, fonctions dirigeantes, conseil, participations. Une fonction reste une déclaration de la personne. Le numéro d'une déclaration n'identifie pas une personne.

Une déclaration retirée du fichier ne termine pas les fonctions qu'elle attestait : le site montre la dernière date où elle a été vue. [Modalités de publication HATVP](https://www.hatvp.fr/consulter-les-declarations/?anchor=open-data)

## Journal officiel

Le stock officiel couvre les textes depuis 1990. Les fichiers quotidiens le complètent et corrigent parfois d'anciens actes. Les dates de signature, de publication et d'effet restent distinctes. [Notice JORF](https://echanges.dila.gouv.fr/OPENDATA/JORF/DILA_JORF_Presentation_20170824.pdf)

Les délégations de signature sont lues sans LLM. Elles prouvent qu'une personne occupait un poste le jour de la signature, jamais qu'elle l'a pris ce jour-là. Un agent dont le texte ne dit que le grade n'est pas retenu. Une ligne qui modifie un texte antérieur ne l'est pas non plus : elle cite aussi les personnes retirées.

## Parlement européen

Les élus, les textes, les votes, les questions, les interventions et les amendements viennent du portail de données du Parlement. Seuls les élus de France sont nommés.

- Les textes et les questions sont lus depuis juillet 2019, les interventions depuis juillet 2021 : le portail ne donne rien d'exploitable avant.
- Un amendement est lu dans le document Word de sa liste, qui marque le numéro, les signataires et l'article visé. Son sort n'y figure pas.
- Le site qui affiche les documents refuse les robots. Nos liens vers ses pages ne sont donc pas vérifiés automatiquement.

## Comptes rendus des séances

- Les interventions en séance publique sont lues depuis mai 2004 au Sénat et depuis octobre 2011 à l'Assemblée. Jusqu'en juin 2022, elles viennent des comptes rendus que la DILA publie, car le serveur de l'Assemblée coupe son propre fichier. Ces comptes rendus lient chaque orateur à sa fiche officielle, sauf les ministres et quelques députés. Un orateur sans lien prend le numéro que le même nom a ailleurs dans le fichier, s'il n'y en a qu'un. Sinon, ses propos sont écartés. Au Sénat, les comptes rendus d'avant mai 2004 ne désignent pas les orateurs.
- Le serveur de l'Assemblée coupe aussi ses archives d'amendements (XIVe à XVIe législatures) et de questions écrites (XIVe). Les amendements sont lus dans la copie d'Eutyn, sous Licence ouverte 2.0 : l'auteur y garde son identifiant officiel, les cosignataires n'ont qu'un nom de famille et ne sont pas reliés. Les questions écrites de 2012 à 2017 ne sont pas lues : la DILA les publie aussi, mais avec le seul numéro de la question et le texte de la réponse, sans l'auteur. Aucune des deux chambres ne publie les comptes rendus de ses commissions en données ouvertes.
- Une personne a une intervention par sujet et par séance : sa plus longue prise de parole, avec un extrait et le lien vers le passage. Une réponse à une question a son propre sujet. En dessous de 200 caractères, rien n'est gardé.
- Le Sénat publie une seule archive de 550 Mo, refaite chaque nuit. Seule la partie de chaque séance est téléchargée. Les trente dernières séances sont relues chaque semaine.

## Groupes de sociétés

- Chaque société inscrite au registre mondial des entités (LEI) déclare qui consolide ses comptes. Le lien porte sa date de début et celle de la déclaration.
- Le registre ne couvre que les sociétés qui ont un LEI. Une société absente ou qui refuse de déclarer sa mère n'a pas de lien.
- Un lien vers une administration n'est pas repris : le registre place des communes et des hôpitaux sous la Présidence de la République.
- Le fichier complet pèse 500 Mo. Seuls les liens et les noms des sociétés liées sont conservés.

## Notices et communiqués officiels

Un seul lecteur ouvre l'équipe et les biographies de l'Élysée, les notices des ministres de la Transition écologique et les communiqués de nomination de Bercy. Le LLM relève les fonctions. Chaque valeur doit figurer dans la page, et une date sur la ligne citée.

Une phrase qui parle de naissance est retirée avant la lecture, comme un âge. Le flux de Bercy ne rend que les communiqués que son moteur de recherche trouve : il n'est pas complet. L'équipe de l'Élysée est donnée sans date de début.

## Rapports annuels des grands groupes

La DILA republie le document d'enregistrement universel des sociétés cotées. Le connecteur lit le dernier rapport de 24 groupes : ceux où l'État est actionnaire et ceux qui emploient d'anciens responsables. Il en tire les administrateurs et les dirigeants, avec leur parcours, leurs mandats en cours et leurs mandats expirés.

- Ces rapports complètent la fiche d'une personne déjà suivie. Quelqu'un qu'aucune autre source ne cite n'a pas de fiche.
- Seul le texte du rapport est gardé. Les dates de naissance et les âges sont retirés dès le téléchargement, comme tout jour précis vieux de plus de trente ans.
- Le connecteur repère les pages où les mandats sont les plus nombreux. Le LLM ne lit que celles-là, par passages qui se recouvrent.
- Un mandat classé parmi les mandats expirés, sans date, est affiché comme terminé, sans date de fin.
- Deux rapports ne se lisent pas : il manque des lettres dans celui de Bouygues, et Renault publie ses notices en images.

## Conseil des ministres

L'Élysée publie le compte rendu de chaque Conseil des ministres. Le connecteur n'en lit que les mesures individuelles : nominations, renouvellements et fins de fonctions. Une annonce rejoint la nomination du Journal officiel quand les deux disent la même fonction au même moment. Sinon, elle reste marquée « annoncée ».

La page des actualités ne montre que les dernières semaines. Les comptes rendus plus anciens sont lus à leur adresse, depuis novembre 2022 : avant, le site ne les donne plus à cette adresse. Les mesures écrites sans nom, comme « diverses mesures d'ordre individuel concernant des officiers généraux », ne donnent rien.

## Auditions à l'Assemblée

- Les personnes entendues viennent de l'ordre du jour des réunions de commission, depuis juin 2017. Il est lu par des motifs, sans LLM.
- La fonction citée vaut pour le jour de l'audition. Une fonction passée (« ancien directeur ») ne crée pas de fonction.
- Une personne nommée sans fonction ni organisme n'est pas reprise, ni une victime ou un proche.
- Un ordre du jour qui dit seulement « des représentants de la CFDT » ne nomme personne : l'organisme n'est pas relevé.
- Le lien mène au compte rendu officiel quand l'Assemblée en publie un, soit pour moins d'une audition sur deux.

## Agendas publics

- L'Élysée publie une page par mois depuis mai 2017. Le mois en cours, le suivant et les deux précédents sont relevés chaque jour. Les ministères de l'Éducation nationale et de la Recherche publient un fichier.
- Un rendez-vous de l'Élysée n'a pas de numéro : son jour, son heure et son rang le désignent. Un objet corrigé garde ses deux écritures. Une heure corrigée donne deux rendez-vous, et le premier est signalé absent de la nouvelle édition.
- Les personnes sont lues par des motifs, sans LLM, et seulement si leur fonction est écrite. Mesuré le 28 décembre 2026 : 50 noms tirés au hasard, 50 justes. Une fonction écrite avant le nom (« le Premier ministre de Suède, M. X ») n'est pas lue. Le titulaire de l'agenda de l'Élysée n'est pas nommé par la page : il n'est pas ajouté.
- Dans le fichier de la Recherche, 1 390 lignes de l'agenda de Sylvie Retailleau sont vides. Elles sont comptées comme rejets.
- Le fichier de la Recherche mélange heure de Paris et heure UTC : aucune heure n'en est reprise. 312 journées entières y sont datées de la veille au soir, elles sont remises à leur jour.
- Matignon, l'Intérieur, l'Éducation et Bercy refusent la lecture automatique de leur page d'agenda (réponse 403, 28 décembre 2026). Elle n'est pas contournée.
- L'archive d'AgendaDeMinistre.fr (2020 à 2022, CC BY) n'est pas lue : elle vient d'un tiers et ses fichiers ont une forme par ministre.

## Sources étudiées

Les lignes suivantes documentent l’accès et les limites observées. Les volumes publiés et les dates de vérification sont sur la page Méthode du site et dans `/api/etat`.

| Source | Données et conditions |
|---|---|
| [JORF](https://echanges.dila.gouv.fr/OPENDATA/JORF/) | Stock officiel depuis 1990 et flux incrémentaux sous Licence ouverte 2.0. Les articles et métadonnées XML sont rapprochés par identifiants. Les incréments contiennent aussi des révisions historiques. |
| [Déclarations HATVP](https://www.hatvp.fr/consulter-les-declarations/?anchor=open-data) | Export XML et données sous Licence ouverte. Les déclarations sont des affirmations publiées du déclarant. Elles peuvent disparaître à la fin de ses fonctions. Les rubriques privées sont hors périmètre. |
| [Recherche d’entreprises](https://www.data.gouv.fr/dataservices/api-recherche-dentreprises) | Accès sans authentification. La résolution certaine requiert un identifiant attesté. Respecter les restrictions de diffusion et la limite annoncée de 7 requêtes par seconde par IP. |
| [Wikidata](https://www.wikidata.org/wiki/Help:Data_access) | Données structurées sous CC0. Les références et les qualificatifs temporels sont disponibles sur les déclarations. Une relation professionnelle sensible requiert une corroboration primaire. |
| [RNE INPI](https://data.inpi.fr/content/editorial/Acces_API_Entreprises) | L’accès API exige un compte INPI Connect, la sélection de la base, l’acceptation de la licence et des identifiants techniques. La qualification avec un compte reste à faire. La licence impose des restrictions de rediffusion. |
| [Avis HATVP](https://www.hatvp.fr/consulter-les-deliberations-et-avis/) | La couverture est sélective. Un avis favorable documente un projet de mobilité et son examen. La licence spécifique de réutilisation des avis reste à vérifier. |
| [Décrets de déport](https://www.data.gouv.fr/datasets/registre-de-prevention-des-conflits-d-interets) | Le dernier export XML publié par le Premier ministre sur data.gouv.fr est contrôlé chaque jour, sous Licence ouverte Etalab. Demotrack reprend une fois chaque décret numéroté dont le lien Légifrance est exploitable, avec son numéro, sa date de signature et la fonction ministérielle. L’export couvre plusieurs gouvernements et sa date de mise à jour peut différer de celle de la [page du registre](https://www.info.gouv.fr/publications-officielles/registre-de-prevention-des-conflits-dinterets). La couverture porte sur les décrets signés. La validité, la prise d’effet, la portée et les abstentions en Conseil des ministres relèvent des textes et du registre officiels. |
| [Lobbying HATVP](https://www.hatvp.fr/open-data-repertoire/) | Export JSON quotidien sous Licence ouverte. Les actions sont déclarées, avec le plus souvent des catégories de responsables comme destinataires. Le répertoire est limité à l’année en cours et aux cinq précédentes. |
| [Registre de transparence de l’Union européenne](https://data.europa.eu/data/datasets/transparency-register) | Deux exports XML quotidiens : les inscrits, et les personnes accréditées au Parlement européen. Lus chaque semaine, avec les éditions de janvier et de juin depuis juin 2022, pour les seuls inscrits dont le siège est en France. Aucun numéro SIREN : le nom et le département servent à retrouver la personne morale. |
| [Rencontres de la Commission européenne](https://data.europa.eu/data/datasets/european-commission-meetings-with-interest-representatives) | Quatre exports XML refaits chaque jour : les trois dernières Commissions, et les directions. Lus chaque semaine. Chaque organisme reçu porte son numéro au registre de transparence. |
| [Assemblée nationale](https://data.assemblee-nationale.fr/) | Exports JSON par législature sous Licence ouverte. Les identifiants PA, PM et PO relient acteurs, mandats et organes. Les votes individuels sont limités aux scrutins publiés. Les présences en réunion ne sont reprises que des listes publiées, depuis juin 2017. |
| [Assemblée nationale, historique des députés](https://data.assemblee-nationale.fr/acteurs/historique-des-deputes) | L’import AMO30 conserve les identités des députés et les mandats datés à l’Assemblée de la XIᵉ à la XVIᵉ législature. Les identifiants PA, PM et PO sont partagés avec le flux courant. Le worker vérifie l’archive chaque semaine. |
| [Sénat](https://data.senat.fr/) | Archives SQL à lire comme des fichiers de données et licence spécifique exigeant source et date de mise à jour. DOSLEG contient des votes nominatifs pour les scrutins publics depuis octobre 2006. |
| [DECP](https://www.data.gouv.fr/datasets/donnees-essentielles-de-la-commande-publique-fichiers-consolides) | Consolidation sous Licence ouverte. Les fichiers contiennent des identifiants d’acheteur, de marché et parfois plusieurs titulaires. Les schémas changent selon la période. |
| Biographies et CADA | Des organigrammes nominatifs, descriptions de fonctions, délégations et notices professionnelles peuvent combler des lacunes. Examiner la communicabilité, la provenance et les conditions de réutilisation avant import manuel. |
