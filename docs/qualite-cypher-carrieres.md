# Qualification des lectures Cypher des carrières

## Changements

La lecture d’un parcours canonique sélectionnait déjà une personne et un document pour chaque membre. La sous-requête de carrière recevait seulement la personne et la lecture filtrait ensuite les lignes sur le document. La lecture part désormais des positions détenues par chaque membre, filtre les positions exclues, puis vérifie la preuve et l’organisme dans une sous-requête qui reçoit la position et le document déjà sélectionnés.

La lecture des organisations équivalentes retrouvait les attestations de l’organisation demandée pour chaque candidate. La branche d’équivalence calcule ses attestations une fois, puis les réutilise pour chaque candidate. Elle conserve le contrôle d’un SIREN unique sans SIRET et exige une preuve localisable de chaque côté. La réponse présente la pièce du registre, les attestations de l’organisation demandée puis celles de la candidate. La branche qui sert l’organisation demandée directement reste accessible en l’absence d’attestation. La recherche de parcours filtrée par organisation utilise la même règle.

Les contrôles des photographies actives, des retraits, de la diffusion et des liens de personnes restent appliqués. La consolidation des activités, le tri et la pagination restent dans la même lecture Neo4j.

## Protocole

Les requêtes complètes émises par le backend au commit `d994e735` et avec les deux modifications ont été compilées puis capturées avant envoi au pilote. Chaque paire a reçu les mêmes paramètres et a été exécutée dans une même transaction sur la copie locale de qualification, avec Neo4j Community 5.26.34. `EXPLAIN` a vérifié la planification et `PROFILE` a fourni les compteurs d’accès au graphe et de cardinalité. La comparaison porte sur les lignes et leurs preuves, dans l’ordre renvoyé.

## Parcours canoniques

| Cas | Lignes comparées | Accès au graphe avant → après | Cardinalité maximale avant → après |
| --- | ---: | ---: | ---: |
| Parcours canonique A | 30 | 12 770 → 12 727 | 216 → 216 |
| Parcours canonique B | 30 | 14 047 → 11 625 | 357 → 216 |
| Parcours canonique C | 30 | 10 790 → 8 927 | 281 → 216 |
| Parcours A, `SKIP 3 LIMIT 5` | 5 | 12 770 → 12 727 | 216 → 216 |

Les quatre comparaisons ont restitué exactement les mêmes lignes et preuves, dans le même ordre. La page de contrôle d’une fiche source restitue aussi les mêmes dix lignes et le même plan. La mémoire allouée par le plan est comparable pour les pages canoniques testées. La réduction des accès au graphe varie de 0,3 % à 17,3 %.

La première variante avait supprimé la sous-requête. Le plan partait alors d’un document à forte cardinalité et atteignait 2 571 019 accès sur le parcours A. Passer seulement le document et la personne à la sous-requête laissait encore 793 672 accès. Le plan retenu sélectionne les positions par personne avant de vérifier la preuve et maintient la cardinalité maximale à 216 lignes dans les cas mesurés.

## Fonctions et recherche par organisation

| Cas | Lignes comparées | Accès au graphe avant → après | Cardinalité maximale avant → après |
| --- | ---: | ---: | ---: |
| Organisation avec fonctions équivalentes attestées | 15 | 39 618 → 38 178 | 465 → 465 |
| Même organisation, `SKIP 1 LIMIT 2` | 2 | 39 618 → 38 178 | 465 → 465 |
| Deux organisations sans inscription au registre | 20 chacune | 3 630 824 → 3 630 884 et 4 054 067 → 4 054 209 | 112 050 → 112 050 et 122 880 → 122 880 |
| Organisation inscrite avec SIRET attesté | 0 | 15 033 → 6 799 | 110 → 90 |
| Recherche mixte filtrée par l’organisation avec équivalents | 0 | 743 621 → 742 184 | 58 835 → 58 835 |
| Recherche mixte filtrée par un employeur d’un parcours trouvé | 1 | 740 321 → 740 601 | 58 835 → 58 835 |

Les pages comparées sont identiques, y compris les listes de preuves. La première page avec équivalents contient 14 lignes avec identité juridique. Les deux lectures sans inscription ajoutent respectivement 60 et 142 accès au graphe, car la branche examine d’abord les attestations de l’organisation demandée. La réduction des accès au graphe pour l’organisation avec équivalents est de 3,6 %.

Les plans observés ne contiennent pas de `AllNodesScan`. Les produits cartésiens du plan de recherche sont déjà présents dans le plan de référence et leur cardinalité reste identique. Les tailles intermédiaires de la recherche et des fonctions directes varient selon les documents de qualification. Ces compteurs donnent une mesure du travail dans Neo4j pour les cas décrits.

Le corpus contrôlé contenait 32 organisations inscrites avec des candidates équivalentes et un SIRET attesté. La vérification a profilé la lecture complète d’un de ces cas. Un SIREN contradictoire et une organisation inscrite sans attestation restent couverts par les prédicats et nécessiteraient des données de qualification dédiées.

## Fonctions d’une organisation après la PR #77

La lecture vérifie l’existence d’une inscription au registre une fois par organisation du périmètre. Les fonctions conservent leur place dans le parcours lorsque cette inscription est absente. La lecture sélectionne les fiches et les documents courants avant de vérifier, dans une sous-requête limitée à l’organisation et au document, les relations et les preuves de chaque fonction. Les contrôles d’équivalence, de retrait et de diffusion précèdent toujours le regroupement et la pagination.

Les requêtes émises par le backend sur `7c78877` et après correction ont été comparées sur la même copie Neo4j 5.26.34 avec les mêmes paramètres. Chaque ligne a été comparée dans l’ordre avec toutes ses preuves. `PROFILE` a mesuré les accès au graphe et `EXPLAIN` a confirmé la planification. La page Assemblée contient aussi la ligne supplémentaire lue par l’API pour déterminer si une autre page est disponible.

| Organisation sans inscription au registre | Lignes comparées | Accès au graphe avant → après | Cardinalité maximale avant → après |
| --- | ---: | ---: | ---: |
| Service DILA avec 30 fonctions | 20 | 6 735 → 4 432 | 60 → 60 |
| Sénat | 20 | 454 415 → 402 127 | 3 735 → 3 735 |
| Organe de l’Assemblée nationale, `SKIP 20 LIMIT 21` | 21 | 283 346 → 254 682 | 6 144 → 6 144 |

Une première variante relisait les fiches de l’organisation pour chaque fonction. Sur la page DILA, elle produisait les mêmes lignes et montait à 8 763 accès. Le plan retenu sélectionne les fiches courantes en amont et retire les recherches de preuves juridiques répétées quand le registre est absent.

Une fiche d’organisation équivalente a été ajoutée dans une transaction annulée à la fin du contrôle, à partir de la fiche du registre de Groupama Asset Management et de ses preuves existantes. La fonction renvoyée, le SIREN, les attestations et leur ordre sont identiques. Les accès passent de 6 954 à 6 999, avec une cardinalité maximale de 140 dans les deux plans.

La lecture de Système U conserve sa fonction et masque son identité légale à la suite du retrait d’un avis BODACC sur la copie. Les accès passent de 1 964 à 1 985, avec une cardinalité maximale de 53. L’API de l’Assemblée renvoie 20 fonctions pour la deuxième page de taille 20 et indique qu’une page suivante est disponible.
