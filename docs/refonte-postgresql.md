# Refonte canonique sur PostgreSQL

La branche de refonte part de la révision `e5048ee` de `main`. PostgreSQL conserve les observations, les connaissances, les événements et les lectures publiques. Le compose principal lance PostgreSQL, RabbitMQ, l’API, le worker et le frontend Next.js. Les fiches, recherches, exports, références de preuve et explorations utilisent l’API PostgreSQL.

## Décisions

- Dapper exécute les requêtes SQL. Npgsql assure les connexions, les transactions et le chargement binaire en table temporaire. Cette combinaison permet de contrôler les plans et de traiter chaque photographie par opérations ensemblistes. Les migrations SQL embarquées sont ordonnées, verrouillées et vérifiées par empreinte.
- Les parseurs propres aux sources alimentent des contrats communs. Une photographie validée reçoit une révision et un document vérifiable. Les observations typées conservent les valeurs originales, les identifiants de source, le passage, les références et la date d’observation. Une affectation du référentiel DILA peut être observée comme actuelle à la date de l’édition. Ses dates de début et de fin sont inconnues.
- Les mandats du Sénat conservent les dates exactes fournies dans l’export. L’adaptateur conserve un statut temporel indéterminé lorsque seule l’absence d’une date de fin est documentée. La date d’élection et le code de validité brut restent à intégrer.
- L’identité initiale repose sur une clé explicite de la source, du type et de la référence. Pour une affectation DILA dépourvue d’identifiant de personne, la clé technique de l’affectation reste limitée à cette occurrence. La normalisation des noms sert à la recherche. Le rapprochement multisource demandera des candidats indexés puis une preuve indépendante et un contrôle de cohérence de l’identité entière. [Synthèse des méthodes de résolution](https://pmc.ncbi.nlm.nih.gov/articles/PMC11636688/)
- Le journal métier et l’outbox sont écrits avec la révision d’ingestion. Le relais loue les messages dans PostgreSQL, publie sur RabbitMQ et enregistre la confirmation. Le projecteur enregistre son reçu avec la révision visible. Le système combine une livraison au moins une fois avec des écritures idempotentes. Cette séparation suit le fonctionnement de l’outbox PizzaBrain, avec un jeton de bail par demande de publication.
- Les tables de consultation maintiennent la dernière révision projetée et indexent les deux extrémités des fonctions et relations. Les identifiants et observations canoniques restent distincts des projections. La première version remplace la photographie publique de la source dans une transaction. Une photographie modifiée le même jour exige un horodatage fournisseur strictement supérieur avant activation.
- Les lectures interrogent les données projetées avec les restrictions de diffusion appliquées par PostgreSQL. Un retrait par document ou observation prend effet dès sa transaction. La reprise des portées historiques exige un inventaire de l’instance qui fait autorité et des tests de correspondance des alias, des listes restrictives et des marqueurs de purge.

## Exécution locale

Définir `POSTGRES_PASSWORD` et `RABBITMQ_PASSWORD` dans un fichier d’environnement local protégé. Le compose principal lance l’API de lecture sur `127.0.0.1:5080` et Next.js sur `127.0.0.1:3000`. La variable `DEMOTRACK_CANONICAL_PUBLISH_READS=false` permet de désactiver les routes de lecture pour une qualification limitée aux imports.

```sh
rtk docker compose up -d --build
rtk docker compose run --rm backend import dila
rtk docker compose run --rm backend import senat
rtk docker compose run --rm backend import assemblee
rtk docker compose run --rm backend import assemblee-archives
rtk docker compose run --rm backend import assemblee-votes
rtk docker compose run --rm backend import senat-votes
rtk docker compose run --rm backend import hatvp
rtk docker compose run --rm backend import lobbying
rtk docker compose run --rm backend import decp 2025-01
rtk docker compose run --rm backend import decp 2026-12
rtk docker compose run --rm backend import jorf stock
rtk docker compose run --rm backend import jorf JORF_20261205-212714.tar.gz
rtk curl -fsS http://127.0.0.1:5080/health
rtk curl -fsS 'http://127.0.0.1:5080/api/canonical/entities?kind=organization&limit=5'
```

`canonical rebuild dila` (ou `senat`) restaure la projection de la dernière photographie acceptée à partir du journal PostgreSQL. L’opération peut être lancée pendant un arrêt de RabbitMQ. `canonical withdraw dila observation` ou `canonical withdraw dila document` lit la clé exacte en entrée standard. Avec Compose, utiliser `rtk proxy docker compose` et `run -T` pour transmettre une entrée redirigée. L’API fournit `observationKey`, `documentKey` et l’empreinte du document. Pour une affectation DILA, le retrait de la ligne d’origine couvre aussi l’observation nominative issue de cette ligne.

## Qualification initiale du 7 décembre 2026

Les deux éditions officielles ont traversé une base PostgreSQL 18.7 vierge et RabbitMQ 4.4.1.
Un démarrage séparé avec le fichier Compose a également appliqué les trois migrations, répondu à `/health` et publié l’import DILA jusqu’au reçu de projection dans PostgreSQL.

| Source | Observations persistées | Personnes | Organisations | Fonctions | Relations directes |
|---|---:|---:|---:|---:|---:|
| DILA | 37 989 | 11 086 | 7 911 | 11 086 | 7 906 |
| Sénat | 29 091 | 2 015 | 766 | 26 310 | 0 |

Chaque source a produit un événement publié et un reçu de projection. Le délai entre l’écriture dans le journal et le reçu a été de 10,1 s pour DILA et 8,9 s pour le Sénat lors des deux imports lancés en parallèle. Le réimport de chaque édition est resté à la révision 1. L’API a servi la pagination, les fiches, les fonctions et leurs preuves ainsi que les relations dans les deux sens.

Après l’arrêt de RabbitMQ, le retrait d’une affectation DILA a masqué la fonction et la fiche nominative correspondante. Une reconstruction hors ligne a conservé le masquage et le nombre de reçus broker. Un second essai a chargé ce retrait avant de réimporter DILA sur une base vierge. Le lot contenait 37 987 observations, avec un événement en attente de publication et aucun reçu broker. Au retour de RabbitMQ, le worker a publié l’événement et enregistré le reçu. Le retrait est resté effectif.

Un essai court sur la boucle locale, après échauffement, a utilisé 10 clients concurrents et 200 requêtes sur les deux éditions, soit 783 requêtes/s et aucune erreur HTTP. Le poste disposait de 16 processeurs logiques et d’environ 31 Gio de mémoire. Les temps comprennent le client HTTP local.

| Lecture | p50 | p95 | p99 |
|---|---:|---:|---:|
| Annuaire des organisations | 3,3 ms | 20,8 ms | 24,6 ms |
| Fiche personne | 4,5 ms | 8,8 ms | 25,0 ms |
| Fonctions d’une organisation | 17,5 ms | 34,6 ms | 76,4 ms |
| Relations d’une organisation | 18,5 ms | 25,0 ms | 44,2 ms |

La qualification finale reste à réaliser sur un corpus réunissant les sources économiques et les parcours de consultation complets, avec des charges mixtes de lecture et d’écriture.

## Qualification de la résolution DILA–JORF

L’import `canonical import jorf stock:2025` a lu le stock officiel du 8 novembre 2026 avec une fenêtre de publication du 1ᵉʳ janvier au 31 décembre 2025. PostgreSQL a reçu 7 390 observations JORF, dont 3 695 décisions nominatives, en complément des 37 989 observations de l’annuaire DILA. Le worker RabbitMQ a projeté les deux sources. Le rejeu sur les observations officielles a publié **18 liens d’identité corroborés** avec la version 2 de la règle documentaire. [Catalogue officiel des archives JORF](https://echanges.dila.gouv.fr/OPENDATA/JORF/)

Les rapprochements sont évalués à l’écriture. Une affectation doit citer un texte ou un article officiel, qui doit nommer la même personne pour la même fonction et le même organisme. La date d’effet doit qualifier explicitement la nomination et être compatible avec la date d’observation. La règle actuelle laisse les nominations conditionnelles ou à durée déterminée hors de la résolution automatique. Les correspondances multiples restent ambiguës. Une cessation applicable empêche la publication du lien. Le journal de résolution conserve les changements d’état, les identifiants des preuves et, le cas échéant, la décision contradictoire.

Les routes `/api/canonical/entities/{id}/identity` et `/api/canonical/entities/{id}/decisions` servent les liens et décisions projetés. Pour la nomination de Laurent Touvet, les deux identifiants sources renvoient à la même ancre. L’API fournit le passage de l’annuaire et l’article 1 du décret, signé le 26 novembre, publié le 27 novembre et prenant effet le 8 décembre 2025. [Décret officiel](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000052858839)

Des copies isolées de la base ont servi à vérifier l’ambiguïté après l’ajout d’un homonyme, la présence de la preuve contradictoire dans le journal, le rejet d’un article associé au mauvais texte et les retraits indépendants d’un article et d’un texte. Le lot reconstruit a conservé les retraits. Le staging a masqué une clause corrigée et son observation nominative après retrait de l’article. Un retrait répété n’a créé aucune transition supplémentaire. Les 19 tests de la règle documentaire sont exécutables avec `rtk dotnet test tests/Demotrack.Tests/Demotrack.Tests.csproj`.

La recherche publique renvoie une seule fois l’ancre d’un lien confirmé. Les deux identifiants ouvrent la même fiche et les mêmes fonctions, dont les preuves d’origine restent accessibles. Un essai local après échauffement a servi 90 requêtes depuis 10 clients, à 165,2 requêtes/s, avec zéro erreur. Les latences p95 des liens depuis l’ancre et depuis l’alias étaient de 84,2 et 89,1 ms. Les décisions depuis l’ancre étaient à 65,9 ms. Ces mesures portent sur les deux lots officiels décrits ci-dessus.

L’import canonique `jorf stock` retient l’historique à partir de 1990. La qualification de bout en bout porte sur la fenêtre 2025. L’élargissement depuis le même stock et le rejet d’une édition plus étroite ou vide ont été vérifiés avec PostgreSQL. Pour réindexer les citations d’un lot DILA déjà collecté, exécuter `canonical rebuild dila`. Les retraits dont la portée est un texte ou un article officiel utilisent `canonical withdraw jorf document` et l’identifiant `JORFTEXT` ou `JORFARTI` en entrée standard.

## Qualification des déclarations et des éditions quotidiennes

| Source | Observations persistées | Faits consultables |
|---|---:|---|
| Déclarations HATVP | 132 392 | 6 180 déclarations et 69 918 fonctions déclarées, dont 17 112 sans organisme documenté |
| Répertoire des représentants d’intérêts | 42 005 | 7 163 fonctions dirigeantes et 11 775 fonctions de représentation auprès de 4 129 organismes |
| JORF, stock 2025–2026 et quatre éditions quotidiennes | 12 728 | 6 364 décisions nominatives, dont six issues des éditions des 4 et 5 décembre |

La consultation des déclarations sépare le dépôt, dont l’export donne l’heure à la seconde, de la date d’observation. Les fonctions conservent les dates partielles et signalent les contradictions de période. Les 8 périodes contradictoires observées dans cet import restent identifiables. [Export et structure des déclarations HATVP](https://www.hatvp.fr/open-data/)

Sur la base de qualification, les retraits ont masqué immédiatement la déclaration et ses fonctions, la fiche d’un organisme dont l’unique preuve avait été retirée et une occurrence nominative du registre. Le retrait d’un mandat électif a conservé un autre mandat du même dépôt. Les mêmes vérifications sont passées après reconstruction.

Le registre distingue les dirigeants des personnes déclarées comme chargées des activités de représentation d’intérêts. Chaque fonction indique son passage dans le JSON. Les dates de validité restent indéterminées et les actions collectives ne sont pas attribuées aux personnes. Après réimport, le contrôle agrégé des 18 938 intitulés publiés a trouvé zéro adresse électronique ou numéro de téléphone correspondant aux formats détectés dans l’export. [Registre et documentation HATVP](https://www.hatvp.fr/open-data-repertoire/)

Le quotidien JORF remplace les faits d’un article ayant un contenu, une structure et des métadonnées concordants. Les autres articles restent consultables. L’import du 5 décembre a produit cinq décisions, et le même fichier rejoué a conservé sa révision. Deux éditions du 6 décembre ont ensuite été importées dans l’ordre inverse de leur horodatage. L’édition du 4 décembre, arrivée ensuite, a ajouté une décision et enregistré le jour de publication de chacun de ses 947 articles vérifiés. La reconstruction a conservé les 6 364 décisions, les identités associées et les cinq reçus RabbitMQ. [Catalogue officiel des archives JORF](https://echanges.dila.gouv.fr/OPENDATA/JORF/)

Un scénario synthétique a exercé l’acceptation des lots et la projection sur PostgreSQL. Il a vérifié la livraison des événements dans le désordre, la conservation d’une décision de 2026 après remplacement de `stock:2025` et le retrait d’une décision quand un article corrigé ne contient plus de fait nominal. La reconstruction a respecté ces trois invariants.

L’import des déclarations a révélé le coût des jointures entre la table temporaire et les observations nouvellement insérées. Le staging réserve désormais les identifiants en amont et écrit les clés de retrait dans une instruction dédiée de la même transaction. Le réimport des 132 392 observations est passé avec les délais SQL existants. Une fiche d’organisation avait aussi révélé un parcours large de la projection. Le plan de cette requête est passé de 1 927 ms à 1,3 ms d’exécution SQL en recherchant la fiche projetée par sa clé primaire.

Après échauffement, l’API a traité 90 requêtes en 424 ms depuis 10 clients, à 212,2 requêtes/s et sans erreur. Les latences p95 étaient de 40,1 ms pour une fiche d’organisation, de 79,2 ms pour ses fonctions et de 36,7 ms pour les décisions JORF d’une personne. L’essai a utilisé le corpus officiel chargé sur une seule machine, après la fin des écritures.

## Qualification des mandats et votes parlementaires

| Export officiel | Données projetées |
|---|---:|
| Assemblée nationale, XVIIᵉ législature | 657 personnes, 400 organes, 19 396 mandats et 656 professions déclarées |
| Assemblée nationale, archives | 1 921 personnes, 5 organes de législature et 3 277 mandats |
| Assemblée nationale, scrutins | 10 362 scrutins et 1 519 969 positions nominatives |
| Sénat, scrutins DOSLEG | 5 005 scrutins et 1 731 480 positions nominatives |

Les importations `assemblee`, `assemblee-archives`, `assemblee-votes` et `senat-votes` utilisent le journal et l’outbox communs. Chaque édition de scrutins donne lieu à un événement. Les 3 251 449 votes ou positions publiés sont associés à leurs scrutins et à un identifiant parlementaire attesté par les référentiels importés. Les 9 732 lignes DOSLEG sans scrutin correspondant figurent dans les rejets du lot. [Votes de l’Assemblée nationale](https://data.assemblee-nationale.fr/travaux-parlementaires/votes) · [Notice DOSLEG du Sénat](https://data.senat.fr/aide/travaux-legislatifs-base-dosleg/)

Les lectures paginées exposent les scrutins, le détail d’un scrutin, ses positions nominatives et les votes d’une personne. Pour continuer une page, transmettre `next` en tant que `after` et conserver la valeur `edition` renvoyée. Un changement d’édition renvoie `409` et le client peut reprendre à la première page. Les positions gardent la qualification de la source, la délégation lorsqu’elle est fournie et leur locateur dans l’archive. Les scrutins sans dépouillement nominatif restent accessibles avec une page de votes vide. Le champ `resultBasis` indique si le résultat est repris de l’export de l’Assemblée ou calculé à partir du décompte publié dans DOSLEG.

La projection a corroboré 448 identités entre les référentiels courant et historique de l’Assemblée par égalité de l’identifiant parlementaire attesté. La fiche de l’identité d’archive rejoint la même ancre que les votes et affiche les deux pièces justificatives. Les professions déclarées sont consultables avec leur preuve et sans employeur déduit du libellé. Les collaborateurs nommés dans AMO20 restent à projeter comme occurrences de mandat, puisque les lignes du fournisseur ne donnent pas d’identifiant individuel.

Sur la base de qualification PostgreSQL 18, le premier lot de votes a mis 82,0 s entre la création du lot et son journal pour l’Assemblée, et 80,9 s pour le Sénat. Les reçus RabbitMQ ont suivi en 1,6 s et 0,7 s. Ces durées proviennent d’imports exécutés en parallèle sur une machine. Les deux directions de lecture et les pages consécutives ont été vérifiées par HTTP sur les deux archives. Les deux réimports officiels sont restés à leur révision initiale.

Un scénario PostgreSQL a confirmé qu’un retrait prend effet pendant le chargement binaire. L’acceptation d’une édition corrigée ferme l’ancienne lecture jusqu’à la projection, puis le rejeu hors ordre conserve la version la plus récente. Une republication officielle de l’archive A après B est acceptée avec la date de cette nouvelle édition. Le retrait par `archive:assemblee-votes` ou `archive:senat-votes` couvre les éditions suivantes de l’export et reste effectif après reconstruction.

ApacheBench a demandé des pages de 25 positions sur un scrutin de l’Assemblée, avec 10, 100 puis 500 clients. Le premier essai a reproduit le refus PostgreSQL `53300` à 100 et 500 clients. Les pools séparés sont désormais plafonnés à 32 connexions pour l’API et à 8 pour le worker par défaut. La préparation des requêtes répétées réduit leur coût de planification. Sur une page de six votes depuis une identité d’archive, l’accès indexé aux preuves du rapprochement a ramené le temps d’exécution SQL de 2 523 à 15,7 ms.

| Clients | Requêtes | p95 hors import | p95 pendant l’import HATVP du registre |
|---|---:|---:|---:|
| 10 | 300 | 37 ms | 55 ms |
| 100 | 1 000 | 198 ms | 348 ms |
| 500 | 3 000 | 1 104 ms | 826 ms |

Les six essais ont terminé sans erreur. La transaction du registre était ouverte pendant les trois essais avec import et a accepté 42 005 observations. Le poste disposait d’environ 3,1 Gio de mémoire disponible sur 30 Gio et de zéro swap au relevé de fin d’essai. Ces mesures concernent une page de votes sur une machine. Les nouvelles éditions de scrutins sont encore stockées comme des photographies complètes.

## Qualification des marchés publics et de l’Annuaire

| Édition DECP | Occurrences | Marchés distincts dans l’édition | Modifications |
|---|---:|---:|---:|
| Janvier 2025 | 33 420 | 33 016 | 48 195 |
| Novembre 2026 | 108 408 | 105 596 | 64 233 |
| Décembre 2026 | 31 505 | 30 214 | 17 448 |

Les trois éditions représentent 139 990 marchés et 173 331 versions distinctes sur la base de qualification. L’import conserve le couple acheteur–identifiant de marché, les versions, les titulaires et les modifications avec leurs localisateurs. Les deux dates restent accessibles quand elles se contredisent, comme dans 6 262 occurrences de marché et 262 modifications. Les 183 occurrences dont le SIRET acheteur échoue à la validation restent repérables sans servir de rapprochement juridique. Le chargement de novembre a enregistré 108 408 entrées et zéro entrée écartée pour clé de marché inexploitable. Le plafond de collecte des fichiers annuels est de 1 Gio. Le catalogue a été vérifié pour ces fichiers et la qualification de bout en bout porte sur les trois mois du tableau. [Catalogue officiel DECP](https://www.data.gouv.fr/datasets/donnees-essentielles-de-la-commande-publique-fichiers-consolides)

`/api/canonical/contracts` accepte un filtre exact par SIREN ou SIRET et par rôle. Les routes de détail paginent les versions, les preuves, les modifications et les parties. Depuis une fiche d’organisation, un établissement reste au périmètre de son SIRET et une unité légale au périmètre de son SIREN. Le SIRET de siège que renvoie l’Annuaire reste une information de registre. Pour vérifier une unité depuis une preuve DECP, DILA ou du répertoire des représentants d’intérêts, utiliser `canonical import entreprises <SIREN>`. La recherche de Groupama Asset Management renvoie quatre marchés comme titulaire par le SIREN 389522152. La DINUM a été vérifiée auprès de l’Annuaire à partir de la preuve DILA. [API Recherche d’entreprises](https://recherche-entreprises.api.gouv.fr/docs/)

Chaque période DECP publie indépendamment sa dernière édition validée. Sur PostgreSQL, un rejeu hors ordre a conservé les deux périodes du scénario. Une édition de même volume qui omettait des marchés déjà validés a été refusée. L’acceptation d’une correction a masqué l’édition précédente du seul mois concerné et le réimport officiel de décembre a conservé sa révision. Les clés des occurrences incluent la période et le localisateur. Une partie, une modification ou une archive peuvent être retirées indépendamment. La reconstruction conserve ces retraits.

Un contrôle de registre qui restreint la diffusion masque immédiatement la fiche et les rattachements dont la preuve devient indisponible. Un résultat vide conserve la dernière observation attestée. Une seconde confirmation identique avance l’horodatage de vérification. La réponse publique plus ancienne du scénario a été écartée.

Le chargement des lots a duré 23,9 s pour janvier, 92,2 s pour novembre et 19,6 s pour décembre entre la création en base et le journal. Les reçus RabbitMQ ont suivi en 0,26 s, 0,56 s et 0,62 s. Pendant le chargement de novembre, ApacheBench a envoyé 300, 1 000 puis 3 000 requêtes sur la recherche des marchés de Groupama Asset Management. Les latences p95 étaient de 159 ms, 572 ms et 609 ms à 10, 100 et 500 clients, sans erreur. La transaction était encore ouverte après l’essai. Pour la fiche de registre du même titulaire, l’exécution SQL est passée de 2 252 à 27,8 ms après avoir borné la vérification à l’observation exacte.

La projection DILA a repris depuis le journal après un dépassement du délai de la requête de résolution nominale sur le corpus mixte. L’accès aux preuves utilise désormais leurs identifiants indexés. Un scénario PostgreSQL a confirmé la résolution DILA–JORF et sa révocation après retrait du document.

## Mandats sociaux et demandes de preuve

La projection d’une déclaration HATVP éligible programme un contrôle BODACC dans PostgreSQL. La recherche part des prénom, nom, dénomination et titre déclarés, avec la fenêtre certaine déduite des dates et du dépôt. Le vérificateur exige deux avis concordants à des dates distinctes et contrôle les rectificatifs et annulations. La corroboration porte sur le mandat social. Les dates, le statut et les références d’origine de la déclaration restent accessibles.

Les routes `/api/canonical/entities/{id}/bodacc-mandates` et `/api/canonical/positions/{evidenceId}/bodacc-mandate` renvoient le SIREN, le localisateur de la déclaration et les références des deux avis. La base conserve les faits professionnels minimaux utilisés pour calculer l’empreinte des preuves. La corroboration reste valable lors d’un nouvel export HATVP si le dépôt et les champs qui fondent la vérification sont identiques. Une modification de ces champs ou un retrait des preuves bloque la lecture jusqu’à l’obtention d’un nouveau dossier recevable. Un rectificatif établi invalide l’avis d’origine pour tous ses rattachements. Pour un retrait local, `canonical withdraw bodacc document` accepte l’identifiant officiel de l’avis sur l’entrée standard. Un retrait portant sur l’identifiant de preuve versionné se répercute sur cet identifiant officiel.

Les preuves actives issues de DILA, du répertoire des représentants d’intérêts, des acheteurs et titulaires DECP et du BODACC peuvent programmer un contrôle du SIREN dans l’Annuaire. Les demandes sont dédupliquées par type de contrôle et clé métier. Le worker traite un contrôle à la fois, reprend les baux de deux minutes expirés et persiste les reports après une réponse HTTP 429. Les échecs transitoires ont jusqu’à six tentatives. Une confirmation est revérifiée après 30 jours et un résultat vide après 90 jours. Un incident de lecture chez un producteur déclenche un réessai. Un résultat documentaire concluant peut remplacer la dernière observation.

Le worker traite les enrichissements dès le démarrage. Sur la base de qualification déjà projetée, `canonical rebuild <source>` permet d’alimenter la file depuis les éditions actives, puis `canonical enrich <bodacc|entreprises>` de traiter une demande échue. La variable Compose `DEMOTRACK_CANONICAL_ENRICHMENT=false` suspend les appels du worker pendant une qualification et laisse la projection enregistrer les demandes.

Le contrôle de deux dépôts HATVP de présidence de SEDIBEX a retrouvé les avis des 9 juillet et 27 novembre 2014. Les deux vérifications ont ensuite déclenché une seule demande d’Annuaire pour le SIREN 303687867, servie par le worker après publication RabbitMQ. Sur le corpus mixte, le rejeu de HATVP a sélectionné 1 889 mandats éligibles et celui de DILA a programmé 379 vérifications juridiques. L’accès aux fournisseurs a été limité aux cas de qualification. [Dépôt HATVP](https://www.hatvp.fr/livraison/dossiers/bellanger-bertrand-di19088-departement-76.xml) · [Avis BODACC du 9 juillet](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B201401303185) · [Avis BODACC du 27 novembre](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B201402281074) · [API BODACC](https://www.bodacc.fr/pages/donnees-ouvertes-et-api/)

Sur des éditions HATVP de test, deux positions identiques ont conservé leurs avis BODACC après changement des identifiants d’observation. La correction d’un prénom a masqué la seule position concernée et programmé son réexamen. Sur la base isolée, le retrait de l’empreinte d’un avis a enregistré l’identifiant stable du document, puis les routes du mandat et de l’unité légale ont répondu 404, y compris après reconstruction. Le scénario de reprise a couvert la reprise d’un bail expiré et le respect d’un report fournisseur enregistré en base. Le rejeu des périodes DECP a programmé 50 783 demandes juridiques supplémentaires, dont celle de Groupama Asset Management attestée comme titulaire.

Sur le corpus mixte et avec un processus API fraîchement démarré, ApacheBench a lu 100 fois le mandat SEDIBEX avec 10 clients concurrents, hors import. Les latences p50, p95 et p99 étaient de 67, 126 et 478 ms, avec 96,6 requêtes/s et aucune erreur. Le poste disposait d’environ 3,7 Gio de mémoire disponible sur 30 Gio et de zéro swap pendant la qualification.

## Amendements parlementaires

`canonical import assemblee-amendments [année]` importe les amendements de la XVIIᵉ législature à partir de 2024. `canonical import senat-amendments [année]` couvre les années de dépôt AMELI à partir de 2001. L’année courante est utilisée par défaut. Chaque année est publiée après validation complète de son archive et projection RabbitMQ. Les observations conservent le numéro, la référence du texte, la date de dépôt, le sort publié, l’identifiant du fournisseur et le passage source. Les signatures nominatives conservent les rôles d’auteur et de cosignataire. Un dépôt collectif reste un dépôt collectif.

Au Sénat, la clé associe le texte et le numéro d’amendement. Le premier dépôt daté détermine l’année et la dernière rectification fournit le sort et les signatures. Les deux lignes sont citées quand elles documentent des dates différentes. À l’Assemblée, l’UID reste stable quand la date est corrigée. La date de mise à jour de l’archive détermine quelle édition fait autorité lorsque cette correction déplace un amendement d’une année à l’autre.

Les routes `/api/canonical/amendments`, `/api/canonical/amendments/{source}/{id}`, `/api/canonical/amendments/{source}/{id}/authors` et `/api/canonical/entities/{id}/amendments` accèdent aux preuves publiables. Les listes acceptent des filtres par chambre, année et texte. Les rattachements nominatifs utilisent l’identifiant parlementaire attesté par les référentiels d’acteurs. [Archive de l’Assemblée nationale](https://data.assemblee-nationale.fr/travaux-parlementaires/amendements/tous-les-amendements) · [Base AMELI du Sénat](https://data.senat.fr/ameli/)

| Édition qualifiée | Amendements | Signatures nominatives | Import complet |
|---|---:|---:|---:|
| Assemblée 2026 | 72 468 | 1 901 955 | 171 s |
| Sénat 2025 | 15 492 | 151 244 | 47 s |
| Sénat 2026 | 19 420 | 175 398 | 53 s |

RabbitMQ a livré les trois éditions. Les 71 lignes de 2026 rangées dans `json/incorrect_data/` par l’Assemblée conservent leur chemin d’archive et leur référence de texte. Le Sénat publie 19 personnes nommées pour COM-28 et une mention collective. L’API renvoie les 19 signatures et leurs rangs, le dépôt du 24 janvier et les deux localisateurs AMELI qui documentent le dépôt et la rectification. [Documentation des liens JSON de l’Assemblée](https://data.assemblee-nationale.fr/foire-aux-questions) · [COM-28 au Sénat](https://www.senat.fr/amendements/commissions/2024-2025/260/Amdt_COM-28.html)

Le déplacement simulé d’un amendement vers une autre année a masqué l’ancienne ligne dès l’acceptation. Le rejeu d’une édition plus ancienne est resté sans effet avant et après la disparition de l’amendement dans son année corrigée. Un scénario de retrait de l’acteur a masqué sa signature et conservé l’amendement. Sur une base vierge, le retrait de l’ancien identifiant AMELI du COM-28 avant le premier import a masqué la rectification et ses signatures après reconstruction. Le contrôle des anciens identifiants utilise une recherche par clé indexée après qu’un premier plan de jointure a dépassé le délai. L’exécution de ce contrôle sur 30 984 alias de test a duré 137 ms.

Sur l’API déjà démarrée et hors import, ApacheBench a lu les signatures de COM-28 100 fois à 10 clients concurrents. Les latences p50, p95 et p99 étaient de 31, 82 et 114 ms, avec 295 requêtes/s et aucune erreur.

## Collaborations parlementaires

L’import AMO20 rattache chaque collaboration à l’identifiant du député, à son mandat et à sa chambre dans la même édition. L’API présente le député comme employeur documenté et garde la chambre comme organisation d’exercice. Elle affiche les dates fournies. Une mention nominative reçoit une identité provisoire propre à son édition et à son localisateur. Un homonyme dans une autre édition garde sa propre fiche. Les collaborations publiables apparaissent sous `/api/canonical/entities/{id}/collaborations`. [AMO20](https://data.assemblee-nationale.fr/static/openData/repository/17/amo/deputes_senateurs_ministres_legislature/AMO20_dep_sen_min_tous_mandats_et_organes.json.zip) · [Licence de l’Assemblée nationale](https://data.assemblee-nationale.fr/licence-ouverte-open-licence)

L’archive officielle qualifiée contient 2 100 mentions. La projection initiale a publié 2 098 collaborations pour 572 députés. Après le retrait d’une ligne dans la base de qualification et la nouvelle projection, 2 097 collaborations restaient visibles. Le contrôle a utilisé l’identifiant documentaire historique, vérifié l’absence de la fiche provisoire visée et conservé les trois autres mentions du député. Le retrait a aussi été enregistré avant le premier import sur une base isolée. La base a conservé la clé stable de retrait, écarté la mention et publié 2 099 autres collaborations après reconstruction. Un scénario sur deux éditions a vérifié que les retraits successifs limitent la publication aux mentions autorisées dans les deux photographies.

`canonical import senat-agas` qualifie les observations AGAS pour l’usage interne. Le contrôle compare les deux listes PDF puis relie chaque nom de sénateur à un matricule unique et à un mandat étayé par l’archive SQL active. Pour l’édition du 6 décembre 2026, 738 lignes sur 915 ont été rattachées. Les 177 autres restent comptées dans le bilan. Les retraits AGAS et le remplacement d’une édition effacent les libellés visés en conservant les références d’audit. Dans le scénario de retrait, le libellé effacé est resté absent et 737 lignes restaient accessibles en interne après reconstruction. La licence du référentiel SQL ne précise pas les conditions de réutilisation des PDF AGAS. [Liste par sénateur](https://www.senat.fr/pubagas/liste_senateurs_collaborateurs.pdf) · [Liste alphabétique](https://www.senat.fr/pubagas/liste_collaborateurs_senateurs2.pdf) · [Licence du portail de données du Sénat](https://data.senat.fr/licence/)

Sur l’API fraîchement démarrée et hors import, ApacheBench a lu 100 fois les collaborations d’un député avec 10 clients concurrents. Le p95 est passé de 340 à 145 ms après resserrement de la requête sur les preuves parlementaires de l’employeur, avec 77 requêtes/s et aucune erreur sur le dernier essai. Pour le comptage interne AGAS, l’exécution SQL est passée de plus de 5 s à 51 ms après vérification de chaque preuve par son identifiant indexé.

## Graphe documentaire

La projection PostgreSQL prépare des arêtes orientées à partir des fonctions et des rattachements d’organisations. Chaque arête conserve son identifiant au rejeu tant que le fait garde la même clé documentaire. Un correctif HATVP qui modifie les dates peut créer une nouvelle clé de position. La continuité de ces clés reste à établir avec des preuves de correction ou de succession. Les deux extrémités sont indexées, y compris pour un type de relation donné. Le rejeu actualise les arêtes de la source dans la même transaction que sa projection. La lecture exige la dernière photographie acceptée, la preuve exacte du fait et celles de ses extrémités. Un lien `EMPLOYED_BY` entre deux personnes s’appuie sur la collaboration officielle et le mandat vérifié de l’employeur. Les déclarations conservent leur nature déclarative dans la preuve. Les chemins regroupent des liens documentés et ne démontrent ni influence ni conflit d’intérêts.

Sous `/api/canonical/graph`, `/{id}/neighbors` pagine les relations directes. `/{id}/expand` développe le voisinage par niveaux. `/path` cherche le plus court chemin dans les limites demandées et `/common` fournit les voisins communs avec les preuves de chaque côté. Les filtres portent sur la direction, le type de relation, le type de voisin et la période. Une période effective recoupe le filtre selon sa précision. À défaut de période effective, la date d’observation permet le filtrage. Les contradictions de dates sont signalées et écartées des résultats filtrés par date. Une traversée accepte jusqu’à quatre niveaux, 256 nœuds et 1 000 arêtes. Les réponses indiquent quand une limite empêche de poursuivre. L’API applique un délai global de deux secondes.

L’explorateur Next.js affiche les preuves et les pages de voisinage d’une fiche identifiée par son UUID PostgreSQL. Il ouvre les fiches sourcées de chaque voisin. En local, l’API unique vaut `http://localhost:5080` par défaut. Compose règle son URL avec `DEMOTRACK_API_URL`. Le frontend accepte aussi `DEMOTRACK_CANONICAL_API_URL` pour les configurations de qualification existantes.

Les migrations du graphe ont préparé 141 805 arêtes de six sources sur le corpus mixte. L’accès direct aux preuves d’une collaboration a réduit l’exécution du contrôle de cinq liens de 2 953 à 166 ms dans PostgreSQL. Pour la page bidirectionnelle correspondante, séparer les recherches d’identité a réduit la planification de la requête principale de 723 à 8 ms. La première exécution en connexion neuve a encore pris 913 ms, compilation des requêtes internes comprise.

Les 35 migrations passent sur une base vierge. Le rejeu DILA a conservé les identifiants et les références d’observation des 18 992 arêtes en 16,1 s. Un retrait ciblé a masqué une preuve de collaboration sans attendre la reprojection. Une révision DILA avancée dans une transaction de qualification a masqué la preuve de l’ancienne photographie pendant le retard de projection. Les tests HTTP ont suivi un chemin entre deux collaborateurs via leur employeur, vérifié l’ancrage d’une identité d’archive, et ouvert dans Next.js deux pages de la fiche et du graphe d’une organisation du Sénat avec passage à la fiche voisine.

ApacheBench a mesuré un voisinage d’employeur, une expansion de deux niveaux et un chemin entre deux collaborateurs via leur employeur, hors import. Les colonnes indiquent le p95 en millisecondes et le nombre de réponses HTTP hors 2xx. Les essais à 10 clients comportent 100 lectures par route. Les essais à 100 et 500 en comportent 1 000. Le poste disposait d’environ 2,7 Gio de mémoire disponible sur 30 Gio et de zéro swap.

| Clients | Voisins | Expansion | Chemin |
|---|---:|---:|---:|
| 10, première série | 1 175 ms / 0 | 108 ms / 0 | 110 ms / 0 |
| 100 | 2 024 ms / 54 | 823 ms / 0 | 1 233 ms / 1 |
| 500 | 2 105 ms / 554 | 2 117 ms / 692 | 2 077 ms / 587 |
| 10, connexions chaudes | 69 ms / 0 | 91 ms / 0 | 94 ms / 0 |

À 500 clients le délai de deux secondes domine les trois résultats. La prochaine mesure doit isoler le coût de compilation par connexion, l’attente dans le pool et les vérifications de preuve SQL. Le parcours pourra alors regrouper les recherches d’une même frontière, en conservant les preuves et les limites actuelles.

## Participations financières directes déclarées

Le format `declarations.xml:v4` relie chaque ligne publique de participation directe à la personne et à la version exacte du dépôt. Sur l’export officiel du 7 décembre, le réimport a accepté 137 401 observations, dont 5 009 lignes de participation. Le XML contient 7 267 lignes brutes dans cette rubrique. Sont écartées les rubriques sans participation et les lignes sans société publique exploitable. Les lignes publiées plusieurs fois conservent leurs propres références.

La fiche propose un aperçu et une liste paginée. Chaque ligne donne accès au passage XML de la déclaration. Les pourcentages et nombres de parts sont restitués avec leur précision. L’export qualifié ne porte aucune valorisation dont la devise soit explicite. Le rapprochement avec les unités légales et les dates de détention requièrent des preuves supplémentaires. [Structure officielle de l’export](https://www.hatvp.fr/wordpress/wp-content/uploads/2017/07/opendata-structure.xlsx) · [Conditions de publication HATVP](https://www.hatvp.fr/espacedeclarant/responsable-public/la-declaration-dinterets/)

Le réimport a conservé l’empreinte du fichier officiel et publié une nouvelle révision du fait du changement de format. Le worker RabbitMQ a projeté les 5 009 lignes et enregistré 1 889 demandes de vérification BODACC. Le lot complet a été traité sur une copie locale avec un délai de commande de 120 secondes et le JIT PostgreSQL désactivé sur les connexions de qualification. L’API et Next.js ont affiché deux pages successives et le passage source de la participation consultée. Le retrait de la ligne a masqué sa preuve sur l’API et dans Next.js tout en conservant une autre participation du dépôt. Le retrait du dépôt a masqué toutes les participations concernées. La reconstruction avec RabbitMQ arrêté et le rejeu du fichier officiel ont conservé les retraits. Les 86 migrations ont été vérifiées sur PostgreSQL 18 à partir d’une base vierge.

## Recherche publique et registre HATVP

La page `/recherche` interroge PostgreSQL pour rechercher un nom, des parcours professionnels, les sujets et clients déclarés dans le registre du lobbying et des organisations liées à des marchés publics. Un résultat ouvre une fiche identifiée par son UUID canonique. Les exports CSV et JSON reprennent les mêmes critères, les documents et localisateurs des faits retenus, ainsi que le curseur pour poursuivre la lecture.

Le registre permet d’ouvrir les activités, les exercices et les clients déclarés sur la fiche d’une organisation. Une activité relève d’un exercice. Un client est mentionné au niveau de l’organisation déclarant, avec son identifiant déclaré et l’indication d’un ancien client quand l’export la fournit. La recherche d’un domaine restitue le sujet et la liste des domaines déclarés. Les dates de publication des activités sont conservées à part. La fiche affiche les tranches de dépenses par exercice et les catégories déclarées d’actions, de décisions et de responsables publics par activité, avec le localisateur de chaque groupe d’actions. Ces groupes sont déclarés par l’organisation. [Répertoire et documentation HATVP](https://www.hatvp.fr/open-data-repertoire/)

L’export officiel du 7 décembre 2026 a fourni 4 129 organisations, 24 630 exercices, 113 608 activités et 22 848 mentions de clients dans la base locale isolée. L’import et sa publication ont suivi le chemin normal PostgreSQL et RabbitMQ. Les contrôles ont vérifié la recherche d’un sujet et d’un client, les preuves, la pagination des trois listes et le retrait immédiat d’une activité. Un essai interrompu sur le corpus mixte a laissé l’édition précédente active.

Le retraitement du fichier officiel a produit 113 618 groupes d’actions et 16 529 tranches de dépenses en euros. L’essai a comparé un groupe de plusieurs actions au JSON officiel, ouvert les deux onglets dans Next.js et vérifié que le retrait d’un exercice masque aussi ses activités et actions. La reconstruction du registre complet a nécessité un délai de commande de 120 secondes dans la base de qualification après un dépassement du délai par défaut.

L’essai Next.js a enchaîné une recherche par nom de client, l’ouverture d’une organisation du résultat, l’affichage de ses clients déclarés et le téléchargement du CSV. Le corpus mixte a aussi confirmé la recherche par nom, la résolution d’un ancien identifiant d’organisation, les deux formats d’export et un parcours du Sénat avec deux fonctions documentées. Un SIREN attesté a permis de retrouver une organisation, son rôle dans un marché DECP, le document correspondant et sa fiche. Les 44 migrations ont été appliquées dans une base de qualification initialement vierge.

Un résultat de parcours montre deux fonctions documentées. Les transitions exigent une fin connue et un début ultérieur qui restent dans cet ordre même quand les dates sont partielles. Un secteur privé dérivé des avis BODACC rend ces avis accessibles avec le rôle déclaré quand les deux pièces attestent une forme libérale ou coopérative ouvrière. Les parcours vers le lobbying exigent encore la preuve d’une date de début et d’une identité commune entre les deux activités. La recherche par nom couvre aujourd’hui les dénominations canoniques. Les sigles et noms antérieurs restent à intégrer à cette recherche.

## Rapprochement nominatif dans le registre HATVP

Le répertoire présente Najat Vallaud-Belkacem comme présidente de France terre d’asile. Le communiqué de l’association établit la même fonction à partir du 2 juillet 2022 et renvoie à une biographie qui documente son activité ministérielle antérieure. La notice des Archives nationales atteste les dates du mandat ministériel, du 26 août 2014 au 17 mai 2017. Le rapprochement exige un prénom, un nom, une fonction et un organisme concordants, ainsi qu’une pièce distincte attestant le SIREN publié dans le registre. Il conserve le statut actuel de la présidence comme indéterminé. Les actions du registre restent au niveau de l’organisation. [Répertoire des représentants d’intérêts](https://www.hatvp.fr/fiche-organisation/?organisation=784547507) · [Communiqué de France terre d’asile](https://www.france-terre-asile.org/communiques-presse/communiques-de-presse/france-terre-d-asile-renouvelle-son-conseil-d-administration-et-se-donne-une-nouvelle-presidente-najat-vallaud-belkacem) · [Archives nationales](https://rdf.archives-nationales.culture.gouv.fr/garance/entities/agent/051975/)

L’import et la reconstruction des deux sources ont produit un seul rapprochement. L’API et Next.js ont affiché six pièces et une seule occurrence de la présidence sur la chronologie. La fiche de l’association conserve la mention du registre. Les essais ont masqué le lien après retrait d’une pièce, pendant l’attente de projection d’une nouvelle édition et lorsque le même nom complet résultait d’une répartition différente du prénom et du nom.

La fiche parlementaire de Cécile Duflot réunit son mandat repris le 3 mai 2014 et terminé le 20 juin 2017, et sa prise de fonction comme directrice générale d’Oxfam France le 15 juin 2018. L’export AMO30 conserve l’élection de 2012 et la reprise de 2014 dans des champs distincts. Le connecteur utilise la date de prise de fonction pour les mandats de député lorsqu’elle est fournie. Le rapprochement vérifie les identifiants de l’élue et du mandat, ses dates, la fonction annoncée par Oxfam et le SIREN figurant dans le rapport du commissaire aux comptes. La chronologie présente une seule fonction de direction et conserve la mention HATVP de représentation sans lui attribuer de date de début. [Fiche de l’Assemblée nationale](https://www.assemblee-nationale.fr/dyn/deputes/PA588872/fonctions?archive=oui) · [Annonce d’Oxfam France](https://www.oxfamfrance.org/oxfam-qui-sommes-nous/cecile-duflot-directrice-generale-doxfam-france/) · [Rapport du commissaire aux comptes](https://www.oxfamfrance.org/app/uploads/2026/09/Rapport-de-la-Commissaire-aux-Comptes-2024-2025-Oxfam-France.pdf) · [Répertoire des représentants d’intérêts](https://www.hatvp.fr/fiche-organisation/?organisation=349889154)

La qualification a importé 25 309 observations AMO20, 5 203 observations AMO30 et 10 observations issues de huit pièces des parcours documentés. Les trois lots ont été publiés et acquittés via RabbitMQ. La projection AMO20 a repris automatiquement après un dépassement de délai. L’API et Next.js ont affiché les pièces du rapprochement. La recherche de parcours public vers privé, avec et sans nom, et les exports CSV et JSON ont retrouvé la même fiche parlementaire.

L’exclusion de la mention HATVP de représentation a laissé les deux autres liens et la fonction datée accessibles. L’exclusion entre l’identité attestée par Oxfam et l’identité parlementaire a détaché les trois liens. Les deux opérations ont été restaurées. Le retrait de l’identifiant parlementaire sous la source des votes a ensuite détaché les trois liens immédiatement. Avec RabbitMQ et le worker arrêtés, le rejeu et le réimport ont conservé le retrait. Le rapprochement de Najat Vallaud-Belkacem a retrouvé ses six pièces après publication de la nouvelle édition documentaire.

La projection du graphe associe les observations qui documentent la même fonction. Pour Cécile Duflot, la direction d’Oxfam et le mandat repris en 2014 apparaissent une fois chacun, avec deux preuves consultables par relation. La représentation HATVP conserve sa propre arête. La présidence de France terre d’asile est également affichée une seule fois. L’essai a retrouvé la même relation depuis la personne et l’organisation, avec les filtres de type et de date, la pagination à une relation par page et la recherche d’un chemin direct. Chaque pièce s’est ouverte dans sa page Sources. Après retrait de la mention HATVP de direction, la relation a conservé son identifiant et la preuve d’Oxfam. Le lien vers la preuve retirée renvoyait HTTP 404. Le retrait de l’identifiant parlementaire a détaché les fonctions d’Oxfam de la fiche parlementaire, immédiatement puis après reconstruction avec RabbitMQ arrêté.

## Collectes automatiques

Le worker PostgreSQL conserve les échéances et le résultat des collectes. Deux processus peuvent se partager les tâches. Un seul réserve une collecte et le fournisseur correspondant à la fois. Après expiration d’une réservation, un autre processus peut reprendre. La transaction qui accepte le lot vérifie que la réservation est toujours valide. Un arrêt gracieux remet la tâche à échéance et restitue sa tentative. Les erreurs transitoires reportent la tentative suivante. Pour une réponse HTTP 429, les collectes concernées attendent le délai indiqué par le fournisseur. Les nouvelles collectes attendent aussi lorsque huit révisions ou plus sont en attente de projection. Le téléchargement d’une édition échouée ne remplace pas l’édition publiée.

Le compose PostgreSQL active ce fonctionnement. Les mandats, votes et amendements des deux chambres sont vérifiés toutes les douze heures. Le référentiel DILA, le JORF, les déclarations d’intérêts et le registre du lobbying HATVP, ainsi que l’édition récente des marchés publics, sont vérifiés quotidiennement. Les archives de l’Assemblée sont vérifiées chaque semaine. Pour le JORF, `auto` vérifie le stock complet annoncé puis traite jusqu’à trois éditions quotidiennes manquantes encore proposées à chaque passage. Lorsqu’une archive est invalide, le worker enregistre l’incident et peut traiter les autres éditions. Pour les marchés publics, les mois et années historiques se demandent explicitement. Les vérifications automatiques de l’Annuaire des entreprises passent par la file d’enrichissement des SIREN.

Le worker vérifie chaque semaine les pièces des parcours professionnels documentés. `import documented-transitions` permet aussi de vérifier ces pièces et d’enregistrer le lot à la demande.

`DEMOTRACK_CANONICAL_COLLECTION=false` désactive les collectes dans le compose. `DEMOTRACK_CANONICAL_COLLECTION_PARALLELISM` fixe le nombre de tâches simultanées par processus, à une par défaut. Des tâches explicites dans `Canonical:Collection:Jobs` remplacent la liste par défaut. Chaque tâche renseigne `Source`, éventuellement `Selector`, et `IntervalSeconds` pour une collecte récurrente. Sans intervalle, une tâche s’achève après un résultat définitif.

```sh
rtk docker compose run --rm backend collection-status
```

Cette commande affiche la prochaine échéance, le dernier résultat et le dernier contrôle réussi, les révisions acceptées et publiées, le nombre de projections en attente et les vingt dernières publications en échec définitif. Après rétablissement du service, `canonical retry-outbox <event-id>` remet l’événement indiqué dans la file PostgreSQL avec le même identifiant.

Sur une base initialement vierge avec PostgreSQL et RabbitMQ, deux workers ont partagé une collecte de l’édition officielle du référentiel national de la DILA. Un seul import a été accepté et projeté. Le test a simulé une réservation expirée, une projection en attente, puis un report imposé au fournisseur. Les workers ont repris après la levée des deux blocages. La deuxième tentative a reconnu la même édition et n’a créé aucune révision supplémentaire. Deux tests HTTP contrôlés vérifient l’interprétation du délai de reprise, en secondes et en date absolue. La reprise a été vérifiée sur DILA. Plusieurs éditions successives du JORF et des autres fournisseurs restent à qualifier. [Référentiel de l’organisation administrative de l’État](https://www.data.gouv.fr/datasets/referentiel-de-lorganisation-administrative-de-letat)

Sur une seconde base de qualification, les 46 migrations ont été appliquées depuis une base vierge. Un test a expiré la réservation pendant que l’import attendait avant de valider son événement. La transaction n’a laissé aucun lot ni événement. La reprise a ensuite produit une seule révision. Un incident final simulé sur sa publication a été détecté par `collection-status`. `retry-outbox` a republié l’événement d’origine et le consommateur a écrit son reçu.

## Rubriques des fiches PostgreSQL

Les fiches personnes donnent accès à la chronologie, aux décisions officielles, aux collaborations parlementaires publiées, aux votes et aux amendements signés. Les fiches organisations donnent accès aux fonctions, aux marchés et, quand le registre le documente, à la représentation d’intérêts. La chronologie trie les fonctions par date de début connue, puis par date d’observation. Elle laisse les débuts inconnus en fin de parcours. Les actes conservent leurs dates de signature, de publication et d’effet, ainsi que les passages du document. Les marchés présentent le rôle d’acheteur ou de titulaire qui justifie le lien avec l’organisation, les versions publiées, les parties et les modifications.

Next.js a été exécuté sans accès au backend historique. Les tests ont ouvert les votes, amendements et collaborations depuis une fiche de l’Assemblée nationale. Les deux premières rubriques ont vérifié une deuxième page et le retour à la première page quand l’édition n’est plus valide. Pour la commande publique, l’essai a suivi un marché dont Groupama Asset Management est titulaire, a ouvert ses versions puis ses parties, et a vérifié que le même lien est refusé sous l’identifiant d’une autre organisation. Un test PostgreSQL a parcouru trois fonctions sans date de début, une ligne par page. Next.js a affiché les deux passages et les dates distinctes d’une nomination sur un acte fictif. Le retrait de son article a ensuite vidé la lecture publique dans PostgreSQL.

## Collaborations déclarées et employeurs communs

Demotrack rapproche un emploi parlementaire déclaré à la HATVP d’un mandat officiel quand la désignation correspond à un parlementaire unique sur la période compatible. La fiche de l’employeur présente les déclarations, et la chronologie de la personne affiche l’employeur vérifié. Chaque résultat conserve la déclaration et ses dates à leur précision d’origine, ainsi que l’identité et le mandat qui corroborent le lien. Le graphe permet de retrouver la déclaration dans les deux sens. [Déclarations publiques de la HATVP](https://www.hatvp.fr/open-data) · [Données des sénateurs](https://data.senat.fr/les-senateurs/)

Pour rapprocher une personne ayant déposé une déclaration de son identité parlementaire, le worker part de l’identifiant d’acteur publié dans `liste.csv`, vérifie l’UUID et la version dans le XML individuel, puis vérifie la déclaration dans l’export actif et l’identité officielle du parlementaire. PostgreSQL conserve le rapprochement et ses références. Les lectures contrôlent la validité des pièces retenues. Une consultation de l’identité fournit les empreintes des documents et les localisateurs du CSV et du XML. Le worker vérifie jusqu’à 24 XML par passage horaire, dans le groupe de collecte HATVP. Un opérateur peut fixer un nombre de 1 à 96.

```sh
rtk docker compose run --rm backend import hatvp-parliament-proofs 24
```

La recherche d’employeurs communs exige deux personnes distinctes ayant chacune une responsabilité publique étayée. La consultation, le CSV et le JSON conservent les pièces de l’emploi, la preuve de la responsabilité publique et les références du rapprochement d’identité qui fondent le résultat. Un curseur permet de continuer au-delà des 48 premiers emplois d’un même employeur. Le rapprochement d’un employeur par SIREN attend des observations de source attestant l’emploi et cet identifiant dans la même pièce.

Le corpus de qualification a fourni 43 emplois corroborés, dont 38 liés à l’Assemblée et 5 au Sénat. Deux passages sur l’index officiel de 1 574 références ont vérifié 25 XML et produit 25 rapprochements publiables. La recherche Next.js, sans accès au backend historique, a retrouvé deux responsables publics distincts ayant déclaré un emploi auprès de Nicolas Dupont-Aignan. Le test a repris la liste à partir du deuxième emploi, exporté les preuves et ouvert les relations du graphe dans les deux sens. Le retrait simulé d’un emploi, d’une référence de rapprochement ou d’un matricule sénatorial a été vérifié sur les lectures publiques. Un test a ajouté un second identifiant parlementaire pour le même dossier et vérifié la disparition du rapprochement ambigu. Après le retrait d’un des quatre emplois d’une fiche dans la base de qualification, la commande `canonical rebuild hatvp` a conservé exactement les trois autres. La reconstruction a conservé les demandes d’enrichissement déjà enregistrées avec le reçu du lot. Les 53 migrations ont été appliquées sur une base de qualification initialement vierge.

## Déports, avis et notices officielles

La page `/mesures` consulte PostgreSQL et affiche le registre des déports et les références publiques des avis déontologiques. Chaque entrée précise le document, sa version, sa date de collecte et le lien officiel. L’avis conserve sa date, son type et son sens lorsqu’il est publié. Le décret conserve une date de signature distincte de la prise d’effet. Un article du stock JORF peut compléter le registre si l’identifiant, le numéro du décret et la date de signature concordent. Les textes des avis restent consultables auprès de la HATVP, avec ses conditions de réutilisation. [Catalogue des avis](https://www.hatvp.fr/consulter-les-deliberations-et-avis/) · [Droits de reproduction](https://www.hatvp.fr/mentions-legales/) · [Registre gouvernemental](https://www.data.gouv.fr/datasets/registre-de-prevention-des-conflits-d-interets)

Les notices et communiqués produisent des personnes, des organisations et des fonctions dont chaque preuve cite sa pièce exacte. Le flux de Bercy est limité aux organismes configurés dans le connecteur. La prise de fonction est publiée à sa date d’effet documentée. Les rapprochements juridiques complémentaires du parcours attendent leur propre preuve. [Index des ministres de la Transition écologique](https://www.ecologie.gouv.fr/ministres) · [Flux de nominations de Bercy](https://presse.economie.gouv.fr/search/nomination/feed/rss2/)

| Collecte | Observations acceptées sur la base de qualification |
|---|---:|
| Registre gouvernemental des déports | 108 mesures |
| Stock JORF | 6 articles reliés aux mesures du registre |
| Catalogue HATVP | 842 références des catégories d’avis reconnues |
| Notices du ministère de la Transition écologique | 7 personnes, 15 organisations, 23 fonctions |
| Communiqués de Bercy | 3 personnes, 3 organisations, 3 fonctions |
| Notices officielles choisies dans le manifeste | 5 personnes, 12 organisations, 13 fonctions |

Les 60 migrations ont été appliquées sur une base PostgreSQL vierge. Le rejeu du catalogue HATVP et des notices de la Transition écologique a conservé leur révision. L’essai a parcouru deux pages de 24 résultats dans les deux onglets depuis Next.js, avec PostgreSQL et RabbitMQ et sans accès à l’API historique. Un retrait par URL a masqué immédiatement la notice et sa chronologie. Un autre a masqué le détail d’un article JORF et conservé les 108 notices du registre. Les autres pièces sont restées accessibles après reconstruction. Sur une seconde base vierge, le retrait d’un PDF d’avis a été enregistré avant le premier import. Les 841 autres références sont restées accessibles après reconstruction.

La revue a conduit à conserver l’empreinte du HTML officiel des avis, à faire citer aux fiches d’organismes une fonction encore visible et à rattacher les retraits Bercy à l’identifiant stable du communiqué. Un essai avec une ancienne URL simulée a masqué le communiqué sous son adresse actuelle. Le retrait de la seule fonction qui documentait un organisme a masqué sa fiche, tandis que la fiche de la personne est restée accessible. La recherche des parcours institutionnels a retrouvé les fonctions publiques documentées dans la notice de Clara Chappaz.

## Documents et assertions en revue interne

Les trois imports utilisent le journal des observations et les révisions par document, entrée Wikidata ou SIREN. Leurs lignes sont exclues des fiches, recherches, exports et relations publics.

- **CADA.** L’import vérifie le SHA-256 de la pièce et le manifeste qui décrit l’origine, les passages et les conditions de réutilisation. L’organigramme public de septembre 2026 a fourni une pièce et un passage transcrit pour revue. Les corrections, le retour à une transcription précédente, les dates partielles et les retraits ont été vérifiés avec des pièces synthétiques. Le retrait d’une assertion par son identifiant d’édition efface son passage et empêche son retour avec le même identifiant stable. La composition du cabinet du maire d’Antibes, communiquée sur demande par la commune, a produit un document et un intitulé de fonction en revue interne. Le retrait du document par son URL a masqué les deux observations et empêché leur retour après rejeu. [Organigramme public de la CADA](https://www.cada.fr/sites/default/files/Organigramme_septembre_2026.pdf) · [Réponse de la mairie d’Antibes](https://madada.fr/request/demande_dacces_aux_documents_adm_36#incoming-16925)
- **Wikidata.** La sélection actuelle porte sur deux entrées rattachées à deux notices officielles vérifiées. L’API Wikimedia a fourni 17 assertions. Le réimport a conservé les révisions. Le retrait d’une notice a masqué les 11 assertions liées, et les six de l’autre entrée sont restées disponibles pour revue. Un test avec réponses contrôlées a vérifié le retrait d’une entrée annoncée manquante, le rejet d’un lot reçu dans le désordre, la réapparition et l’indépendance d’une seconde réponse invalide. [Licence de Wikidata](https://www.wikidata.org/wiki/Wikidata:Licensing)
- **RNE.** L’import est limité aux personnes morales dont le SIREN et la diffusion ont été vérifiés. Les mandats recueillis portent seulement sur des titulaires personnes morales disposant de leur propre preuve. Les tests PostgreSQL synthétiques ont vérifié le refus d’un SIREN encore en attente de projection, les retraits par identifiant ou URL, et la disparition des données après une restriction explicite. L’API des formalités exige un compte DATA INPI activé pour le RNE et l’acceptation de la licence. Le connecteur utilise le jeton fourni par la connexion pour interroger une entreprise par SIREN et écarte les données lorsque `diffusionINSEE` vaut `N`. Aucun identifiant INPI n’était configuré dans l’environnement de qualification. Une collecte positive sur l’API reste à vérifier. [Accès au RNE](https://data.inpi.fr/content/editorial/Acces_API_Entreprises) · [Documentation de l’API](https://www.inpi.fr/sites/default/files/2025-06/documentation%20technique%20API%20formalit%C3%A9s_v4.0.pdf)

## Accueil, annuaires et références publiques

L’accueil, l’annuaire DILA, l’annuaire des personnes et la page Sources et méthode consultent la base PostgreSQL. L’annuaire applique des curseurs alphabétiques et ouvre les fiches par UUID. Le premier niveau DILA tient compte des rattachements dont le lien et le parent sont encore visibles. Deux identifiants qui ouvrent la même fiche personne apparaissent une fois dans l’annuaire.

La page Sources et méthode affiche l’édition validée, la dernière publication connue, les collectes en attente ou différées, les échecs de publication et les contradictions signalées par les règles en place. PostgreSQL enregistre la publication d’un lot dans la même transaction que sa projection. Une reconstruction hors ligne renseigne ainsi la date de publication. Les portées indépendantes conservent chacune leur avancement. Le bilan signale les pièces parlementaires HATVP lorsqu’un rapprochement vérifié est publiable.

Les preuves de fiche, de fonction, de décision nominative et de relation dans le graphe s’ouvrent depuis `/sources/[id]`. L’URL désigne une observation précise de la source et sa révision. La page affiche le document, son lien officiel, le passage, les dates connues et la licence. La lecture vérifie la publication et les retraits avant de servir la page.

Les 68 migrations ont été appliquées sur une base vierge. L’accueil, la méthode et les deux annuaires ont été ouverts dans Next.js avec une API historique injoignable. Le test a suivi les liens de preuves DILA, puis vérifié le retour HTTP 404 sur l’API et sur la page après retrait et après reconstruction. Le registre gouvernemental des déports a été projeté sur la base de qualification avec RabbitMQ arrêté. La date de publication était disponible sans reçu RabbitMQ. Deux mois de commande publique simulés ont confirmé qu’un échec reste visible même quand l’autre mois est publié, et que la dernière date suit l’ordre réel des publications.

Sur le corpus mêlant les référentiels administratifs, parlementaires et économiques, l’API a compté 42 421 fiches individuelles, 63 328 fiches d’organisation et 151 665 fonctions pour 14 sources. Elle a signalé huit périodes contradictoires. Le calcul vérifie les pièces par ensembles et partage les mêmes fonctions publiables entre les chiffres de couverture et les indicateurs de cohérence. La compilation JIT est désactivée pendant la transaction de ce calcul uniquement.

## Bascule de la consultation et des exports

L’exécutable démarre l’API PostgreSQL sans argument. Le worker et les commandes d’import, de retrait et de reconstruction utilisent le même exécutable. Le démarrage, les collectes, les projections et les consultations ne dépendent plus des anciennes implémentations de persistance.

Le compose principal a démarré les cinq services sur des volumes neufs et appliqué 73 migrations. L’import officiel DILA a accepté 37 989 observations. Le worker a publié l’événement via RabbitMQ et PostgreSQL a enregistré le reçu et la révision projetée. L’annuaire Next.js a affiché les organisations de cet import et la page méthode a répondu avec la même API. Après les corrections de revue, un second démarrage sur volumes neufs a vérifié l’empreinte des 73 migrations et publié 30 observations tirées des notices officielles.

Une qualification ultérieure a vérifié les empreintes des 80 migrations sur des volumes neufs, réimporté les 37 989 observations officielles de la DILA et ouvert la fiche DINUM et sa preuve dans l’API et Next.js. L’événement a été publié au premier essai et PostgreSQL a enregistré le reçu. Avec RabbitMQ et le worker arrêtés, la reconstruction a conservé la révision et la fiche publiée. Le contrôle `quality` a relevé zéro anomalie sur ce corpus. Sur une base vide, la compilation JIT de la liste des entités dépassait le délai de la requête. Après désactivation du JIT pour cette transaction, l’API répond HTTP 200 avec et sans filtre de nom sur une base vide et sur la base DILA. Le réglage PostgreSQL par défaut reste actif.

Les 83 migrations ont été appliquées sur une base PostgreSQL 18 vierge. Leurs noms et empreintes correspondent au code livré. Après la migration du graphe, la commande de reconstruction de la version précédente a reprojeté les trois relations rapprochées sur une copie de la base.

La recherche des collaborations permet de choisir les mentions publiées par l’Assemblée ou les emplois déclarés à la HATVP. La première conserve la recherche par nom de collaborateur ou de député, la pagination et les exports CSV et JSON, avec le député et le passage exact de la mention. L’export officiel AMO20 a produit 25 309 observations dont 2 100 mentions consultables. L’essai Next.js a parcouru deux pages, ouvert la fiche du député et la preuve, puis téléchargé les deux formats. Un retrait ciblé a laissé 2 099 mentions consultables et rendu le lien de preuve inaccessible dans l’API et le site. [Export officiel AMO20](https://data.assemblee-nationale.fr/static/openData/repository/17/amo/deputes_senateurs_ministres_legislature/AMO20_dep_sen_min_tous_mandats_et_organes.json.zip)

Les recherches de parcours institutionnels et d’employeurs communs ont été vérifiées dans Next.js et dans les deux formats d’export sur un corpus PostgreSQL mêlant des sources réelles. Un résultat d’employeurs communs regroupe plusieurs responsables publics et conserve les passages qui justifient chaque emploi.

La fiche affiche l’état de l’identité et les pièces de rapprochement publiables. L’essai Next.js a retrouvé les pièces HATVP et parlementaires pour une identité corroborée, ainsi que la source de référence sur une fiche monosource.

Pour un mandat communal déclaré à la HATVP, le worker vérifie le code, la dénomination et la date de début avec la DGCL, l’Insee et BANATIC. La fiche peut ensuite ouvrir l’unité légale et les marchés où elle est acheteur si l’Annuaire confirme une commune active, créée au plus tard au début du mandat. L’essai a utilisé des réponses officielles pour Aix-en-Provence et des observations HATVP et DECP de qualification. Le retrait d’une pièce BANATIC a masqué le SIREN sur le mandat tout en conservant le mandat et le marché séparément établis. Un contrôle BANATIC contradictoire a écarté les anciennes preuves sur deux lots de mandats de la même commune.

Les retraits documentaires repris sous leurs clés historiques s’appliquent à l’édition exacte du fichier. Sur PostgreSQL, les scénarios HATVP, lobbying et Assemblée ont vérifié le retrait avant l’import, le masquage d’un lot déjà projeté, le rejeu, la reconstruction et le maintien d’une autre édition portant le même nom. Un essai a vérifié qu’un retrait annuel du stock JORF s’applique aux années de publication et à l’empreinte visées, y compris au rejeu. Les anciennes clés visant une pièce d’un catalogue composite restent à rapprocher individuellement.

Une exclusion d’identité peut être enregistrée avant l’import avec les deux identifiants sources. Après révocation puis reconstruction, le scénario DILA–JORF a conservé deux fiches, son affectation côté DILA et sa nomination côté JORF. Les lectures accessibles par les deux identifiants n’ont plus associé les fiches. Le scénario Assemblée a vérifié le rejeu et la restauration lorsque les preuves demeurent actives.

## Identités gouvernementales et mandats documentés par une notice

Pour Laurent Panifous, l’API de qualification rattache deux déclarations HATVP et l’identité du Journal officiel à l’affectation DILA. Chaque lien restitue l’affectation, l’article de nomination, la déclaration et son mandat. Le rapprochement vérifie la référence de l’acte, la fonction, le ministère et les dates. Il utilise la date de signature en l’absence de date d’effet seulement lorsque l’ensemble des dispositions du décret a été vérifié. Les archives antérieures à la version 9 de l’extraction JORF doivent être retraitées pour appliquer ce dernier cas. Après rejeu des 78 migrations sur PostgreSQL vierge, l’API a renvoyé trois liens sur les sources officielles, aucun après exclusion croisée des deux déclarations et trois après restauration. Le retrait d’une déclaration et la modification d’un autre article du même acte ont également été vérifiés. [Affectation DILA](https://lannuaire.service-public.gouv.fr/gouvernement/f43cbfee-3a8b-409f-9e31-ff0222b2a994) · [Article du Journal officiel](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000052382038)

Pour Jean-Marie Rausch, les trois mandats de l’export du Sénat couvrent la période de 1974 à 2001 citée dans la notice de l’Élysée. L’identité de l’élu, la notice et les deux mandats qui fixent les bornes fournissent les passages du rapprochement. La qualification a réimporté et projeté 29 091 observations de l’export officiel du Sénat et 30 observations tirées des notices. L’API et Next.js ont affiché les quatre pièces. Après exclusion, l’API a confirmé la séparation des deux fiches, puis rétabli le rapprochement après restauration. Un mandat intermédiaire est requis pour vérifier la continuité de la période. Les scénarios ciblés ont vérifié qu’un mandat aux dates inversées bloque la corroboration et que le retrait d’un mandat par sa clé officielle reste rattaché à l’acteur lorsque l’édition suivante omet ce mandat. Pour attester la complétude, la règle exige un réimport sous `export_sens.sql:mandates-v2`. [Notice de l’Élysée](https://www.elysee.fr/emmanuel-macron/2024/01/08/deces-de-jean-marie-rausch) · [Notice du Sénat](https://www.senat.fr/senateur/rausch_jean_marie74042q.html)

Sur la même copie de qualification, le retrait de l’URL officielle de la notice a immédiatement masqué le rapprochement. Avec RabbitMQ arrêté, la reconstruction et le réimport de la collection officielle ont conservé ce résultat. Le nouveau lot a accepté les 25 observations des autres notices.

## Suites de la livraison

1. Qualifier la réponse réelle du RNE avec un compte habilité, les pièces historiques et les éditions successives des avis, déports et biographies.
2. Étendre les rapprochements qui permettent de retrouver les fonctions antérieures des représentants d’intérêts. Poursuivre la qualification des homonymes, des corrections de périodes et de l’annulation des rapprochements lorsque leurs preuves disparaissent.
3. Étendre le réexamen automatique des observations à leurs preuves et aux rapprochements qu’elles affectent. Qualifier les mises à jour automatiques sur plusieurs éditions de chaque source prioritaire et rendre visibles les retards de collecte et de publication.
4. Étendre la recherche d’employeurs communs aux entreprises à partir de pièces attestant à la fois l’emploi et le SIREN. Compléter les transitions professionnelles et les activités nominatives de représentation d’intérêts lorsque les sources les attestent.
5. Étendre les liens publics aux autres preuves spécialisées. Qualifier l’ensemble des parcours et les retraits après reconstruction depuis les sources, puis réunir les changements et le rapport de qualification dans la proposition de fusion consolidée. Les essais de charge restants sont différés.
