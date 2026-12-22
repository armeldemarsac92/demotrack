# Employeurs communs · 18.08-58

Contrôle du 22 décembre 2026 pour [N20, N21, C46 et C47](parite/contrats-http.md#n20), [O92](parite/exploitation.md#o92) et [U35 à U38, U42](parite/parcours.md#u35). Le résultat se consulte dans `/recherche/employeurs-communs`.

## Ce que signifie un résultat

Un groupe exige au moins deux personnes publiques résolues, une responsabilité étayée pour chacune et des emplois attestés auprès du même employeur. Le moteur vérifie séparément la fonction du travailleur et l’identité de l’employeur. Deux mandats simultanés restent possibles. Des dates d’emploi qui ne se recouvrent pas n’excluent pas le groupe. Un emploi prévu ou une période contradictoire ne peut pas, à lui seul, apporter le second travailleur. Si une autre pièce valable le qualifie déjà, une période contestée disponible dans les emplois publiés reste lisible avec son avertissement.

- **Personnes.** Les fonctions, les décisions de rattachement et les preuves des membres viennent des mêmes lectures que la recherche de parcours et la fiche. Une graphie sert au filtre. Deux identifiants déjà rattachés à une seule personne ne comptent qu’une fois. Deux personnes homonymes ne partagent pas leurs fonctions.
- **Employeur personne.** Une mention dans une déclaration et la collaboration officielle gardent chacune leur nature. Le justificatif de l’employeur et celui du mandat restent consultables. La référence du dépôt est vérifiée sur l’édition de la déclaration.
- **Employeur organisation.** Un emploi direct doit porter le numéro vérifiable de son propre enregistrement. Pour une notice biographique, la pièce rattachée à chaque épisode justifie le numéro, y compris si plusieurs paragraphes partagent une observation d’organisation. Le registre doit en fournir une attestation indépendante. Une reprise du même registre, un autre document, une ligne voisine ou une affiliation seule ne suffisent pas.
- **Pièces.** Une seconde lecture publiée peut avoir une clé d’organisation locale différente. La fiche de carrière et la recherche suivent la filiation de l’épisode puis contrôlent la visibilité de chaque observation avec ses participants. Un appui indépendant subsiste après le retrait d’une autre pièce. Une autre présentation de la même référence, empreinte et localisation ne double pas la citation.

## Copie de V

Le contrôle porte sur l’archive restaurée, à 609 migrations, sans nouvel appel d’extraction. L’affichage a été vérifié en Chromium à 390 et 1 280 pixels, avec filtre par employeur et par personne, passage au détail et ouverture de la preuve.

| Étape | Mesure |
|---|---|
| Collaborations déclarées publiées | 42 observations, 41 couples, 39 identifiants de travailleurs et 21 employeurs |
| Après présélection et contrôle des publications | 29 lignes, 26 identifiants de travailleurs, 15 personnes résolues et 15 employeurs |
| Décompte par employeur | 4 employeurs avec un identifiant de travailleur unique, 9 avec deux identifiants pour la même personne et un avec trois identifiants pour la même personne. |
| Groupe restant avec responsabilités vérifiées | 3 identifiants, 2 personnes, 2 emplois déclarés, un seul employeur |
| Pièces | 28 présentations dans les deux emplois. Les 19 références internes distinctes répondent en HTTP 200 avec la même URL, empreinte et localisation. Les 6 citations extérieures renvoient à 4 pièces distinctes dont le contenu public a été comparé aux empreintes conservées. |
| Export | Les deux formats conservent les 28 lignes de preuve et les deux dépôts datés avec leurs liens. |

Aucun emploi professionnel n’a franchi la présélection sur cette copie. L’archive démontre le parcours parlementaire et le regroupement après résolution. Elle ne mesure pas le rappel sur les emplois en entreprise ni le nombre réel de doublons. Les candidats des nominations multiples ont un [diagnostic distinct](qualification-personnes.md#vérifier-les-répétitions-dans-les-nominations-de-v).

## Scénarios contrôlés

Les exemples suivants utilisent des observations construites. Les adaptateurs, retraits, projections, API et écrans sont exercés séparément des résultats de V.

- Une collaboration officielle et une déclaration réunies donnent deux personnes, 14 références internes et deux renvois externes. Dans un second groupe, deux emplois officiels et une déclaration aux dates contradictoires donnent dix références internes. Les 30 pages liées, dont six fiches, répondent en HTTP 200. Les attestations parlementaires publiées excluent en amont les périodes contradictoires. Le contrôle des deux catégories et celui du conflit de dates sont donc séparés.
- Deux notices avec chacune deux emplois auprès de la même organisation rendent les quatre épisodes et leur page respective. Le retrait de l’acte enlève le groupe et préserve les quatre emplois. Une relecture de deux lignes XML concordantes conserve les deux pièces tant qu’elles sont publiées, puis la pièce survivante conserve son repère après reconstruction.
- Sur 26 employeurs, la première page en donne 24, la suite deux. Pour un employeur avec 50 emplois, les pages en donnent 48 puis deux, soit 240 puis dix lignes de preuve. Le détail, les deux curseurs et la page numérotée ont été rejoués dans les deux largeurs. Le CSV neutralise un titre commençant par un signe égal.
- Sur 103 employeurs de test, la pagination N donne 100 groupes puis trois. L’API et le relais web livrent les mêmes 100 premiers groupes et 1 000 lignes de preuve, avec troncature signalée. Les cinq combinaisons de périmètre invalides sont refusées.
- Le serveur et le relais web refusent aussi 20 requêtes invalides sur les critères, le format et la pagination. Sur mobile, le terme invalide ou répété, les curseurs incompatibles et les trois formes de résultat vide ont été vérifiés. Pendant l’arrêt de la seule API de test, les deux téléchargements renvoient 502. La relance conserve le terme, le groupe et le décalage 48. Les deux emplois, l’export et une preuve redeviennent accessibles.
- Avec deux API et la même autorité HTTP, Redis sert la réponse de l’autre instance pour les deux routes de liste. Des ports présentés comme deux hôtes distincts ont des entrées séparées. Sur une copie de la base de test, le retrait d’un des deux emplois fait disparaître le groupe des deux API et des exports JSON et CSV, puis la pièce renvoie 404 sur les deux instances. Cette séquence s’est achevée en 6,35 s pour une entrée valable 30 s. Les téléchargements ne passent pas par le cache de sortie.

## Compatibilité des deux contrats

Le déploiement Compose par défaut sert encore les routes historiques. Sur un relais local qui laisse passer uniquement ces routes vers l’API de compatibilité PostgreSQL, la liste retrouve les 24 groupes puis deux, les 50 emplois d’un même groupe et les deux formats de téléchargement. Cette vérification simule l’absence de la route canonique par un HTTP 404. Le moteur Neo4j et Compose n’ont pas été démarrés pour cet essai.

Vérifier aussi la recherche de collaborations déclarées, son export et le retour vers la fiche de l’employeur parlementaire. Une réponse 503 reste une erreur et un curseur canonique ne doit jamais rouvrir silencieusement la première page historique. Avec la seule interface historique, trois déclarations datées et les deux formats ont été retrouvés. Sur V avec l’API canonique, ouvrir les deux panneaux des emplois communs, puis les trois de la recherche et de la fiche de l’employeur. Les dates, identifiants et versions correspondent à ceux des dépôts. Les deux écrans emploient la même conversion de preuve.

## Rejouer les contrats

1. Appeler `/api/canonical/shared-employers` sans terme puis avec `q`. Suivre `next` dans `after`. Pour une seule fiche, conserver le terme, passer son identifiant dans `employer` et reprendre `positionsNext` dans `positionAfter`. Ne pas envoyer de curseur de liste dans ce cas.
2. Ajouter `/export`, choisir `format=csv` ou `format=json`, vérifier les mêmes personnes, emplois et pièces que la page et comparer `X-Next-Cursor`. Le téléchargement web de la page conserve les critères.
3. Vérifier `/api/shared-employers` avec `page` et `pageSize` sur l’API. L’export de recherche N prend le terme, jusqu’à 100 groupes et tous leurs emplois. Le relais web le propose avec `scope=search`, indépendamment de la page consultée. Le lien du dossier et la date de dépôt accompagnent la déclaration.
4. Rejouer les tests PostgreSQL `SharedEmployersTests`, `UnEmploiBiographiqueExigeLesPiecesDeSonEpisode`, `ReviewedEmploymentKeepsItsOwnProofUntilTheLastWithdrawal`, les contrôles de carrière, d’identité, de gouvernement et de cache. Comparer les références avant et après retrait. Le filtre ci-dessous a donné 12 succès sur les 12 contrôles sélectionnés sur une base neuve. La même sélection a donné 12 succès sur 12 avec une base issue du schéma de V, préparée à partir d’un modèle vide. Ce dernier contrôle teste les migrations et les requêtes à partir du schéma ancien.

```sh
rtk proxy dotnet test tests/Demotrack.Tests --filter 'FullyQualifiedName~SharedEmployersTests|FullyQualifiedName~UnEmploiBiographiqueExigeLesPiecesDeSonEpisode|FullyQualifiedName~CanonicalOutputCacheTests|FullyQualifiedName~ThreeIndependentExactProofsCorroborateUntilCompetitionOrWithdrawal|FullyQualifiedName~CareerSearchTests|FullyQualifiedName~ProfileIdentityTests|FullyQualifiedName~ReviewedEmploymentKeepsItsOwnProofUntilTheLastWithdrawal' -- xUnit.ParallelizeTestCollections=false
```

Une première lecture de la liste sur V a dépassé 25 s avant la présélection des emplois éligibles. Une pièce a aussi dépassé le délai de deux secondes pendant des tests concurrents. Le filtrage sur l’observation précède désormais la résolution des deux titulaires. Les 19 références ont été relues avec succès. Ces contrôles fonctionnels ne remplacent pas les campagnes de charge prévues en 19.
