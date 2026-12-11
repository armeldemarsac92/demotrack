# Qualification Demotrack V2

## Lot 1 — Avis HATVP 2024-A-184

La référence est la PR #84 au commit `8dcd189`. L’avis du 16 mai 2024 comporte quatre pages de texte. Le catalogue courant le classe en « Reconversion professionnelle (agent) ». L’empreinte du PDF collecté est `bc94f1c00ffbfe9abc6ba9db04b7e2e31ab0f52b4bb7c0adf46fe7cbc9b6ebf2`. Le premier paragraphe de la page 1 fournit les deux constats attendus pour le titulaire Maxime Cermack. Le titre de l’avis donne son identité dans la plage UTF-8 `[37, 103)` du texte de la page 1. [Avis officiel HATVP, droits de reproduction réservés et strictement limités](https://www.hatvp.fr/wordpress/wp-content/uploads/2024/07/2024-A-184-Maxime-Cermack.pdf#page=1) · [Mentions légales](https://www.hatvp.fr/mentions-legales/)

| Assertion attendue | Repère | Période et visibilité en qualification |
| --- | --- | --- |
| Fonction exercée de conseiller parlementaire dans le cabinet d’Aurore Bergé, alors ministre des solidarités et des familles | Page 1 § 1, proposition qui commence par « qui occupait » | Du 28 juillet 2023 au 9 janvier 2024, précision jour. Fonction terminée, preuve publique. |
| Projet de rejoindre Télévision Française 1 en qualité de responsable des affaires publiques | Page 1 § 1, phrase qui commence par « L’intéressé souhaite » | Date inconnue. Projet et preuves de projet à diffusion restreinte. |

Le contrôle local des quatre pages a relevé des mentions professionnelles publiques, la saisine, l’analyse déontologique et les réserves. Cette pièce est destinée à la qualification non commerciale. Les conditions HATVP imposent de garder l’intégrité des passages, la source et la mention de droits. La sélection du projet API et la vérification de ses contrôles de rétention précèdent l’envoi à Responses. [Contrôles des données OpenAI](https://developers.openai.com/api/docs/guides/your-data)

### Paramètres de la tranche

Activer le traitement sur une base isolée dont le nom commence par `demotrack_qualification`. Le groupe de paramètres `Canonical__MobilityReadingPilot__` reçoit `Database`, `RequestKey`, `ApprovedSha256`, `TransferAuthorization` et `HolderName` pour le titulaire annoté. Les plages publiques qualifiées du manifeste sont `Page=1, StartUtf8Offset=4, EndUtf8Offset=103` pour l’intitulé de l’avis qui identifie le titulaire et `Page=1, StartUtf8Offset=747, EndUtf8Offset=952` pour la phrase d’exercice jusqu’à son point final. Les bornes se configurent sous `PublicPassages` avec les indices `0` et `1`. Le projet a son propre passage `[953, 1092)` et reste hors des plages publiques. La clé de demande du catalogue courant est `ethics:2024-A-184:f24a905ab0f954e1ad8efd4a5d6fa23e86b3763d8d424f1f56e9db4a98ba05af`. Associer `TransferAuthorization` à la référence de l’autorisation effective et à son périmètre. Une empreinte différente remet le transfert en attente. L’accès se configure avec `OPENAI_API_KEY` dans l’environnement du worker. Renseigner `ProjectId` avec le projet approuvé. `Region=Europe` sélectionne le domaine européen et le tarif régional. `Region=Global` sélectionne le domaine mondial. Vérifier la concordance avec le projet avant le transfert.

La demande entre par la file HATVP après admission et projection du catalogue. Le worker appelle Responses direct en mode standard avec `gpt-6-luna`, le texte des quatre pages, le schéma strict et `store: false`. La taille maximale du corps est de 64 Kio et la sortie est plafonnée à 5 000 tokens. Le budget partagé est de 10 USD par jour comptable parisien. [Tarifs Luna](https://developers.openai.com/api/docs/models/gpt-6-luna) · [API Responses](https://developers.openai.com/api/reference/resources/responses/methods/create)

### Vérifications réalisées

- Sur PostgreSQL 18 et RabbitMQ, le catalogue HATVP réel a admis et projeté 855 observations. La file comptait 827 demandes HATVP. La qualification a sélectionné une seule demande.
- Le lecteur 41 a traité le PDF réel. Le lot `rules:41:2024-05-16:capture:1` a admis une fonction terminée publique et un projet restreint. Les deux dates d’exercice des annotations correspondent aux valeurs admises.
- Sur PostgreSQL 18, le test concurrent est parti de 9,40 USD déjà consommés. Une seule réservation de 0,40 USD a abouti. La demande différée a conservé son échéance et son compteur. La libération du crédit a permis à la demande de redevenir réservable.

### Rejeu sur une réponse simulée avant revue

Les trois essais ont chargé le PDF officiel et intercepté uniquement la réponse HTTP de Responses. Le retour tronqué a produit `incomplete`. Le retour vide a produit `indeterminate_empty`. La révision 1 du lecteur 41 est restée active après les deux essais.

La réponse complète simulée a été persistée puis validée. Après expiration du bail, la commande standard d’enrichissement, démarrée sans clé OpenAI, a repris cette réponse et admis la révision 2. Le message `933e7916-28ae-8393-9d34-2cea04400d24` a été publié et le consommateur a écrit son reçu PostgreSQL. L’API `/api/canonical/entities/5b76244e-366b-894f-89d8-774ffa8b124a/positions` a renvoyé une seule fonction, `ended`, avec le titre, le producteur, l’empreinte et le passage UTF-8 `[747, 951)` de la page 1. La position `planned` est présente en base avec son passage `[953, 1092)` et reste absente de cette lecture. Un second rejeu sans clé a conservé la révision 2, les trois réponses d’essai et l’unique rattachement admis. Un retrait par URL vérifié dans une transaction annulée a rendu les deux positions invisibles dans la vue publique et a préservé les deux observations en base.

La compilation isolée a réussi sans avertissement. Les 277 tests ciblés couvrant le lecteur HATVP, le contrat Responses, la file, le budget et les options de collecte ont réussi. L’usage saisi par les réponses simulées sert uniquement aux essais de règlement du budget.

### Contrôles après revue

Le schéma 2 déclare correctement les types d’énumération nullables. Le validateur compare le titulaire à l’annotation et limite les citations publiques aux plages autorisées. Les essais ciblés rejettent notamment une mention de projet reprise dans une citation publique et une position `planned` reclassée en exercice avec la même citation. La soumission fixe le projet et la région du manifeste avant d’envoyer le texte.

Avec le schéma 2, les réponses simulées vide et tronquée ont gardé la capture 2 active. La réponse complète a donné la capture 3 et le reçu `0319c27f-735d-8dea-a3ef-1368565acb04`. Le rejeu par la commande standard sans clé a conservé la capture 3 et les six réponses simulées accumulées. La lecture publique a renvoyé une fonction terminée citant `[747, 951)` et le projet est resté restreint. Un retrait par URL, dans une transaction annulée après vérification, a masqué les deux positions, effacé les six corps de requête et de réponse et conservé les six règlements comptables d’essai.

Les 281 tests ciblés passent après les corrections. Le test de reprise PostgreSQL couvre aussi la réponse tardive, la remise en file de la demande corrélée, le retrait du titulaire pendant l’appel et le retour d’une édition déjà connue.

Après arrêt du worker au dernier bail, la file reprend la réponse persistée depuis la liaison documentaire courante. Elle retrouve aussi le bail d’origine pour une tentative créée avant que la corrélation soit enregistrée dans la demande. Un délai dépassé après persistance ouvre un compteur de reprise locale. Un refus définitif reçu tardivement clôture la demande. Ces cas ont été vérifiés sur PostgreSQL 18.7. Avec le PDF officiel, la CLI a simulé l’expiration du cinquième bail et refusé la reprise lorsque le manifeste avait changé. Elle a repris la réponse compatible après l’expiration du sixième bail. Ces deux parcours ont laissé les six tentatives, les trois lots de mobilité et les deux marqueurs d’admission au même nombre.

### Qualification chez OpenAI le 11 décembre 2026

Le titulaire du projet a confirmé les réglages Global, rétention standard et partage des entrées et sorties désactivé. L’app a envoyé le texte admissible des quatre pages de l’avis avec `store: false`, sur la base de qualification isolée. Le contrôle préalable du schéma par l’endpoint de comptage, avec une phrase fictive, a détecté une référence imbriquée rejetée par le fournisseur. Le schéma 3 déclare les citations dans chaque variante. Le contrôle a ensuite renvoyé HTTP 200 et 1 486 tokens d’entrée. Les 21 tests ciblés couvrent la lecture HATVP et la régression du schéma. [Endpoint de comptage OpenAI](https://developers.openai.com/api/reference/resources/responses/subresources/input_tokens/methods/count)

Les quatre réponses ont été conservées avant validation. Les coûts ci-dessous sont calculés sur l’usage retourné par Responses et réglés dans le journal budgétaire de Demotrack.

| Tentative | Entrée | Sortie | Coût USD | Issue |
| --- | ---: | ---: | ---: | --- |
| 1 | 5 053 | 930 | 0,0009703 | Citation du titulaire trouvée deux fois sur la page, sans ancre plus précise. |
| 2 | 5 197 | 757 | 0,0008982 | Intitulé complet retrouvé de façon unique. Son numéro et sa date dépassent la plage publique initiale. |
| 3 | 5 197 | 935 | 0,0009872 | Intitulé public complet autorisé. Le point final de la citation d’exercice dépasse la seconde plage initiale. |
| 4 | 5 197 | 875 | 0,0009572 | Admission avec les deux plages publiques vérifiées dans la pièce. |

La consigne 2 demande l’intitulé complet pour désambiguïser l’identité et précise la classification des fonctions en cabinet ministériel. Le manifeste couvre l’intitulé et la phrase d’exercice complète, point final compris. L’empreinte du PDF et le périmètre de transfert sont identiques aux quatre appels. Le coût total enregistré est de 0,0038129 USD sur la journée comptable de Paris, avec zéro réservation restante.

Le lot `71118740-5032-47eb-ae63-c476c5506071` est associé à l’édition `responses:2:3:2024-05-16:capture:1`. RabbitMQ a publié le message `f2146716-c317-8e2a-8e9b-ff689c8ad493`. Le consommateur `canonical_identity` a écrit son reçu PostgreSQL. L’API publique a renvoyé HTTP 200 et une seule position, `ended` de type `ministerial_cabinet`, du 28 juillet 2023 au 9 janvier 2024, avec la preuve `[747, 902)` sur la page 1. Le projet `planned` du même titulaire est conservé en diffusion restreinte avec sa preuve `[953, 1092)`. Une jointure a confirmé le titulaire commun, les deux intitulés et rattachements annotés, ainsi que les dates du lecteur de référence.

La demande qualifiée a été rendue éligible sur cette base isolée. La commande standard, lancée sans `OPENAI_API_KEY`, a renvoyé `documented` et fixé la prochaine échéance à 30 jours. Les quatre tentatives, le coût de 0,0038129 USD et le lot admis sont identiques avant et après. Le retrait par URL, testé dans une transaction annulée, a ramené le nombre de positions visibles de un à zéro et effacé les quatre couples requête et réponse. Les deux observations et les quatre règlements sont restés en base. Les relevés sans corps de requête ni de réponse sont conservés dans `hatvp-2024-a-184-responses-qualification.tar.gz`.

Le lot 1 est qualifié sur cet avis. Le corpus comparatif, la réconciliation intersources, les critères de bascule et la qualification en charge restent ouverts.

### Taille du chemin pendant la comparaison

Le relevé au commit `86bd79b` inclut les déplacements de l’hôte et le chemin complet du pilote. Par rapport à `8dcd189`, le diff backend compte 1 693 lignes C# ajoutées et 396 supprimées, soit un solde de +1 297. La migration ajoute 66 lignes SQL, trois tables, cinq index de contrainte ou d’unicité et deux colonnes dans la file existante. Les tests ajoutent 353 lignes. Le pilote réutilise le contrat `IEnrichmentProvider`, les baux, l’outbox et le reçu. Il comporte une consigne versionnée et un schéma strict dérivé des types. Les six fichiers du lecteur HATVP et de son mapping de référence comptaient 1 833 lignes C# à la base. Ils coexistent avec le pilote pour la comparaison. Le solde après retrait se mesure à la bascule qualifiée.

Au commit `6121776`, le diff backend compte 1 920 lignes C# ajoutées et 427 supprimées, soit un solde de +1 493. Les migrations 306 à 308 ajoutent 242 lignes SQL, dont les contrôles de retrait de la file et le remplacement ciblé de deux jointures nominales. Les tests ajoutent 599 lignes. La reprise du dernier bail utilise les colonnes existantes. La réduction globale attendue reste à démontrer lors du retrait des chemins remplacés.

## Lot 2 — Catalogue de la comparaison HATVP

La révision 1 du catalogue, lot `01192827-be45-4f32-b06f-0fbc88466bc4`, fournit 827 références PDF officielles, 818 numéros bruts et 19 strates par année et catégorie. Les avis sont datés du 18 février 2020 au 16 novembre 2026. La colonne de titulaire normalisé est vide pour ces 827 demandes. Le regroupement par titulaire exige de lire les avis.

L’index local de la campagne précédente et les PDF archivés concordent sur les douze numéros du lecteur 41. Le manifeste local porte leurs SHA-256 mesurés, les douze PDF de la seconde lecture étudiée et le pilote V2. Le tirage écarte aussi les autres numéros de cas développés recensés dans le journal. Les identifiants sont rapprochés avec ou sans le segment `-A-` pour ce seul filtre de qualification. [Historique des deux lectures](refonte-postgresql.md#contrôle-des-nominations-et-couverture-des-catalogues)

La graine `demotrack-hatvp-ab-2026-12-11-r1` ordonne les références par année, catégorie et empreinte du numéro de dossier. Le relevé retient 779 références à examiner avant annotation, réparties en 701 groupes de numéro normalisé. Le catalogue marque 662 références `in_extenso` et 117 `summary`. L’admissibilité au transfert, les titulaires et les quasi-doublons seront vérifiés dans les pièces avant la répartition des dossiers entre calibration et test aveugle. Les références écartées et les documents illisibles doivent rester dénombrés. Les requêtes d’inventaire et le relevé local sont conservés dans `hatvp-comparison-intake.tar.gz`.

Le premier passage de calibration a téléchargé le premier avis intégral de chaque année qui en propose dans ce relevé, de 2021 à 2026. Les six PDF officiels comportent chacun quatre ou cinq pages avec du texte extrait localement. Le contrôle a enregistré leurs empreintes et leurs tailles. Le lecteur de référence 41, exécuté localement sur ces pièces, a relevé une fonction dans un avis et zéro projet. Ces six dossiers entrent dans la calibration. Ce premier essai est resté local.

## Lot 3 — Préparation des candidats sur corpus complet

Le journal et la trace d’origine attestent une expiration dans la résolution nominale lors du rejeu du stock JORF. Une copie isolée sur couche d’écriture en mémoire a confirmé une révision 9 publiée et la présence des lots 9 et 10. Les files de réexamen observées dans cet état étaient vides. Les 7 457 réexamens du journal historique demandent donc une reproduction spécifique.

L’essai `EXPLAIN (ANALYZE, BUFFERS)` sur la branche de recherche par citation avec 64 identités a atteint la limite mémoire de 2 Gio du conteneur avant de produire un plan. Les écritures dans la couche de copie empêchent d’attribuer cette consommation au nœud SQL. Ce premier essai a laissé indéterminé le nœud dominant du plan.

Une seconde copie a confirmé les 1 887 836 observations, les 813 lots et un reçu pour JORF 9. JORF 10 est présent sans reçu. Sur cette copie, arrêtée à la migration 264, l’union des candidats de citation et de date retrouve 7 457 identités. La file introduite par la migration 278 n’y existe pas.

Après actualisation des statistiques, la préparation sur quatre identités ayant une référence JORF a pris 5,54 s. Le plan faisait passer 40 413 décisions par identité avant de résoudre la citation et examinait environ 155 000 positions avant de restreindre le périmètre. La variante applique les clés de citation et de position avant les vérifications de visibilité. Elle a pris 76,8 ms. `EXCEPT ALL` dans les deux sens donne trois lignes de citation de chaque côté et zéro différence. Les lectures partagées ont baissé de 66 415 à 165 blocs et la variante a évité les 16 743 blocs temporaires du plan initial. Sur quatre autres identités, la branche datée de référence a produit sept candidats en 2,53 s.

La migration 308 applique cette correction à la fonction active. Les 306 scripts de migration ont été appliqués sur une base PostgreSQL 18.7 vide. Sur la copie du corpus, l’appel complet de la fonction sur les quatre identités de l’échantillon citation est passé de 15,24 s à 0,64 s. Les comparaisons `EXCEPT ALL` dans les deux sens n’ont relevé aucune différence sur les groupes citation, date et cessation. Avec un budget de 1, les quatre débordements et les cinq observations bloquées sont identiques. Dans ce dernier essai les deux appels partagent la transaction, qui conserve les premières inscriptions. Le retrait d’un article JORF et le retrait d’une observation ont écarté les mêmes décisions avant et après.

Les requêtes et les plans sont conservés dans `nominal-sample-plans.tar.gz`. Les comparaisons de la fonction et des retraits sont conservées dans `nominal-308-verification.tar.gz`. [Migration 308](../backend/Canonical/Migrations/308_bound_nominal_candidate_visibility_lookups.sql)

### Projection du stock intégral

Sur une copie issue du même corpus, la CLI du binaire `215d624` a appliqué les migrations et retrouvé les 813 lots et 1 887 836 observations. `retry-outbox` a remis en file JORF 10. PostgreSQL a enregistré le reçu `canonical_identity` de génération 1 le 11 décembre 2026 à 16 h 30 min 47 s, heure de Paris, soit 123,335 s après la publication RabbitMQ. Les 40 413 décisions de la révision 10 sont visibles. Les quinze rapprochements de carrière restent confirmés avec les mêmes paires d’observations. L’API a renvoyé la preuve d’un article. Les retraits d’un article et d’une observation ont masqué les deux décisions ciblées en conservant les observations. La troisième décision de contrôle est restée visible. Le broker et le worker partagent une boucle locale isolée avec la collecte et l’enrichissement externe désactivés.

### Réexamens nominatifs historiques

La migration 278 a reproduit la file des 7 457 identités. Au premier arrêt de qualification, 384 réexamens étaient terminés, aucun en échec et 7 073 immédiatement éligibles sans tentative. Le débit mesuré aux réglages d’origine était de 29 à 30 identités par minute tant que les files nominale et de citations d’avis avançaient ensemble.

Le journal du worker attribue au stage nominal une médiane de 11,863 s sur six lots et à la sélection des citations d’avis de 15,436 à 15,739 s sur cinq passages. Le plan de cette seconde file a consacré 18,478 s sur 19,740 s à 46 évaluations de la fonction de preuve de l’avis cité. Sur deux groupes de seize identités, le rafraîchissement des statistiques de `pg_temp.nominal_affected_claimant` a ramené le stage de 11,675–12,229 s à 0,672–0,855 s. Les preuves obtenues sont identiques et aucun débordement n’a été observé. L’application actualise désormais ces statistiques avant la préparation des candidats. Le rapport et les preuves de la première reprise intégrale sont conservés dans `nominal-full-replay.tar.gz`.

Après épuisement de la file des citations d’avis, un échantillonnage de l’activité PostgreSQL a compté 103 passages dans la lecture des citations, 44 dans celle des nominations datées et 27 dans le stage de préparation. La jointure sur les noms documentaires balayait 154 718 positions projetées pour chacune des deux lectures. Le commit `252323c` applique la clé d’observation avant cette jointure. Sur seize identités déjà réexaminées, les médianes d’exécution PostgreSQL passent de 2 146 à 39 ms pour les citations et fins de fonctions et de 2 574 à 990 ms pour les nominations datées. `EXCEPT ALL` dans les deux sens donne zéro divergence sur les douze et sept lignes respectives. Les plans et les requêtes sont conservés dans `nominal-read-plans.tar.gz`.

La reprise du worker avec le commit `252323c` a conservé les 2 240 réexamens déjà terminés, zéro échec et les 5 217 demandes restantes. La collecte et l’enrichissement externe sont restés désactivés dans le réseau de qualification.

Le relevé final du 11 décembre 2026 à 17 h 12, heure de Paris, compte 7 457 réexamens terminés en une tentative chacun, zéro échec et aucune demande nominale ou de citation restante. Les quinze rapprochements de carrière conservent leurs paires d’observations et leurs quinze preuves. Les 40 413 décisions JORF publiées en révision 10 ont toutes un repère de preuve et un identifiant d’article. Sur cet état final, le retrait d’un article et celui d’une observation ont masqué les deux décisions ciblées en conservant les observations sources. La décision de contrôle est restée visible. Les requêtes et relevés finaux sont conservés dans `nominal-final-rechecks.tar.gz`.
