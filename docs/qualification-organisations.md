# Qualification des identités d’organisation

## Ce que désigne le numéro

Le [SIREN](https://www.insee.fr/fr/metadonnees/definition/c2047) identifie une
[unité légale](https://www.insee.fr/fr/metadonnees/definition/c1044).
Le [SIRET](https://www.insee.fr/fr/metadonnees/definition/c1841) désigne un
établissement de cette unité. Ses neuf premiers chiffres permettent de
chercher un rattachement. Deux établissements, deux services ou une filiale et
sa maison mère gardent leur identité propre. Le numéro commun ne suffit pas
pour assimiler une mention de service à la personne morale.

L’adaptateur conserve ce qu’affirme la pièce et qui en répond. Le moteur
compare des observations d’organisation. Une mention d’identité appuyée par
un registre contrôlé doit être indépendante de ce registre. Une copie de sa
fiche ne constitue pas un second témoignage. Un autre registre compatible en
concurrence empêche la confirmation, même si sa fiche ne peut pas être publiée.
Un client déclaré ou une partie à un marché justifie une vérification, sans
assimiler le déclarant ou l’acheteur à cette organisation.

Le nom affiché peut changer. Le libellé seul ne justifie ni une fusion ni une
succession juridique. Le périmètre de cet essai se limite aux identifiants
documentés. La [politique de rapprochement de l’ONS](https://www.ons.gov.uk/aboutus/transparencyandgovernance/datastrategy/datapolicies/datalinkageandmatchingpolicy)
invite à mesurer séparément les faux rapprochements et les liens manqués.
Nous distinguons aussi l’absence de candidat d’une décision ambiguë.

## Quatre déposants du Journal officiel

La DILA publie les [dépôts de comptes](https://www.journal-officiel.gouv.fr/pages/associations-comptes/)
et donne accès à ses [données ouvertes](https://www.journal-officiel.gouv.fr/pages/donnees-ouvertes-et-api/).
Nous avons pris le dépôt du parcours historique S52 et les trois unités de
forme juridique 9220 déjà contrôlées dans l’archive V avec un dépôt disponible
pour 2025. Les références servent à reproduire cette sélection. Aucun nom,
numéro ni lien attendu du tableau n’est une règle du moteur.

| Déposant | Dépôt DILA (SIREN et clôture) | Document de contrôle extérieur aux deux flux |
| --- | --- | --- |
| Fonds mondial pour la nature France | `302518667_30062022` | [Mentions légales du WWF France](https://www.wwf.fr/a-propos/qui-sommes-nous/mentions-legales) |
| Groupe SOS Solidarités | `341062404_31122025` | [Recueil des actes administratifs de Nouvelle-Aquitaine, p. 11](https://www.prefectures-regions.gouv.fr/nouvelle-aquitaine/irecontenu/telechargement/102208/649106/file/recueil-r75-2023-010-recueil-des-actes-administratifs.pdf#page=11), colonnes distinctes pour le gestionnaire et l’établissement |
| Paris Europlace | `393769252_31122025` | [Contribution de l’association du 30 janvier 2025, p. 1](https://www.paris-europlace.com/docs/2025145420_100512088_paris-europlace-single-market-strategy-2025-have-your-say-3.pdf#page=1) |
| Wimoov | `422136143_31122025` | [Conditions générales du service Terr’Moov, p. 1](https://wimoov.org/wp-content/uploads/2025/01/CONDITIONS-GENERALES-PRM-030125.pdf#page=1) |

Ces documents permettent de contrôler le déclarant et son numéro. Ils ne
comptent pas comme de nouvelles autorités dans Demotrack. Le déposant peut
aussi être l’auteur du document de contrôle. La DILA a renvoyé une réponse distincte par dépôt.
Chaque observation cite son propre document avec son URL, sa localisation
et son empreinte. Les quatre contrôles du registre ont aussi chacun leur
pièce. Les huit observations portent huit empreintes de documents différentes.
À la révision [#300](https://github.com/armeldemarsac92/demotrack/pull/300),
un manifeste de collecte associait les quatre références et leurs empreintes
dans un ordre stable. Une sélection partielle masquait des appuis encore
valables. La [qualification des dépôts historiques](qualification-depots-historiques.md)
décrit la reprise des pièces, le suivi des rectificatifs par dépôt et
l’accès aux preuves de plusieurs exercices.

### Comparaison du 22 décembre 2026

Le témoin reprend le moteur de [#299](https://github.com/armeldemarsac92/demotrack/pull/299),
avec le lecteur de dépôts, sa configuration et la liaison de chaque observation
à sa pièce. Le modèle de cette révision ne porte pas encore l’origine typée de
l’identifiant. Les quatre clés, les localisations, les noms, les identifiants,
les versions, les adresses et les empreintes des pièces concordent entre le
témoin et les deux nouvelles collectes. La comparaison porte donc sur la chaîne
complète, admission comprise. Elle n’isole pas la performance d’un algorithme
de comparaison à candidats constants.

| Mesure locale | Moteur #299 avec lecteur | Origine et portée typées |
| --- | ---: | ---: |
| Dépôts projetés par le worker | 4 | 4 |
| Demandes du registre rattachées à l’événement | 0 | 4 |
| Consultations acceptées sur les mêmes quatre clés | 0 | 4 |
| Paires confirmées parmi les quatre attendues | 0 | 4 |
| Fausses fusions parmi les douze paires distinctes | 0 | 0 |
| Déposants laissés sans lien | 4 | 0 |
| Précision sur les confirmations | non définie | 4/4 |
| Rappel sur les paires attendues | 0/4 | 4/4 |

Sur le témoin, les quatre essais ont retourné `unattested` avant interrogation
du registre. Dans le nouvel essai, le worker a inscrit les quatre demandes,
effectué les consultations réelles et projeté les résultats.
Les cinq événements ont reçu leur accusé de traitement. Les douze paires de
SIREN différents n’ont produit aucune décision positive. Le moteur ne les a
pas enregistrées comme douze exclusions. Cette sélection par identifiant
connu ne mesure ni la couverture nationale, ni les homonymes difficiles, ni
les mentions dépourvues de SIREN.

La recherche par SIREN a rendu une fiche par déposant. L’annuaire regroupé
comptait quatre entrées. L’ouverture par l’identifiant alternatif conduisait
à la même fiche et les huit références ont rendu les localisations, URL et
empreintes attendues. Ce petit stock ne comportait aucune arête d’activité.
Sur une copie, la reconstruction a conservé les quatre identités. Après le
retrait du premier dépôt, son lien est passé à `superseded`. La première
lecture suivant le retrait avec le cache Redis chaud a donné 404 sur le
déposant et sa pièce. La recherche par numéro n’a plus rendu ce déposant.
Les trois autres liens et leurs six preuves sont restés accessibles sans
référence au document retiré. Un nouvel import de la même sélection n’a pas
rétabli la pièce.

### Reproduire sur une base de qualification isolée

1. Renseigner `AssociationAccounts:Deposits` avec les références du tableau.
   Activer uniquement les vérifications d’unités légales pour cet essai.
2. Lancer `canonical import jo-associations` et laisser le worker projeter
   l’édition. Contrôler les demandes et leur événement d’admission.
3. Attendre les quatre résultats du registre et leurs reçus de traitement.
   Couper la collecte automatique avant l’import du répertoire complet.
4. Comparer les décisions avec les seize paires possibles, puis ouvrir
   `/annuaire?vue=organisations`, la recherche, la fiche et ses justificatifs.
5. Sur une copie jetable, lancer `canonical rebuild jo-associations`.
   Renseigner la référence de dépôt sur l’entrée standard de
   `canonical withdraw jo-associations document` et rejouer les lectures.

Les données des services publics évoluent. Conserver la version et les
empreintes de l’essai avant d’interpréter une différence entre deux collectes.

## Les mêmes déposants dans l’archive V

Sur une copie isolée de l’archive, l’import du Journal officiel a apporté
quatre observations à des déclarants déjà présents dans le registre des
représentants d’intérêts. Trois avaient aussi une inscription vérifiée. Le
worker a traité l’événement, puis nous avons lancé la vérification manquante
sur le quatrième SIREN. Les deux nouveaux événements ont été acquittés.
Les traitements IA et les autres collectes externes étaient désactivés.

Les 140 décisions d’identité actives sur SIREN sont passées à 145. Trois
déposants gagnent chacun une preuve et un rapprochement. Pour le quatrième,
deux mentions ont trouvé l’inscription nouvellement vérifiée. Les deux
déclarations d’un même organisme ne sont pas deux autorités indépendantes.
Chacune a été rapprochée séparément de la pièce du registre.

- Pour chacun des quatre SIREN, les trois identifiants de fiche ont ouvert
  la même fiche canonique. La recherche a rendu un résultat, l’identité deux
  liens. Les douze pièces ont été rouvertes avec leur empreinte, leur URL et
  leur localisation. Le graphe à partir du dépôt a rendu la même racine
  et une preuve d’activité consultable dans chacun des quatre cas.
- Dans Chrome, à 390 et 1 280 pixels, le parcours du premier dépôt a permis
  de parcourir deux pages de l’annuaire, de retrouver le résultat unique,
  d’ouvrir les trois justificatifs distincts et les activités de représentation.
  L’explorateur affichait dix relations. La preuve principale, son empreinte et
  la commande de fermeture étaient présentes. Aucun débordement horizontal
  ni erreur de page sur ces parcours.
- La reconstruction des dépôts a conservé les 145 paires avec les mêmes
  observations et les mêmes effectifs de transitions. Après remplissage du
  cache Redis, le retrait du premier dépôt a masqué la pièce et son ancienne
  fiche. Les deux autres preuves sont restées accessibles. Recherche et graphe
  ont immédiatement retrouvé la fiche antérieure. Le nombre de décisions
  courantes est passé à 144, celui des transitions de remplacement de 25 à 26.
  Les neuf pièces des trois autres groupes sont restées accessibles
  sans mention du dépôt retiré.

## Import réel dans les deux ordres

Les données du répertoire au 22 décembre ont une autre empreinte que
l’extrait de V. Nous avons donc refait deux collectes sur des bases neuves
pour comparer les mêmes pièces avec les mêmes droits.

1. Dépôts d’abord. L’import des quatre comptes a déclenché quatre demandes.
   Le worker a interrogé le registre, admis les réponses et projeté les liens
   sans commande par SIREN. Seule la collecte des unités légales était active.
   Nous avons ensuite coupé les collectes automatiques et importé le
   répertoire complet avec `canonical import lobbying`.
2. Répertoire d’abord. La collecte automatique des unités légales est restée
   coupée. Nous avons attendu la projection de l’export puis déclenché
   uniquement les quatre contrôles du tableau par la commande d’import.
   Après les quatre réponses, nous avons importé les mêmes dépôts.

Les workers ont acquitté six événements par base, sans échec ni analyse IA.
L’export a fourni 203 425 observations dans chaque essai. Les 17 529 autres
demandes sont restées en attente. Aucun appel au registre pour celles-ci.

| Comparaison par clés métier | Éléments identiques dans les deux bases |
| --- | ---: |
| Pièces publiques par jeu, clé et empreinte SHA-256 | 9 |
| Manifestes internes de collecte | 1 |
| Attestations d’origine des identifiants d’organisation | 3 815 |
| Entrées projetées par type, producteur, clé et nom normalisé | 23 081 |
| Décisions avec méthode, version, état et extrémités | 8 |
| Orientations des huit paires vers quatre fiches | 8 |
| Demandes par type, clé, résultat et priorité | 17 533 |
| Relations de clients par déclarant, unité et SIREN | 5 |

Pour les huit paires, les autorités, références d’origine, URL, empreintes et
localisations des deux appuis coïncident aussi. La comparaison ignore les
numéros de séquence internes, horodatages d’arrivée et échéances. L’ordre
des transitions intermédiaires peut différer.

Après l’import des dépôts en premier, les 40 lectures HTTP ont répondu 200.
Pour chaque organisme, les trois clés ont ouvert la même fiche et la
recherche par SIREN a rendu un résultat. Le contrôle a rouvert les trois
pièces d’identité et une preuve d’activité à partir du graphe. Ce parcours
local sur quatre unités ne qualifie ni la charge globale ni toutes les
vérifications qui restent en file.

## Marchés publics et preuves par établissement

Le numéro de recherche est calculé en C# à l’admission et à la reprise des
anciennes observations. Un établissement avec un SIRET documenté ne doit
pas recevoir les marchés d’un autre établissement sous le même SIREN.
Un numéro contradictoire ne sert pas au rapprochement. La sélection des
candidats précède la vérification des droits en lecture. Chaque résultat
doit encore justifier sa publication et celle de sa pièce.

Sur la copie de V, deux recherches SQL dépassaient cinq secondes avant
correction. La lecture d’un marché depuis une fiche atteignait aussi le
délai de deux secondes. Le parcours local suivant utilise les délais de
l’application sans modification. Les mesures portent sur une exécution et
ne constituent pas une mesure de charge.

| Lecture HTTP | Résultat observé | Durée |
| --- | --- | ---: |
| Recherche sans texte | 24 résultats | 1 227 ms |
| Préfixe `assoc` | 2 résultats | 89 ms |
| Texte absent | 0 résultat | 58 ms |
| Page de 100 | Même début que les deux premières pages de 24 | 658 ms |
| Deuxième page de 24 | Curseur de la première page | 192 ms |
| Marché depuis la première fiche | Même clé, version, partie et pièce | 94 ms |
| Liste de la fiche, recherche par SIRET et ancienne route | Les mêmes 7 marchés sur les deux premières routes, 7 sur la troisième | 71, 43 et 228 ms |

Les deux présentations dans Chrome à 390 et 1 280 pixels ont permis de passer
de la recherche à la version du marché, aux parties et aux modifications.
Elles ont aussi permis d’ouvrir la preuve et son empreinte, les sept marchés
de l’établissement, les versions du premier marché et la fiche d’une partie.
Le contrôle du second producteur de marchés utilise des données fictives.
Aucune seconde collecte réelle de marchés n’est déduite de ce scénario.

## K01, K04, K16 et S52 · reprise du stock de #299

Avant l’ajout des dépôts, la comparaison avec l’archive de #299 porte sur la
même base, copiée avant la migration. Pour chaque ligne du tableau, les clés
et les champs comparés ont gardé la même empreinte.

| Contenu comparé | Nombre |
| --- | ---: |
| Relations de clients et leurs observations d’appui | 312 |
| Preuves de SIREN des clients | 22 145 |
| Correspondances actives des unités légales | 140 |
| Contributions à l’annuaire et leurs droits | 332 686 |
| Travail de réexamen en attente | 1 |

Les 907 reçus, les 840 tentatives d’analyse, le budget et les 24 retraits
sont inchangés. Aucun lot IA en attente. La reprise conserve les 149 unités
vérifiées et les 3 282 appuis de publication.

Le nombre de fonctions applicatives passe de 238 à 223 sur base neuve et de
504 à 488 sur l’archive. La mesure utilise `pg_proc` dans les schémas
`ingestion`, `knowledge`, `read_model`, `events` et `operations`. Aucune fonction
SQL n’est ajoutée. La sélection des appuis, le réexamen des concurrents et les
transitions d’identité sont en C#. Les lectures vérifient les pièces courantes
dans leur transaction.

## Limites de la reprise

La reprise directe de l’archive de 588 à 599 migrations a pris 49,4 s,
puis 0,84 s sans changement au second passage. Les deux mandats d’entreprise
ont conservé leurs références de poste, lot, SIREN et justificatif de registre.
Les scénarios de concurrence entre deux registres et de perte du dernier
appui d’une commune sont des essais PostgreSQL sur pièces fictives.
Les lectures de fiches restent à mesurer sous charge. L’ouverture du premier
dépôt a pris 4,8 s sur le premier passage mobile, 1,4 s sur le second passage
à 1 280 pixels.

La concordance d’un dépôt avec une fonction de notice et la conservation de
cette fonction après retrait de la pièce restent à démontrer sur le parcours
S52 complet. L’essai des quatre déposants ne mesure pas la résolution
d’organisations sans numéro commun. Le [contrôle de l’annuaire et du
répertoire](qualification-organisations-sans-numero.md) couvre ce cas
sur deux producteurs, avec une confirmation et deux positifs non réunis.

## Reprise autonome des demandes du registre

Le 22 décembre, sur une base neuve réservée à cette épreuve, le worker
planifié a collecté les neuf éditions des [dépôts](qualification-depots-historiques.md)
sans import ciblé. Six publications courantes et quatre demandes du registre
en résultent. Trois vérifications ont abouti. Après la sixième limitation du
dernier SIREN, son compteur valait six et sa prochaine échéance était vide.
Le worker ne pouvait plus le sélectionner.

La file commune garde la date de nouvelle tentative même en fin de cycle.
L’heure supplémentaire après le sixième essai s’applique au registre.
Un délai fournisseur plus long prévaut. La recherche d’un nom conserve
la page déjà reçue. Les baux expirés relèvent de la file, y compris si
une nouvelle attestation, un import ou la détection des noms arrive avant
sa relève. Seules les demandes admises du registre avec une ancienne panne
temporaire sans échéance et sans bail peuvent reprendre par cette récupération
du stock. Le worker revérifie les appuis avant l’appel. Les refus définitifs,
les continuations et les attentes de budget restent exclus.

Sur la même base, sans modifier la demande, le redémarrage a repris le
SIREN isolé. Les neuf éditions ont gardé leurs empreintes, états et heures
de confirmation. Après six nouvelles limitations, la demande avait une
échéance à 15 h 58 UTC et un compteur remis à zéro. Un autre redémarrage
a conservé cette date. Les trois autres vérifications restent acquises.
Les douze événements ont leurs reçus. Trois identités et quatre liens
ont donné 17 réponses HTTP 200, graphes, pièces et relectures inclus.
À 390 et 1 280 pixels, les quatre preuves s’ouvrent depuis les trois fiches
avec leur clôture distincte de la publication, sans débordement ni erreur.
À 15 h 58 UTC, le worker a repris de lui-même la quatrième recherche.
Une nouvelle série d’échecs temporaires s’est terminée à 16 h 09 UTC.
La tentative de 17 h 09 UTC a abouti. Les quatre demandes portent désormais
l’état `checked`. Nous n’avons pas modifié les échéances, réarmé la demande
ou relancé la collecte des dépôts. Les neuf éditions ont conservé leurs
identifiants, empreintes et heures de confirmation. Le journal contient
13 événements et 13 reçus. Aucune analyse payante n’a été déclenchée.

Les quatre fiches mènent aux six dépôts courants. Les 24 lectures HTTP
ont répondu 200, dont les relectures via Redis, les preuves et les graphes.
À 390 et 1 280 pixels, les six pièces s’ouvrent depuis leurs fiches avec
la date brute, sa valeur au jour près, son repère et une date distincte
de publication. Les trois pièces BODACC C indiquent aussi le type de
dépôt. Nous n’avons relevé aucune erreur de page ni débordement.
Ces résultats portent sur la sélection planifiée du laboratoire et sur
des réponses réelles du registre.

Sur copie de V, 23 638 entrées de recherche d’employeurs étaient disponibles.
Dans une transaction annulée, l’ancienne fonction de planification a servi
de témoin. Les lots C# de 96 puis 192 demandes ont conservé exactement les
clés, révisions, identifiants d’événements, priorités et empreintes d’entrée.
Un troisième lot de 192, après suppression de la fonction par la migration
`524zjf`, donne les mêmes 480 demandes cumulées et 23 158 restantes.
Les sélections ont pris entre 5,3 et 6,3 s sur cet échantillon. Aucune
recherche extérieure n’a été lancée sur la copie. Le passage de 605 à 606
migrations puis un second passage ont préservé les empreintes des reçus,
tentatives d’analyse, budget et retraits. Sur le schéma neuf, le nombre
de fonctions applicatives passe de 223 à 222.

Les 22 tests ciblés passent sur chaque schéma. Les simulations couvrent
la dernière limitation par SIREN et par nom, la reprise de la page suivante,
les délais plus courts et plus longs que le cycle, le bail perdu depuis
une seconde ou trente jours, une nouvelle admission avant récupération
et une issue définitive. Les tests vérifient aussi la reprise BODACC,
la recherche dans un catalogue et la conservation des réservations IA.
Cette expérience ne mesure pas le débit en charge ni le délai de réponse
normal du registre.

Un [contrôle de seconde page](https://github.com/armeldemarsac92/demotrack/pull/304#discussion_r5019256434)
a révélé une autre différence. Les 480 premières admissions ne testent
pas le changement de rang d’une demande déjà admise. Une entreprise
d’abord en deuxième position peut revenir seule. Réécrire sa priorité
annulait le lien à l’événement. Le planificateur garde sa priorité initiale
et l’événement de la première page. La demande peut alors reprendre à la
page deux après limitation et redémarrage. Le renouvellement par SIREN
conserve aussi cette priorité à événement identique.
