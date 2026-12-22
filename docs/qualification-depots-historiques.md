# Dépôts de comptes et continuité des preuves

## Ce qu’un lecteur peut vérifier

Depuis la fiche d’une organisation, le lecteur peut ouvrir chaque exercice
qui atteste l’inscription, puis la pièce distincte du registre. Plusieurs
exercices ne créent ni une seconde personne morale, ni une seconde autorité.
La dénomination visible vient de la dernière publication encore utilisable.
Une correction vise le dépôt désigné par l’éditeur. Une omission de collecte
ne change pas l’état de publication.

Le [signalement sur #300](https://github.com/armeldemarsac92/demotrack/pull/300#issuecomment-7935153338)
est reproductible. Sur `3f253346`, deux dépôts A et B puis la seule sélection B
ramenaient les attestations JO visibles de deux à zéro dès l’admission puis à
une après projection. Ce contrôle a utilisé les réponses publiques conservées
à l’octet près, le moteur de #300 et deux contrôles directs du registre.

## Pièces du 22 décembre 2026

| Collection | Sélection de contrôle | Ce que vérifie la pièce |
|---|---|---|
| [Comptes des associations](https://www.journal-officiel.gouv.fr/pages/associations-comptes/) | `302518667_30062022` et `341062404_31122025` | La première attestation reste disponible quand la collecte suivante ne porte que sur la seconde. |
| Même collection | `341062404_31122024` et `341062404_31122025` | Deux clôtures du même déclarant. |
| [BODACC C](https://www.data.gouv.fr/dataservices/api-bulletin-officiel-des-annonces-civiles-et-commerciales-bodacc) | `C20250054524` et `C20260047883` | Le même SIREN, `483227146`, dépose les comptes des exercices clos les 31 octobre 2024 et 2025. |
| BODACC C | `C202600478734` puis `C2026006411870` | Le rectificatif déplace la clôture du 31 décembre 2025 au 31 décembre 2024. L’identité du dépôt repose sur l’avis initial. |
| BODACC C | `C202600477011` puis `C202600816914` | Annulation reliée explicitement au premier avis. |

L’adaptateur BODACC parcourt les avis de dépôt de comptes de personnes
morales. Il vérifie le numéro d’immatriculation, le renvoi natif, le numéro
et la date de parution avant d’accepter un successeur. Il refuse les renvois
ambigus ou incomplets. Le moteur ne reprend ni les coordonnées ni la liste des
administrateurs. Les deux collections sont diffusées par la DILA. Elles
testent deux formats et deux modes de correction. L’inscription vérifiée
au registre apporte une pièce distincte. Multiplier les avis d’un déclarant
ne rend pas ses déclarations indépendantes.

## Vérifications PostgreSQL et HTTP

- Le scénario A+B puis B seul couvre simultanément les deux collections.
  Côté BODACC, A est `C20250054524` et B est `C202600478734` corrigé.
  Le moteur a projeté les quatre demandes de registre. Nous avons exécuté
  les contrôles par import ciblé. Sur base neuve et sur le schéma historique de V,
  la collecte partielle ne crée aucun événement. À l’état initial, après la
  sélection partielle puis après reconstruction, 20 réponses HTTP par état
  et par base, soit 120 réponses 200. Les huit références, URL, localisations
  et empreintes de chaque base restent identiques. Les lectures répétées
  utilisent le cache de sortie Redis de l’API. Les permaliens de pièces sont
  relus directement.
- Les deux ordres d’arrivée des exercices donnent les mêmes identifiants
  d’organisation, preuves et exercice affiché. La recherche par SIREN
  retourne une seule fiche et le graphe retrouve la même racine. Ces deux
  dossiers isolés ne démontrent pas de nouvelle arête dans le graphe.
- Le retrait du premier appui laisse la fiche, le registre et l’autre preuve.
  Le dernier retrait rend les preuves concernées inaccessibles. Le contrôle
  a aussi été effectué en retirant l’exercice le plus récent en premier sur
  le schéma restauré. Les deux séries finales comptent chacune 88 lectures des
  fiches, pièces et entrées du catalogue, dont 58 réponses 200 et 30 réponses
  404 attendues. Le catalogue renvoyait auparavant 404 pour l’exercice
  secondaire. Le lecteur peut maintenant consulter les deux pièces par leurs
  deux chemins publics. Les tests PostgreSQL sur pièces fictives
  isolent la correction d’un seul exercice, le rejeu périmé, l’ordre de
  livraison inversé, la reconstruction et le dernier retrait.
- L’interface de contrôle a affiché les trois pièces distinctes sur des
  écrans de 390 et 1 280 pixels, avec ouverture du justificatif et sans
  débordement horizontal.

Les 14 tests ciblés passent sur base neuve et sur le schéma historique
restauré. Huit vérifications de collecte, dont une partie couvre aussi la
cadence, passent sur base neuve.

## Migration, corrections et retraits

La migration conserve les anciennes références de lots et de documents.
Sur la copie #300 avec A+B, puis sur celle où B seul avait remplacé A+B,
les quatre permaliens initiaux répondent 200 avec les pièces d’origine.
Deux sélections citant exactement la même pièce gardent leurs permaliens
sans compter la pièce deux fois. Une troisième copie reproduit le cas où
l’événement A avait été acquitté comme dépassé avant la première projection.
Une seule demande de registre existait avant reprise, les deux sont présentes
après reprise, avec les deux reçus intacts.

Pour éprouver un retrait anticipé, nous avons enregistré sur des bases
isolées la clé de l’annulation BODACC avant collecte et, dans l’autre cas,
celle du rectificatif. Le rang du successeur interdit le retour du
prédécesseur. Aucun document, lot ou justificatif public de l’édition
interdite n’est enregistré. Chaque essai conserve les quatre exercices
autorisés des deux autres unités et leurs deux pièces de registre.
Ce contrôle local ne signifie pas que l’éditeur a retiré ces pièces.

L’archive V complète passe de 599 à 600 migrations puis reste à 600. Les
empreintes des 907 reçus, 840 tentatives d’analyse, du budget et des 24
retraits restent identiques. Les 312 relations de clients, le travail de
suivi, les 22 145 mentions de clients avec SIREN, les 140 rapprochements
d’unité légale et les 332 686 contributions conservent leurs empreintes.
Le saut direct depuis les 211 migrations du stock de personnes appelait
une vue absente. La reprise des projections attend maintenant que les vues
soient installées dans la même transaction. Les 8 579 personnes projetées,
6 442 lignes de naissance et 802 décisions donnent les mêmes empreintes
qu’avec la version intermédiaire.

## Lectures et limites

Sur V, lire une seule pièce par sa référence faisait vérifier 9 079 fiches.
Le contrôle sur l’identité liée à cette observation ramène ce nombre à une.
Le contrôle des deux documents d’un rapprochement a aussi été limité aux
identifiants de preuve demandés. Le plan intermédiaire parcourait
1 926 241 observations. Sur le même exemple, l’exécution SQL est passée
de 10,1 s à 0,49 s, hors planification. Trois fiches, leurs six pièces et
les trois relectures en cache ont répondu 200. La première ouverture HTTP
a pris 2,9 s. Le test par dénomination secondaire a retrouvé la bonne fiche.
Les 13 lectures de marchés, navigation et preuves ont aussi répondu 200.
Ces mesures ponctuelles ne qualifient ni la charge ni le seuil global.

Les appels directs ont rencontré des expirations du client HTTP avant
réussite des nouvelles tentatives. La cadence hebdomadaire après redémarrage,
le changement de sélection et les réponses 429 et 503 avec `Retry-After`
sont vérifiés par simulation. Les épreuves n’impliquent aucune nouvelle
analyse payante. Restent notamment les organisations sans numéro partagé,
le parcours complet S52 et les campagnes de charge.

## Reprise par dépôt et clôtures attestées

Le [second contrôle du 22 décembre sur #301](https://github.com/armeldemarsac92/demotrack/pull/301#issuecomment-7951904503)
a identifié deux pertes possibles. Une panne sur B pouvait empêcher
l’admission de A. La clôture de l’exercice restait enfouie dans le repère.

Les lecteurs livrent une chaîne complète par référence initiale.
Le planificateur garde les références engagées dans `ingestion.pending_filing`.
L’admission enregistre la chaîne, l’événement et sa confirmation dans la
même transaction. Une panne locale laisse les autres références progresser.
Si le producteur impose un délai, le client cesse de l’interroger, y compris
depuis un autre flux utilisant la même API. Après interruption, les références
inachevées ou arrivées à échéance sont de nouveau éligibles.

Chaque édition porte la clôture attestée, sa précision, la valeur et le
repère d’origine avec le type de dépôt lorsqu’il est fourni. Le lecteur les
retrouve sur la pièce ouverte depuis la fiche. Une annulation sans date,
un document interdit ou une ancienne clôture non vérifiable restent sans
date déduite. La réimportation vérifie le document et l’observation avant
de compléter les champs inconnus. Aucun repère textuel n’est interprété.

### Vérifications avec les pièces publiques

- Sur une base neuve, une expiration HTTP réelle pour `C20260047883`
  a laissé huit éditions acquittées, cinq publications actives et cette
  seule référence en attente. Après une autre expiration puis une réussite
  sur la même sélection, les huit éditions ont gardé leurs identifiants,
  empreintes, états et heures de confirmation. Une seule édition s’est ajoutée.
- Sur base neuve et schéma historique restauré, neuf éditions, six preuves
  courantes, quatre vérifications ciblées du registre et treize reçus.
  Les 24 lectures HTTP par base ont rendu les mêmes six références, pièces,
  dates, types et rattachements. Les fiches, pièces et graphes incluent des
  lectures répétées avec le cache de sortie Redis. Sur les quatre fiches,
  les six preuves s’ouvrent à 390 et 1 280 pixels sans débordement.
- Après migration d’une base de la version précédente, trois clôtures
  inconnues avant rejeu ont été récupérées sur les mêmes empreintes,
  sans quatrième événement. L’initial BODACC conserve le 31 décembre 2025
  et reste inactif. Son rectificatif retient le 31 décembre 2024, publié
  le 2 avril 2026. Pour `341062404_31122024`, le JO indique le 31 décembre
  2024 et une publication le 16 septembre 2025.
- Retrait local de `C20250054524` sur base neuve et de
  `341062404_31122025` sur le schéma historique. Avant et après
  reconstruction, pour chaque base avec cache déjà alimenté, la preuve
  retirée répond 404. Les cinq autres rendent toujours leurs dates et
  les deux lectures de la fiche écartent la preuve retirée.
- Deux migrations sur copie intégrale de V, de 602 à 605 puis 605.
  Les empreintes des reçus, tentatives d’analyse, budget, retraits,
  clients, suivis, mentions, candidats et contributions cités plus haut
  sont inchangées. Les trois fiches, leurs six pièces et trois secondes
  lectures ont répondu 200.

### Vérifications contrôlées

Les 23 tests ciblés passent sur les deux schémas. Ils couvrent notamment
l’annulation de A puis la panne de B pour les deux lecteurs, une chaîne
incomplète, des conflits en ordre inverse avec un troisième lecteur, le
respect des délais après redémarrage, la réutilisation ambiguë d’un avis
déjà retiré, les corrections, les retraits et la reconstruction. Les erreurs
HTTP provoquées dans ces tests et les retraits locaux sont simulés. Ces
contrôles ne mesurent ni la couverture nationale ni la tenue en charge.

## Avis revendiqué par plusieurs dépôts

Le [signalement sur #303](https://github.com/armeldemarsac92/demotrack/pull/303#issuecomment-7955882189)
concerne deux clés différentes qui citent le même avis natif. Avec le binaire
de #302, une sélection commune échoue avant admission. Deux sélections
successives publient les deux dépôts. Avec #303, la première clé gagne et
la seconde provoque un rejet. Aucune de ces issues ne prouve l’attribution.

Chaque adaptateur transmet la référence de l’avis avec la preuve. Le moteur
des dépôts mémorise son empreinte et retrouve les chaînes liées, y compris
chez un autre lecteur. Le code C# réexamine les revendications et suspend
les appuis concurrents dans la transaction qui constate le conflit. Chaque
clé conserve son dernier reçu. Les transitions sont enregistrées dans
`knowledge.filing_notice_transition`. Les autres chaînes restent autonomes.

Une correction admissible désignant un autre avis ou une annulation documentée
permet de réexaminer l’attribution. Une référence omise et une pièce interdite
ne libèrent pas l’avis antérieur. Quand une ancienne référence arrive après
une correction sans référence, le moteur peut enregistrer son empreinte
sans republier l’édition remplacée. Le retrait reste prioritaire.

### Contrôles de convergence du 22 décembre 2026

- Deux références fictives liées à des unités différentes et une troisième
  indépendante. Les tests croisent les ordres d’arrivée, le retrait préalable
  de chaque côté, les sélections séparées, une correction et un autre lecteur.
  Sur deux copies de #302, trois dépôts étaient initialement visibles. Après
  migration et rejeu, les deux litigieux ont chacun une transition et leur
  demande au registre est suspendue. La troisième demande reste éligible.
  Les trois reçus sont conservés.
- Sur schéma neuf dans un ordre et restauré dans l’ordre inverse, vérifier
  l’en-tête `Age` pour la recherche, la fiche et le graphe avant d’admettre
  la seconde référence. En 2,58 s et 4,99 s, avant livraison de l’événement
  et avant les 30 s du cache, la recherche ne donne plus que le tiers. La
  fiche, le graphe et l’ancienne preuve du premier dépôt répondent 404.
  Même état après livraison, rejeu et reconstruction. Après correction,
  trois fiches sont visibles, la preuve indépendante est inchangée et les
  deux bases ont trois transitions et quatre reçus. Deux essais sans cache
  chaud attesté pendant les tests concurrents ont été écartés.
- Sur deux lecteurs fictifs, bloquer la résolution, mettre en attente la
  correction de B puis la livraison de A et libérer le verrou. La livraison
  relit la preuve après acquisition. Avant cette correction, le dépôt de A
  était public sans sa fiche. Les deux sont maintenant visibles pour un seul
  reçu. La migration elle-même passe les deux ordres de concurrence avec un
  lecteur ou un rédacteur de la table des éditions.
- Deux copies de collectes réelles de trois et neuf éditions ne produisent
  aucun litige supplémentaire. Sur la seconde, après retrait local, les cinq
  dépôts publics et leurs quatre unités demeurent consultables. Les 22
  lectures HTTP des fiches, pièces et graphes répondent 200 avec les dates
  et repères attendus. La copie intégrale de V passe de 607 à 608 migrations
  puis rejoue sans changement des empreintes contrôlées, y compris les
  332 686 contributions d’annuaire.

Le conflit et la correction ont été provoqués en laboratoire. Aucun conflit
de ce type n’a été observé sur les deux lots publics contrôlés. Les durées
mesurent ces parcours locaux et ne qualifient pas la tenue en charge.

## Deux lecteurs d’un même dépôt

Le [signalement sur #307](https://github.com/armeldemarsac92/demotrack/pull/307#issuecomment-7959931108)
est reproductible. Avec deux lecteurs de la même pièce, la seconde admission
faisait disparaître le dépôt et retirait la demande au registre, quel que soit
l’ordre. Il s’agit d’un cas construit en laboratoire.

Le moteur C# sépare le reçu de collecte de l’assertion native. Pour un même
avis, il vérifie l’autorité et la référence d’origine, la clé stable, la
révision et la référence d’édition, le titulaire attesté, la pièce, la
publication, la clôture avec sa précision et le type de dépôt. Sans origine
établie ou en cas de divergence non résolue, les revendications restent
suspendues. Un autre lecteur fournit les mêmes observations typées.

Une seule copie admissible fournit l’appui. La projection déjà disponible
reste consultable pendant la livraison. À droits égaux, l’original est
prioritaire puis la clé technique départage les exemplaires équivalents.
Chaque lecteur garde son échéance et son dernier reçu. La migration
`524zo` distingue les copies dans l’historique des éditions et dans le
journal des transitions. Elle réexamine les litiges sans réimport.

Un rectificatif attesté remplace aussi les copies identifiées de l’édition
antérieure. Une ancienne copie ne reprend donc pas la place d’une correction
retirée. Le retrait d’un lecteur garde les réservations pour les avis
antérieurs. Pour chaque avis, la comparaison porte sur la dernière
révision connue de ce lecteur. Le retrait du document et celui de
l’observation restent vérifiés avant tout usage d’une autre preuve.

### Contrôles sur bases neuve et restaurée

- En partant du binaire intégré de #307 et des deux ordres d’arrivée, les
  deux reçus étaient en litige. Les passages de 232 à 233 migrations et de
  608 à 609, suivis d’une seconde exécution, ont laissé une seule preuve
  visible, deux reçus et une demande de registre. Les empreintes des
  documents, observations, origines, lots, événements et reçus sont
  inchangées. Un lecteur tenant le verrou de résolution et un écrivain
  tenant celui des éditions ont chacun pu terminer pendant la mise à niveau.
- Chaque lecteur utilise le même contrat avec une pièce de test du JO.
  Les recherches, fiches, pièces et graphes suivent le rectificatif puis
  l’exemplaire encore autorisé. Les relectures de la recherche, de la fiche
  et du graphe passent par Redis. Après retrait du dernier exemplaire,
  les accès précédents à la fiche, à la pièce et au graphe répondent 404,
  y compris après rejeu et reconstruction. Quatre événements livrés et une
  demande retirée par base. Retirer une copie en retard sur le rectificatif
  conserve la version corrigée.
- Deux dépôts de titulaires différents restent en litige. Un tiers reste
  visible dans chaque base. Une origine inconnue interdit la convergence.
- Sur les collectes réelles de trois et neuf éditions, aucun nouveau
  litige. Les cinq preuves encore admissibles de la copie avec retrait
  s’ouvrent depuis quatre fiches. Les 22 lectures HTTP ont répondu 200.
  Ces stocks ne contiennent pas de republication concordante constatée.

## Reproduire sur une base de qualification

1. Renseigner les tableaux de configuration `AssociationAccounts:Deposits`
   et `BodaccAccounts:Deposits` avec les identifiants initiaux. Pour la
   collecte planifiée, activer les sources correspondantes dans `Sync:Sources`.
2. Lancer `canonical import jo-associations` et
   `canonical import bodacc-comptes`. Laisser le worker traiter les événements,
   puis vérifier les demandes du registre et leurs pièces. Comparer les liens
   de `/api/canonical/entities/{id}/identity`, la fiche d’unité légale et
   les réponses de `/api/canonical/sources/{sourceReference}` et
   `/api/sources/{source}:{sha256}`.
3. Réduire les sélections et rejouer les imports. Reconstruire chacune par
   `canonical rebuild <source>`. Sur une copie jetable, transmettre la clé
   de la pièce à `canonical withdraw <source> document` par l’entrée standard
   et vérifier les deux accès aux preuves avant et après chaque retrait.
