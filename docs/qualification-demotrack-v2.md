# Qualification Demotrack V2

Une famille documentaire bascule quand OpenAI produit de meilleurs résultats sur les mêmes pièces et que le parcours reste justifié par ses responsabilités. Le lecteur remplacé est retiré. Le bilan décrit les obligations qui demandent du code supplémentaire, par exemple la reprise d’une analyse interrompue, la conservation de sa preuve et l’application des retraits. La comparaison relève les faits exacts gagnés et perdus, les erreurs, les rapprochements déjà qualifiés et les effets des retraits jusqu’au graphe.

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

Une première sélection proportionnelle a retenu 140 groupes de numéro dans les 19 strates, auxquels correspondent 154 références avec leurs variantes. Les 154 PDF officiels ont été collectés localement et portent des empreintes distinctes. La première lecture des intitulés a relevé 120 références regroupables, deux rattachées à un titulaire déjà étudié et 32 intitulés à relire. Le regroupement provisoire par numéro et titulaire réserve 60 groupes, soit 68 références, pour l’annotation aveugle. La réserve se confirme après le contrôle indépendant des titres, des droits et des pièces liées.

Le premier passage de calibration a téléchargé le premier avis intégral de chaque année qui en propose dans ce relevé, de 2021 à 2026. Les six PDF officiels comportent chacun quatre ou cinq pages avec du texte extrait localement. Le contrôle a enregistré leurs empreintes et leurs tailles. Le lecteur de référence 41, exécuté localement sur ces pièces, a relevé une fonction dans un avis et zéro projet. Ces six dossiers entrent dans la calibration. Ce premier essai est resté local.

### Comparaison des propositions de calibration

Quatre avis intégraux ont été relus page par page et admis pour un transfert de leur seule couche texte à des fins de qualification non commerciale. Les passages d’exercice et de projet sont distingués dans le manifeste local. Les réserves de la HATVP accompagnent le texte pour permettre d’interpréter la portée de l’avis et la modalité des faits. Les requêtes indiquent la source et les limites des droits de reproduction. Le dossier 2021-191 reste en attente pour la lecture intégrale en raison d’une information individuelle de rémunération. L’avis 2022-1 reste en attente de qualification des passages occultés. [Mentions légales HATVP](https://www.hatvp.fr/mentions-legales/)

| Lecture sur les quatre mêmes avis | Fonctions exercées proposées | Projets proposés | Coût Responses d’après l’usage |
| --- | ---: | ---: | ---: |
| Lecteur 41 | 1 | 0 | — |
| Responses, consigne 2 | 16 | 4 | 0,0059765 USD |
| Responses, consigne 3 de calibration | 17 | 4 | 0,0070152 USD |

La consigne 3 a été essayée sur une compilation de calibration distincte. Les comptages portent sur les propositions brutes, avant vérification des faits. La comparaison aux annotations retrouve les cinq périodes de cabinet de l’avis 2025-226, les trois périodes de l’avis 2026-141 et les quatre projets classés comme projets dans les deux séries. L’avis 2024-250 indique une retraite future au jour de l’avis. Les deux consignes donnent cette date comme fin de fonction, ce que la pièce n’atteste pas. Dans l’avis 2026-141, la seconde consigne classe un poste au cabinet du directeur général d’une agence comme poste de cabinet ministériel. La seconde consigne laisse aussi subsister des transcriptions ou rattachements d’organisations à vérifier.

Les huit réponses sont conservées et les dépenses de calibration totalisent 0,0129917 USD. Le budget partagé avec le pilote affiche 0,0168046 USD consommés et zéro réservation restante. La calibration s’appuie désormais sur la comparaison directe des réponses brutes aux annotations et à la référence. Les erreurs relevées servent à décider ultérieurement si un validateur est utile.

### Stockage des propositions OpenAI

Chaque réponse HTTP 200 est conservée dans `knowledge.document_analysis_attempt` avec sa requête exacte, son usage et son coût. Une réponse complète et structurée est aussi décodée dans les tables canoniques `ingestion.person_observation`, `ingestion.organization_observation` et `ingestion.position_observation`. Les fonctions conservent notamment les liens, l’intitulé, le statut temporel, les dates et leurs précisions. Les citations proposées sont enregistrées avec l’observation. Les propositions restent à diffusion restreinte sur la base de qualification et sont écartées du circuit de projection. Le lien `proposal_batch_id` permet de retrouver le lot structuré depuis la réponse brute. L’évaluation factuelle relève de la comparaison aux annotations.

Un refus ou une réponse incomplète reste disponible dans la réponse brute. Une dernière autorisation retirée efface les contenus de l’analyse et les observations de proposition correspondantes. Les règlements et les admissions historiques disposent de leurs propres rattachements.

Le rejeu des quatre résultats de la consigne 2 avec la commande standard, sans clé, a enregistré quatre personnes, douze organismes et vingt fonctions ou projets dans quatre lots restreints. PostgreSQL compte zéro observation publique et zéro événement de projection pour ces lots. Le second rejeu de l’avis 2023-216 a conservé le lot, les douze tentatives totales et les 0,0168046 USD déjà réglés. Après la migration 310, le retrait direct d’un document ou d’une position de proposition a effacé la réponse brute et les observations structurées de la tentative ciblée, en préservant la réponse brute de l’autre tentative de l’avis. Le retrait par URL officielle a effacé les contenus des deux tentatives. Chaque contrôle a annulé sa transaction. Le lot historique du pilote a conservé ses cinq observations, dont trois publiques, son périmètre actif et son reçu.

### Premier passage sur le test aveugle

Deux annotations indépendantes ont couvert six avis. Elles concordent sur quinze fonctions ou activités exercées et trois projets. Un avis reste en attente de transfert intégral en raison d’une information financière individuelle. Les cinq avis soumis portent treize fonctions ou activités exercées et deux projets attendus. Ces nombres ont été figés avant le premier appel.

Sur ces cinq avis, le lecteur 41 a relevé deux fonctions et zéro projet. Responses, avec la consigne 2, a proposé quatorze fonctions ou activités exercées et deux projets. Les quinze faits annotés se retrouvent dans les propositions au niveau du titulaire, de la fonction, de sa modalité et des périodes documentées. OpenAI a associé `ministerial_cabinet` aux deux postes de secrétaire d’État. Le schéma HATVP transmis à OpenAI proposait quatre types et omettait `ministerial_office`, déjà employé dans les règles SQL. PostgreSQL stocke le type dans la colonne texte `position_kind` et le choix de ces quatre valeurs était défini en C#. Une même activité de conseil a aussi été scindée en deux propositions.

Les cinq demandes ont renvoyé `openai-captured`. Le nouveau parcours a enregistré leurs cinq réponses brutes et cinq lots structurés dans PostgreSQL, avec cinq personnes, onze organismes et seize fonctions ou projets à diffusion restreinte. Les cinq appels ont coûté 0,0064911 USD. Le journal parisien totalise 0,0232957 USD pour les dix-sept appels du pilote et des essais, avec zéro réservation restante. Les neuf lots de propositions sont absents des périmètres actifs et du journal de projection. Le lot public du pilote est toujours actif. [Avis HATVP, droits de reproduction réservés et strictement limités](https://www.hatvp.fr/mentions-legales/)

Deux annotations indépendantes ont couvert cinq avis supplémentaires de la réserve, de 2022 à 2026. Elles concordent sur vingt et un épisodes exercés et quatre projets. La revue des dix-huit pages rendues a contrôlé les occultations apparentes. À cette étape, les cinq avis étaient encore traités localement.

### Comparaison sur extraits autorisés

La qualification suivante a porté sur les titres et les extraits professionnels de ces cinq avis. Les passages sur les risques ou manquements nominatifs sont restés locaux. Le dernier énoncé de l’avis 2025-294, relatif à un projet d’emploi auprès d’un parti, a également été écarté du transfert. Les extraits couvrent donc vingt et un épisodes exercés et trois projets annotés. Le manifeste contrôle l’empreinte du PDF, les plages en octets UTF-8 et l’empreinte exacte de leur entrée sérialisée. La base a enregistré le corps de chaque requête. La vérification octet par octet a confirmé les limites des extraits de chacune. Les identifiants de pièce, pages et repères d’origine restent disponibles pour comparer les propositions aux sources. [Mentions légales HATVP](https://www.hatvp.fr/mentions-legales/)

Le lecteur 41 a été exécuté hors ligne au commit `8dcd189` sur les cinq PDF archivés. Il a produit une fonction de cabinet terminée, dans l’avis 2025-294, et zéro projet. Les quatre autres avis ont donné zéro observation. Cette exécution a reproduit les comptages du premier groupe aveugle.

Le premier passage Responses a produit quatre réponses complètes pour treize fonctions exercées et deux projets. L’avis 2024-244 a atteint la limite de 5 000 jetons avec huit positions amorcées. Le même périmètre a été soumis dans un essai distinct, plafonné à 8 000 jetons, et a produit une réponse complète de neuf positions en 2 875 jetons. Les deux réponses sont conservées. La première intégration des neuf positions s’est arrêtée sur des caractères NUL reproduits dans deux citations. La représentation destinée aux colonnes texte affiche désormais ces caractères avec une notation échappée. Le rejeu sans clé a enregistré les neuf positions et le coût n’a pas bougé. Le retrait temporaire du document de proposition a effacé son contenu et ses observations, en préservant la première tentative de cet avis, le règlement et le lot public du pilote.

Les cinq réponses complètes ont été enregistrées dans cinq lots restreints, avec vingt et une fonctions exercées, trois projets, zéro observation publique et zéro événement de projection. Le projet écarté du transfert est absent des propositions. Les éléments de preuve restent à qualifier. Quatorze des vingt-quatre citations de positions correspondent textuellement à un passage transmis et quatre décalages UTF-8 correspondent à leur citation dans le texte source. Un siège au conseil d’administration d’une société a été proposé comme mandat public, et des fonctions auprès de la Présidence ont été proposées comme fonctions en cabinet ministériel.

Le parcours calcule désormais les positions d’une citation exacte et unique dans les octets transmis, à partir de la page et du texte de la requête archivée. Pour une citation répétée, il utilise le repère proposé lorsque les octets de la citation concordent à cet endroit. Le contrôle mécanique porte sur l’ancre, indépendamment de la portée de l’assertion. Sur les cinq réponses conservées, le remappage local produit quatorze plages exactes et garde dix citations au statut de proposition. Les lots déjà stockés et la réponse brute conservent leurs références d’origine. Le remappage a été exécuté localement à coût fournisseur nul.

### Troisième vague annotée

Douze nouveaux groupes distincts de la réserve ont été annotés en double, à raison de trois avis par an de 2023 à 2026. Le décompte final donne trente et une fonctions exercées et onze projets. L’arbitrage de l’avis 2026-208 retient deux intitulés explicitement successifs, avec une date de changement inconnue. Le lecteur 41 a relevé trois fonctions exercées et un projet sur les mêmes pièces locales. Les annotations, leur arbitrage et le résultat de référence ont été figés avant tout envoi de ces avis.

La revue des pages rendues a autorisé 28 extraits professionnels. Les corps des douze requêtes conservées reproduisent exactement les octets approuvés et demandent `store: false`. Le schéma 7 permet à OpenAI de désigner une plage de lignes numérotées. Le stockage retrouve la page, le texte exact et ses offsets dans l’extrait transmis. Deux lignes placées de part et d’autre d’une omission ne forment pas une plage continue.

Les douze réponses complètes ont produit 29 fonctions exercées et onze projets. Parmi les 47 repères proposés pour les fonctions, 46 sont résolus à des plages transmises. Trente-neuf des quarante fonctions ont au moins un repère résolu. Le projet de l’avis 2025-181 a reçu un repère traversant un passage exclu et son ancre reste indéterminée. La source distingue aussi deux portefeuilles ministériels que la réponse a ramenés au même organisme.

Deux épisodes annotés manquent dans les propositions. L’avis 2025-119 atteste un premier poste de conseiller du 21 juin au 9 octobre 2022. L’avis 2026-208 atteste deux intitulés successifs, et la réponse rattache le début de la séquence au dernier intitulé. Les deux cabinets nommés dans l’avis 2024-154 sont absents des rattachements d’organisme. Dans la délibération 2024-296, « les mêmes fonctions » a été repris comme intitulé à la place de « directrice de cabinet ». Ces observations et le décompte des repères sont des mesures distinctes. Les douze lots restent restreints, avec zéro observation publique et zéro événement de projection. Cette vague a coûté 0,0107341 USD. Le journal parisien totalise 44 appels et 0,0494557 USD réglés, avec zéro réservation.

Le rejeu sans clé de l’avis 2023-76 a retrouvé le même lot et la même tentative. Le retrait temporaire de son document de proposition a effacé les deux positions et le contenu brut ciblés. Les onze autres réponses de la vague, les coûts déjà réglés et le lot du pilote avec ses trois observations publiques et son événement sont restés présents. Le retrait a été annulé après contrôle. Le relevé est conservé dans `hatvp-wave3-numbered-qualification.tar.gz`.

### Quatrième vague annotée

Dix-huit nouveaux groupes de titulaires ont été annotés indépendamment sur 72 pages, avec 54 fonctions ou affectations exercées et 19 projets. Le lecteur 41 a relevé six fonctions et zéro projet sur les mêmes PDF. Les quatre vagues couvrent 41 pièces annotées en double. Quarante ont fait l’objet d’un appel Responses sur tout ou partie du document. Les versions des consignes et les périmètres ont varié d’une vague à l’autre. Les relevés d’annotation et de référence sont conservés dans `hatvp-blind-fourth-wave.tar.gz`.

La revue des pages a délimité les extraits professionnels. Avant tout appel, le remappage a détecté six plages qui commençaient sur le nom dans l’en-tête. Le calcul a été corrigé pour n’accepter le début du corps qu’après la formule d’ouverture. Les plages remappées dans PdfPig ont été comparées au texte rendu et contrôlées pour éviter les recouvrements. Les corps des 18 requêtes archivées reproduisent exactement les octets du périmètre approuvé, avec `store: false`. [Mentions légales HATVP](https://www.hatvp.fr/mentions-legales/)

Les dix-huit réponses complètes ont donné 74 propositions structurées, dont 43 fonctions terminées, onze en cours à la date de l’avis, 19 projets et un grade sans période. Deux des 84 repères proposés ne correspondent à aucune plage admissible, ce qui laisse 72 positions avec au moins un repère résolu. Les 18 lots restent à diffusion restreinte, avec zéro observation publique et zéro événement de projection.

La comparaison a apparié les 73 épisodes attendus une fois chacun. Les modalités et les précisions temporelles concordent. Au moins neuf rattachements d’organisme sont absents, incomplets ou non résolus. L’avis 2024-258 ajoute le grade d’inspectrice générale comme fonction et classe deux rôles de membre d’un organe de gouvernance comme présidences. Les portefeuilles abrégés et les preuves par attribut nécessitent encore un contrôle pour mesurer l’exactitude complète. La création déjà réalisée de la microentreprise de l’avis 2026-15 est hors du périmètre transmis. Le projet d’activité reste présent.

La commande complète, téléchargement de la pièce et stockage compris, a pris 14,114 s en médiane et 20,040 s au p95 par rang sur 18 pièces, pour 258,576 s en série et 0,0181334 USD. Le journal parisien atteint 62 appels et 0,0675891 USD réglés, avec zéro réservation. Les contrôles de périmètre, de réponses et d’ancrage sont conservés dans `hatvp-wave4-numbered-qualification.tar.gz`.

### Calibration du rattachement et du type de fonction

La consigne 7 est réservée à l’option de qualification `CalibrateRoleEvidence` de la CLI. Elle demande de résoudre les renvois vers l’intitulé et l’organisation, de distinguer les portefeuilles successifs et de réserver les classifications aux rôles attestés. La consigne et son identifiant de réutilisation sont sélectionnés ensemble. La reprise d’une tentative déjà liée réutilise les octets et la réponse archivés, y compris si l’option a changé et que le même périmètre de transfert reste autorisé.

Sur six avis déjà examinés, la consigne 7 a reçu les mêmes extraits numérotés et le schéma 7. Les catalogues ont évolué entre les deux séries, avec une à sept options supplémentaires selon l’avis. La comparaison mesure le comportement du parcours dans cette configuration. Le premier épisode de 2025-119 est retrouvé avec ses dates, et les deux périodes de 2024-296 reprennent l’intitulé explicite de directrice de cabinet. Dans 2024-258, le grade disparaît et le rôle de membre du conseil d’administration reçoit un type cohérent. Le projet de commission de surveillance garde une classification générique liée au projet. Un rattachement manque encore dans chacun des avis 2024-164 et 2025-436.

Les six réponses HTTP sont conservées. Cinq ont donné des lots structurés. Pour 2026-208, la réponse a déclaré la lecture incomplète à la coupure de la phrase du projet. Elle a proposé les deux intitulés successifs. Le lot est resté au stade de la réponse brute. Un essai distinct, prolongeant l’extrait approuvé jusqu’à la fin de la phrase professionnelle, a enregistré cinq positions, dont les deux intitulés. La réponse rattache encore la date de début de la séquence au dernier intitulé. Les essais n’ont publié aucune observation ni généré d’événement de projection.

Les sept appels de calibration ont coûté 0,0074061 USD. Le journal totalise 69 appels et 0,0749952 USD réglés pour la journée, avec zéro réservation. Le rejeu sans clé de 2024-258 sous les deux consignes a conservé les deux tentatives et leurs lots, au même coût. Les comparaisons et les deux périmètres validés sont conservés dans `hatvp-role-evidence-calibration.tar.gz`.

Un nouvel essai réutilise les six demandes archivées avec les mêmes extraits autorisés, les mêmes options du référentiel, le même schéma et Luna au même effort. La consigne raccourcie passe de 6 145 à 3 699 octets. La comparaison des propositions a été effectuée à l’aveugle avant de relier chaque résultat à sa consigne.

| Mesure sur les six avis | Consigne 7 | Consigne raccourcie |
|---|---:|---:|
| Épisodes retrouvés sur 25 | 25 | 25 |
| Épisodes exacts avec preuve suffisante | 16 | 19 |
| Types qui répètent la modalité du projet | 4 | 0 |
| Coût de la série | 0,0062131 USD | 0,0062342 USD |

La consigne raccourcie décrit le rôle des projets là où la consigne 7 reprenait la modalité. Elle perd un rattachement de cabinet sur 2024-164 et laisse des erreurs de citation et de succession de fonctions. Les six réponses ont été conservées avec 25 positions restreintes et zéro événement de projection. Le journal du 12 décembre 2026 a zéro réservation restante. La variante expérimentale reste à mesurer sur des avis indépendants. Les consignes, le score à l’aveugle et les relevés sont conservés dans `hatvp-compact-role-evidence-calibration.tar.gz`.

### Cohorte réservée à la comparaison

Un tirage déterministe par année et catégorie réserve 40 groupes de titulaires parmi 60 groupes locaux identifiés et garde 20 groupes en réserve. Les quatre vagues de développement et les dossiers de calibration sont exclus. Les identifiants, les numéros et les empreintes des candidats ont été comparés aux 45 rattachements déjà archivés dans le journal de qualification. Les empreintes de titre ont aussi été croisées avec les noms des lots archivés. Aucun chevauchement n’a été relevé dans ces contrôles. Les groupes non résolus et les quasi-doublons douteux sont exclus du tirage.

Les 40 pièces ont été annotées en double et arbitrées avant toute demande Responses sur ces pièces. Les PDF attestent 106 à 107 activités exercées et 43 projets. La fourchette tient à deux responsabilités simultanées dont le regroupement reste possible. Huit questions de lecture restent ouvertes. Les contrôles retrouvent 305 repères cités par les annotateurs dans les PDF correspondants. Le lecteur 41 issu de `8dcd189` a été exécuté hors ligne sur les mêmes 40 PDF complets. Il propose six positions sur quatre pièces, dont un projet.

Ces relevés portent sur les textes intégraux locaux. La cohorte représente le fonds local identifié. Le tirage, les annotations, l’arbitrage et le rejeu sont conservés dans `hatvp-sequestered-cohort.tar.gz`.

La revue des plages transmissibles a retenu 116 fragments strictement professionnels. Elle a contrôlé les octets transmis contre les PDF approuvés et l’usage de `store: false`. Les six propositions du lecteur 41 sont toutes étayées par les extraits retenus. Les quarante réponses à la consigne 7 sont complètes et ont fourni 150 positions. PostgreSQL conserve 92 exercices terminés, quinze exercices en cours à la date de l’avis et 43 projets. Parmi les 175 repères de citation proposés pour ces positions, 169 se résolvent dans leur fragment et 145 positions ont au moins un repère résolu. Les 40 lots ont une visibilité restreinte et zéro événement de projection. [Mentions légales HATVP](https://www.hatvp.fr/mentions-legales/)

La revue retrouve 148 à 149 des 149 à 150 épisodes attendus, contre six pour le lecteur 41. Le gain de rappel par épisode est de 95,30 à 95,33 points sur cette cohorte, avec un intervalle par rééchantillonnage des avis d’environ 90 à 99 points à 95 %. Ce calcul compte les épisodes identifiables. L’activité exercée puis suspendue de 2025-193 manque et une fonction de 2023-65 a été dédoublée.

La revue par proposition compare le titulaire, le rôle, l’organisme, la modalité, la période, le type et les preuves citées sur les extraits autorisés. Après harmonisation des rattachements lors de la revue indépendante, elle compte **47 propositions correctes sur 150**, 99 incorrectes et quatre incertaines. Sans le critère de suffisance des citations, 70 propositions appariées satisfont les autres critères. Les erreurs se cumulent sur certaines lignes. Le rattachement présente 32 erreurs, la période quatre et le type 40. Dans 37 des 43 projets, le type répète la modalité envisagée alors que la pièce indique le rôle. La personne liée concorde avec le titulaire annoté pour les 150 propositions. Aucun projet annoté n’est donné comme exercé.

Sur les 175 plages de citation proposées, 169 correspondent à des octets transmis. La lecture des plages établit l’ensemble des attributs sur 101 propositions, laisse une incertitude sur une et relève une preuve insuffisante sur 48. Les dates, les portefeuilles et les renvois à un intitulé peuvent manquer dans une citation pourtant bien localisée.

Les 47 propositions correctes couvrent 31,33 à 31,54 % des 149 à 150 épisodes attendus. Le lecteur 41 apporte au plus six épisodes sur les mêmes pièces. En lui attribuant les six comme exacts, le gain de rappel strict est d’au moins 27,33 points. Le rééchantillonnage apparié de 10 000 tirages d’avis place l’intervalle à 95 % autour de 19 à 36 points dans ce scénario. La revue porte sur la qualification hors publication. Les scores par proposition et les dénominateurs sont conservés dans `hatvp-heldout-p7-strict-qualification.tar.gz`.

Le parcours complet prend 13,223 s en médiane et 17,746 s au p95 par rang. Les 40 appels coûtent 0,0438543 USD. Le journal parisien de la journée totalise 109 tentatives et 0,1188495 USD réglés, avec zéro réservation restante. La file confirme la capture des 40 réponses. Les relevés de cette campagne sont conservés dans `hatvp-heldout-p7-qualification.tar.gz`.

Les vingt PDF de la réserve concordent avec les empreintes du tirage. Huit ont déjà un rattachement d’analyse dans PostgreSQL, par identifiant de catalogue ou empreinte de document. Les douze autres passent ce contrôle d’antériorité. La validation indépendante de la nouvelle consigne demande aussi de vérifier les titulaires, les éditions et les droits des pièces.

Le tirage complémentaire retient 60 numéros parmi 598 avis du catalogue local absents du premier échantillon et de l’historique des tentatives par numéro. Il est stratifié par année et catégorie. La collecte a obtenu 57 PDF officiels. Les empreintes et titulaires comparables au corpus antérieur laissent 48 candidats à relire, cinq titres de titulaire à vérifier, trois dossiers déjà représentés et un doublon dans le tirage. Les 57 PDF sont conservés localement pour la revue documentaire. Le manifeste, les empreintes et les états de collecte sont conservés dans `hatvp-compact-independent-intake.tar.gz`.

Le lot proposé pour le nouveau test aveugle comprend 40 avis intégraux et huit pièces en réserve, avec quotas par année et catégorie. Les 40 empreintes concordent. Les 158 pages ont été extraites avec le même lecteur PDF que le connecteur. PostgreSQL confirme 40 lignes publiques au catalogue, 40 travaux connus de la file et zéro tentative antérieure pour les clés, identifiants de catalogue ou empreintes de ces éditions. La revue des trois résumés montre que leurs sujets restent anonymes dans la pièce. Ils renseignent la limite de couverture de ce lot centré sur les titulaires nommés.

Le lecteur 41, dont les 472 fichiers du backend correspondent à `8dcd189`, produit hors ligne 16 fonctions terminées et six projets sur 13 avis. Le rappel sera mesuré après comparaison aux annotations et au périmètre commun. Les traces et le lot proposé sont conservés dans `hatvp-compact-independent-frame.tar.gz`.

La double annotation des 40 pièces et l’arbitrage à partir des PDF fixent une référence locale de 155 épisodes. Elle comprend 101 fonctions terminées, neuf en cours, six exercices ou créations dont la continuité reste indéterminée, 38 projets et une reprise hypothétique. Un grade sans affectation, une entreprise créée avant le début de ses prestations et une reconduction éventuelle font l’objet de décisions distinctes. Les bornes de carrière restent celles de la pièce concernée, y compris quand deux avis diffèrent d’un jour.

La revue des pages a proposé 155 plages professionnelles, dont 113 dans le sous-ensemble public de comparaison. Le contrôle des bornes UTF-8 retrouve toutes ces plages dans les octets du connecteur. Les clauses attribuant un emploi à un groupe politique restent dans la référence locale et hors de cette sélection. La vérification mécanique retrouve l’ensemble des ancres annotées pour 118 épisodes. La revue des 37 autres cas ramène le périmètre commun à 148 épisodes complètement étayés, dont 110 fonctions ou créations attestées et 38 projets. Un épisode reste partiellement étayé et six restent hors périmètre. Une divergence entre la date du catalogue et celle du PDF est consignée pour l’avis 291.

Le lecteur 41 retrouve correctement 21 des 148 épisodes du périmètre commun, soit 14,19 %. La position restante attribue au titulaire deux bornes précises que la pièce laisse ouvertes. Les 22 localisateurs désignent une phrase pertinente, avec deux phrases communes à plusieurs fonctions et un passage complémentaire nécessaire à la modalité. L’appariement, les revues de portée et les relevés techniques sont conservés dans `hatvp-compact-independent-reference.tar.gz`.

La préparation standard des requêtes, exécutée hors ligne avec les 43 types retournés par PostgreSQL, reproduit les 40 empreintes d’entrée et demande `store: false`. La requête la plus volumineuse fait 26 133 octets avec la consigne 7 et 23 234 avec la consigne raccourcie. La somme des réservations maximales calculées pour les requêtes de référence atteint 0,3194 USD avec ce catalogue. Ce calcul prépare la comparaison et ne constitue pas un relevé de coût fournisseur.

### Traitement indépendant avec la consigne raccourcie

Luna renvoie 40 réponses complètes pour 40 avis, avec les seuls extraits préparés et `store: false`. La vérification des 155 fragments compare les octets des requêtes conservées aux plages revue par revue. PostgreSQL stocke 147 positions privées, dont 39 projets, et zéro événement de projection. Aucun type de projet ne répète seulement la modalité envisagée. Le référentiel reçoit 41 types nouveaux et douze choix réutilisent un code introduit par un avis précédent du lot. Les types et rattachements restent soumis à la revue factuelle avant admission.

Sur 209 citations proposées, 189 sont localisées. Les vingt autres traversent toutes une limite entre fragments, et onze positions restent sans localisateur résolu. Même si toutes les positions localisées étaient exactes, 136 sur 147 représenteraient 92,52 %.

Le parcours séquentiel prend 434,82 s et coûte 0,0540359 USD. La médiane par commande est de 10,523 s et le p95 de 14,768 s. Le journal parisien du 12 décembre 2026 garde zéro réservation. Dans un essai annulé, le retrait d’une observation efface la requête, la réponse et les douze observations de son lot. Le coût et les sept observations d’un lot indépendant subsistent. Le rollback restaure les deux liaisons.

Après harmonisation des deux lots par un relecteur indépendant, la revue stricte retient **81 propositions correctes sur 147**, soit 55,10 %. Elles couvrent 81 des 148 épisodes du périmètre commun, soit 54,73 % de rappel contre 14,19 % pour le lecteur 41. Le gain apparié atteint 40,54 points, avec un intervalle à 95 % de 30,28 à 50,71 points par rééchantillonnage des avis. Quatorze épisodes sont exacts des deux côtés, 67 sont exacts uniquement avec la consigne raccourcie et sept uniquement avec le lecteur 41.

Les écarts les plus fréquents concernent les preuves, avec 29 insuffisances, puis les rattachements, avec 26 erreurs. Les deux erreurs de modalité concernent des exercices attestés dont le statut actuel reste indéterminé dans la pièce. Aucun projet annoté n’est donné comme exercé. Les sept épisodes exacts du lecteur 41 manqués avec cette consigne ont orienté l’essai suivant. Les scores et relevés sont conservés dans `hatvp-compact-independent-run.tar.gz`.

### Citations par identifiant de ligne

L’essai reprend huit avis de la cohorte indépendante, dont six où une position restait sans citation localisée et deux témoins. Il conserve Luna au même effort, les options de type archivées et les octets transmis, avec `store: false`. Chaque citation de la variante désigne une seule ligne, repérée par son identifiant. Le stockage associe cet identifiant aux offsets UTF-8 d’origine.

| Mesure sur huit avis (34 épisodes de référence) | Plages de lignes | Identifiants de ligne |
|---|---:|---:|
| Positions avec au moins une citation localisée | 27/35 | 35/35 |
| Propositions exactes avec preuve suffisante | 13/35 | 16/35 |
| Propositions avec preuve insuffisante | 21/35 | 17/35 |
| Coût fournisseur | 0,0117194 USD | 0,0118935 USD |

La revue en aveugle retrouve huit épisodes exacts avec les identifiants seuls et cinq avec les plages seules. Les 131 citations de la variante se résolvent dans les extraits. Les preuves insuffisantes concernent encore le rattachement, l’attribution et la période. Cet échantillon cible les erreurs de citation observées.

Les 35 positions sont conservées en accès restreint, avec zéro événement de projection. Le rejeu d’un avis sans clé conserve le nombre de tentatives, les localisateurs et le coût. Dans une transaction annulée, le retrait d’une observation efface les douze observations et la réponse de son analyse, en conservant la réponse antérieure du même avis, les preuves d’un avis indépendant et les coûts réglés. La CLI a appliqué la migration 331 sur la base pilote de qualification. Les relevés et la variante expérimentale sont archivés dans `hatvp-single-line-citations-qualification.tar.gz`.

### Preuves rattachées aux attributs

Sur les mêmes huit avis, la variante demande au modèle de désigner les lignes qui étayent le titulaire, le rôle, l’organisme, la modalité, les bornes et le type. Les extraits et les options de type archivés sont identiques dans les trois lectures. Les deux nouveaux passages utilisent Luna à effort faible et Sol à effort élevé avec `store: false`. La comparaison en aveugle évalue si l’ensemble des lignes citées suffit à établir chaque position. Elle réévalue également la variante précédente, dont la revue à deux sorties avait retenu 16 propositions.

| Mesure sur huit avis | Identifiants de ligne, Luna | Preuves par attribut, Luna | Preuves par attribut, Sol |
|---|---:|---:|---:|
| Positions exactes | 13/35 | 22/35 | 34/35 |
| Épisodes de référence retrouvés | 13/34 | 22/34 | 34/34 |
| Positions avec preuve insuffisante | 19 | 9 | 0 |
| Citations localisées | 131/131 | 134/134 | 147/147 |
| Coût fournisseur | 0,0118935 USD | 0,0134533 USD | 0,337250 USD |

Sol couvre les 34 épisodes de référence. Une position supplémentaire reste incertaine. La précision stricte est de 97,14 %. Les références par attribut sont présentes sur 30 positions avec Luna et 35 avec Sol. Une vérification ciblée de 16 positions sur deux avis relève 13 rattachements du titulaire à une ligne insuffisante et deux incertains parmi les positions des deux modèles réunies. La lisibilité d’une citation et son attribution à un champ ne suffisent donc pas à établir ce champ. [Tarifs OpenAI](https://developers.openai.com/api/docs/pricing)

Les 70 propositions sont stockées en accès restreint, avec zéro événement de projection. Les 36 tests du lecteur passent. Le rejeu sans clé d’une réponse Sol conserve les localisateurs et le coût. Dans une transaction annulée, le retrait de cette réponse efface ses treize observations et la réponse brute, en conservant les deux autres lectures du même avis, les observations d’un avis indépendant, la publication pilote et les coûts réglés. Les mesures et la variante expérimentale sont archivées dans `hatvp-field-evidence-qualification.tar.gz`.

#### Vérification sur les 32 autres avis

La consigne et le réglage Sol à effort élevé ont été figés avant le traitement des 32 autres avis annotés. Les 32 entrées correspondent octet pour octet aux extraits et options de type archivés de la consigne raccourcie. Chaque demande utilise `store: false`. Trois relecteurs évaluent en aveugle les 223 propositions des deux sorties sur les 114 épisodes du périmètre commun.

| Mesure sur 32 avis | Lecteur 41 | Consigne raccourcie, Luna | Preuves par attribut, Sol |
|---|---:|---:|---:|
| Propositions exactes | 19/20 | 64/112 | 101/111 |
| Épisodes de référence retrouvés | 19/114 | 64/114 | 101/114 |
| Rappel | 16,67 % | 56,14 % | 88,60 % |
| Coût fournisseur | — | 0,0423165 USD | 1,200738 USD |

Sol retrouve les 19 épisodes exacts du lecteur 41 et en ajoute 82. Le gain de rappel apparié est de 71,93 points, avec un intervalle à 95 % de 60,61 à 82,09 points par rééchantillonnage des avis. Face à Luna, Sol retrouve 39 épisodes supplémentaires et en perd deux, soit un gain net de 32,46 points, avec un intervalle de 22,33 à 42,74 points. Cette comparaison porte sur les deux configurations complètes, avec des modèles, efforts, consignes et schémas différents.

La précision stricte est de 90,99 % avec Sol, pour neuf propositions incorrectes et une incertaine. Cinq propositions renseignent le mauvais organisme et trois omettent un rattachement attesté. Trois propositions ont un écart de rôle et une a une preuve insuffisante. Ces catégories peuvent se cumuler. Les 438 citations se localisent, et les 111 positions comportent des références pour tous leurs champs applicables. Aucune erreur de modalité n’a été relevée.

Les 111 propositions de Sol restent privées et n’ont généré aucun événement de projection. La médiane par commande est de 26,927 s et le p95 de 44,309 s, avec quatre analyses concurrentes au maximum. Le coût moyen est de 0,037523 USD par avis. Le journal parisien clôt cette série à 1,6236049 USD réglés sur la journée et zéro réservation, sous le plafond de 10 USD. Les relevés et la variante exécutée sont archivés dans `hatvp-field-evidence-holdout.tar.gz`. [Tarifs OpenAI](https://developers.openai.com/api/docs/pricing)

### Remplacement du lecteur de mobilité

Sur 32 avis, Sol retrouve 101 épisodes exacts, dont les 19 du lecteur maison. La revue relève aussi neuf propositions incorrectes et une incertaine avec Sol. Le parcours ordinaire repose sur le contrat Sol éprouvé, avec les types de fonctions chargés depuis PostgreSQL avant chaque nouvelle soumission. Le connecteur PDF, la file, le plafond partagé de 10 USD par jour et la projection commune assurent la collecte, l’attente et la publication.

Le parseur maison, ses quatre fichiers spécialisés et son mapping sont retirés. Par rapport à la branche où coexistaient les deux chemins, la bascule retire 1 571 lignes C# nettes dans le backend. Le décompte du trajet C# sur les fichiers du lecteur, du stockage et du budget, y compris les composants partagés, passe de 1 965 à 1 940 lignes par rapport à `8dcd189`. Les deux nouvelles migrations permettent de rattacher une proposition conservée à son lot admis et d’utiliser les projets typés dans le rapprochement existant.

Configurer le projet et la région dans `Canonical:MobilityReadingPilot`. La liste `Authorizations` associe à chaque clé de demande le SHA-256 du PDF, le titulaire, la référence d’autorisation et les plages publiques. Le mode extrait utilise aussi les plages de transfert et l’empreinte de l’entrée. Une demande sans autorisation reste dans la file. Les positions exercées peuvent être publiées quand leurs citations et celles des identités associées sont dans les plages publiques de la bonne page. Les projets sont conservés en accès restreint. Les éditions historiques déjà publiques et leurs preuves restent actives à partir du lot accepté, jusqu’à un retrait applicable. Un PDF Responses revenu après une indisponibilité peut réutiliser sa réponse et publier un nouveau lot.

Deux avis ont chacun publié une fonction et conservé un projet restreint à partir d’une réponse Sol archivée, le premier avec la migration 335 et le second avec la 336. Chaque lot a un seul événement et un reçu de projection. Leur rejeu sans clé conserve le lot et le coût réglé. Dans des transactions annulées, une clé historique retire sa fonction, le retrait du document masque la publication et purge la réponse ainsi que le lot privé, et le retrait d’un projet ferme sa candidature de corroboration tout en conservant la fonction publique. Les empreintes des 182 faits datés et des 11 retraits d’origine concordent avant et après sur la copie intégrale. Les relevés sont archivés dans `hatvp-responses-cutover.tar.gz`.

#### Désignation complète des cabinets

La lecture historique des avis 2025-229 et 2025-A-256 laisse leurs deux éditions sans fonction publique sur la prévisualisation. Les deux réponses Sol admises sur la base pilote ajoutent chacune une fonction. Les SHA-256 des PDF concordent entre les deux bases. L’avis 2024-A-184 sert de témoin avec le lecteur historique et la première réponse Luna admise. Sept décisions JORF déjà publiées, dont les nominations et les autres actes indexés au nom des titulaires, sont reprojetées avec leurs pièces originales sur une copie de la base pilote. Le rejeu réutilise le lot.

Les attestations de cabinet de 2024-A-184 et de 2025-A-256 concordent avec les arrêtés sur le titulaire, la date d’effet et les pièces de signature. Leurs réponses archivées désignent le cabinet par le seul nom du ministre. Le contrôle laisse les deux rapprochements ouverts faute de portefeuille dans l’organisation proposée. Le lecteur historique conserve la corroboration existante de 2024-A-184 sur la prévisualisation. Sur 2025-229, la fonction de ministre n’a pas de nomination JORF à la même date d’effet dans le corpus interrogé. [Arrêté de nomination correspondant à 2025-A-256](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000047541443)

Sur 2025-A-256, une répétition Sol à effort élevé conserve octet pour octet l’entrée approuvée et précise dans la consigne de recopier le nom du ministre et son portefeuille lorsqu’ils figurent dans la désignation du cabinet. La réponse reprend le portefeuille cité et conserve le titulaire, le rôle, la classification et les dates. Le connecteur retrouve le PDF officiel de même SHA-256. Le lecteur retrouve une fonction publiable et un projet restreint avec les seules plages déjà publiques. Sur le candidat existant de la copie, remplacer le seul libellé de l’organisation suffit à satisfaire la règle de nomination signée. Le contrôle échoue quand le localisateur de la signature manque. L’appel coûte 0,029292 USD et le journal clôt la réservation. Cette comparaison porte sur un seul avis avec la nouvelle consigne.

La base pilote conserve les cinq observations structurées de la variante en accès restreint, avec zéro événement de projection ni admission de rapprochement. Sur la copie, le retrait de l’article JORF masque la nomination testée et les éléments de signature de son émetteur dans la lecture publique. L’observation historique reste en base et les deux articles témoins restent visibles. Sur la prévisualisation, les 549 témoins de rapprochement, les 44 preuves gouvernementales, les 41 588 décisions JORF et les empreintes des retraits concordent avec le relevé précédent.

La série des 32 avis a été retrouvée dans le journal par l’ordre des soumissions, les versions de la consigne et du schéma, et le coût total de 1,200738 USD. Les annotations détaillées du premier essai n’étaient pas disponibles pour cet appariement. Les 31 autres avis ont été rejoués avec les mêmes entrées et paramètres. Les 31 réponses complètes ont été relues par paire en aveugle sur les passages autorisés. La consigne enrichie restitue dix désignations complètes de cabinet sur six avis et conserve les épisodes attestés. Elle écarte une proposition d’exercice insuffisamment étayée. Une citation de classification perd son contexte ministériel sur 2024-A-303. Les appariements comptent 109 positions pour la consigne 10 et 108 pour la nouvelle consigne. Les 426 citations des positions se résolvent. Le coût des 31 appels est de 1,132518 USD. PostgreSQL conserve les 31 lots de propositions à diffusion restreinte et zéro événement de projection.

La consigne 11 reprend la consigne évaluée pour les nouvelles lectures. Le schéma, le modèle et la version documentaire restent identiques. Une tentative de la consigne 10 engagée avant la bascule est récupérable sous sa clé d’origine et passe par le même contrôle d’admission, sans nouvel appel. Les rapprochements déjà publiés gardent leurs preuves et leurs retraits. [Contrat de lecture](../backend/Ingestion/MobilityDocumentReading.Contract.cs)

### Série difficile

Huit avis distincts de la cohorte représentative ont été sélectionnés à partir de leurs particularités documentaires. Les deux annotations, figées avant les appels, concordent sur 29 fonctions exercées et douze projets. Le lecteur 41 a retrouvé trois épisodes sur le périmètre commun. Responses a retrouvé 39 des 41 épisodes. Il a omis deux mandats municipaux et isolé en une position supplémentaire une mission déjà comprise dans la fonction. Il a aussi donné un statut ministériel erroné, confondu l’employeur prévu avec l’organisme porteur d’un fonds et attribué des dates individuelles quand la pièce ne donnait que les bornes d’une succession.

Les demandes contenaient 27 fragments littéraux. Les huit réponses sont complètes et donnent 40 positions privées. Quarante-huit des 51 repères proposés se résolvent dans leur fragment. Trente-sept positions ont au moins un repère résolu. Dans un essai annulé, le retrait du document de proposition de 2023-201 a effacé les six positions et la réponse brute, en conservant les sept autres réponses, leurs coûts et la publication du pilote. Le lot a pris 114,009 s, dont 14,119 s en médiane et 17,652 s au p95 par rang, pour 0,0098306 USD. Le journal parisien totalise 135 tentatives et 0,1292773 USD réglés, avec zéro réservation. [Mentions légales HATVP](https://www.hatvp.fr/mentions-legales/)

L’avis numérisé 2026-198 constitue une épreuve à part. La lecture visuelle confirme deux fonctions et un projet. Le connecteur PDF ne trouve aucun texte dans les quatre pages. En qualification, la même demande est passée de `transfer-pending` à `unreadable` après la correction. La tentative de reprise d’une ancienne réponse conserve l’issue d’entrée modifiée, vérifiée par un test. Aucun appel n’a été ajouté au journal et les images sont restées locales. Cette série ne couvre encore ni les avis sans constat ni les éditions multiples. Les relevés sont conservés dans `hatvp-difficult-p7-qualification.tar.gz`.

### Comparaison du modèle et de l’effort de raisonnement

Cinq avis difficiles totalisant 25 épisodes annotés reprennent leurs requêtes archivées de la consigne 7. Les 18 fragments autorisés, les 30 codes proposés, les consignes, le schéma strict et le plafond de 8 000 jetons de sortie sont identiques dans les quatre variantes. La comparaison fait varier le modèle et l’effort de raisonnement. La base conserve les réponses et observations privées. Les évaluateurs ont reçu les sorties sous des lettres réordonnées par avis. Une observation matériellement correcte conserve le titulaire, le rôle, la modalité, le rattachement établi et les dates à la précision d’origine. Les localisateurs sont décomptés séparément. [Cadre d’usage des avis HATVP](https://www.hatvp.fr/mentions-legales/)

| Modèle | Effort | Épisodes retrouvés sur 25 | Épisodes matériellement corrects sur 25 | Lignes supplémentaires | Positions avec une ancre résolue | Coût des cinq avis | Médiane CLI |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| GPT-6 Luna | `low` | 23 | 14 | 1 | 22/24 | 0,0059908 USD | 13,698 s |
| GPT-6 Luna | `high` | 15 | 11 | 1 | 15/16 | 0,0180053 USD | 37,210 s |
| GPT-6.2 Sol | `high` | 25 | 19 | 2 | 27/27 | 0,1941360 USD | 29,364 s |
| GPT-6.3 Astra | `high` | 25 | 20 | 4 | 29/29 | 0,4884640 USD | 16,441 s |

Luna `high` a consommé la totalité du plafond sur l’avis 2023-173 en jetons de raisonnement et a produit une réponse incomplète. Sur les quatre avis qu’il termine, il retrouve quinze épisodes et en décrit correctement onze. Pour les mêmes avis, Luna `low` en retrouve seize et en décrit correctement treize.

Sol et Astra ont tous deux retrouvé les mandats municipaux absents de Luna `low` dans l’avis 2024-36. Ils ont proposé un épisode ministériel supplémentaire dans l’avis 2022-135 en traitant la renomination comme une interruption de la fonction. Astra a un épisode matériellement correct de plus que Sol et deux lignes supplémentaires de plus. Son coût total représente 2,52 fois celui de Sol. Les tarifs et l’usage réel du projet sont distingués. [Tarifs Luna](https://developers.openai.com/api/docs/models/gpt-6-luna) · [Tarifs Sol](https://developers.openai.com/api/docs/models/gpt-6.2-sol) · [Tarifs Astra](https://developers.openai.com/api/docs/models/gpt-6.3-astra)

Les quinze appels supplémentaires coûtent 0,7006053 USD. Les latences historiques de Luna `low` viennent d’un parcours en série. Les autres variantes ont été lancées par lots de cinq avis. Les observations des 19 réponses complètes ont zéro publication et zéro événement de projection. Le corpus sélectionne des difficultés déjà observées. Les résultats décrivent ce corpus de qualification et ne suffisent pas à généraliser un nouveau modèle.

Un essai séparé réutilise la requête Luna `high` sur l’avis 2023-173 avec un plafond de 16 000 jetons. L’API termine avec 10 907 jetons de sortie dont 8 722 de raisonnement. La réponse contient les sept épisodes identifiables et une ligne supplémentaire, qui isole la mission financière du rôle commun. Deux bornes d’une succession restent attribuées à des postes individuels. L’appel prend 67,415 s et coûte 0,0059731 USD. Le journal parisien totalise 151 tentatives, 0,8358557 USD réglés et zéro réservation. Les contrôles et les notes d’évaluation sont conservés dans `hatvp-model-effort-qualification.tar.gz`.

Terra `high` a reçu les mêmes cinq entrées sans champ `max_output_tokens`. La réservation tient compte de la limite native du modèle et du budget parisien de 10 USD. Un évaluateur a relu ensemble les sorties de Terra et de Sol sous des lettres réordonnées par avis. Le jugement tient compte des faits lisibles dans les extraits cités. [Tarifs et limites de Terra](https://developers.openai.com/api/docs/models/gpt-6.1-terra)

| Modèle | Épisodes retrouvés sur 25 | Épisodes matériellement corrects sur 25 | Lignes supplémentaires | Positions avec une ancre résolue | Coût des cinq avis | Médiane CLI |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| GPT-6.1 Terra `high` | 20 | 18 | 0 | 20/20 | 0,1019330 USD | 37,066 s |
| GPT-6.2 Sol `high` | 25 | 19 | 2 | 27/27 | 0,1941360 USD | 29,364 s |

L’API a terminé les cinq demandes Terra. Sur l’avis 2024-446, sa réponse structurée se déclare incomplète et laisse quatre épisodes sans observation. Terra a aussi omis la fonction exercée au sein du groupe Réalités. Dans l’avis 2022-135, il conserve une seule période ministérielle et le statut à la date de l’avis. Dans l’avis 2025-100, les citations portent deux modalités professionnelles absentes des champs typés. Terra a produit au plus 4 720 jetons de sortie par avis. Les observations Terra sont en base privée avec zéro observation publique et zéro événement de projection.

Un nouvel appel Terra `xhigh` sur l’avis 2024-446 a rendu la même réponse vide. Terra signale un passage manquant entre deux extraits. Il a utilisé 3 222 jetons de sortie, dont 3 165 de raisonnement, en 46,404 s pour 0,0213080 USD. Les six appels Terra coûtent 0,1232410 USD. Le journal parisien totalise 157 tentatives, 0,9590967 USD réglés et zéro réservation à leur issue. Les relevés et l’évaluation sont conservés dans `hatvp-terra-effort-qualification.tar.gz`.

### Référentiel PostgreSQL des types de fonctions

`ingestion.position_type` contient les codes, les libellés, leur clé normalisée et leur origine. La migration reprend les types des observations historiques et initialise le vocabulaire commun. Les nouvelles requêtes Responses joignent les codes et les libellés du référentiel au document. Le schéma demande un code existant ou un nouveau libellé générique. PostgreSQL réutilise le type si le libellé normalisé existe déjà. Toute création et sa première observation sont enregistrées dans la même transaction. Une proposition de type disparaît du référentiel lorsque sa dernière observation est effacée. Les réponses déjà conservées se rejouent avec leur demande d’origine.

Si une réponse sélectionne un type retiré entre son envoi et son enregistrement, le worker reprend le libellé archivé dans la requête. La nouvelle observation peut réintroduire le type sous le même code. Un test PostgreSQL vérifie ce cas, le retrait du nouvel appui et la conservation du code choisi lorsque deux codes déjà présents ont des libellés équivalents. Pour les autres catégorisations ouvertes par OpenAI, le même contrat s’applique au référentiel métier correspondant. Les requêtes archivent les options proposées, et les observations référencent les options choisies ou créées.

Le rejeu sans clé de l’avis 2022-280 après la migration 311 a conservé son lot de propositions, les dix-sept tentatives et les 0,0232957 USD déjà réglés. Un nouvel essai ciblé du même avis a transmis les six types alors présents dans la base. OpenAI a classé les deux fonctions de secrétaire d’État dans `ministerial_office` et a proposé « Activité professionnelle de formation et de conseil » pour le projet. Ce libellé est entré dans le référentiel et l’observation canonique du projet référence son code. Les deux fonctions sont restées des fonctions terminées et le projet a conservé le statut `planned`. Ce nouvel appel a coûté 0,0013324 USD. Il vérifie le changement de référentiel sur un dossier connu.

Après la migration 312, le retrait direct du document de proposition a effacé son contenu brut, son lot d’observations et le type proposé, dont ce lot portait le dernier appui. L’autre tentative de l’avis et les cinq observations du lot historique du pilote ont été conservées. Le contrôle a annulé sa transaction. Un test PostgreSQL vérifie aussi la conservation d’un type lorsqu’une autre observation le référence, puis son effacement au dernier retrait. Les accents, la casse et les séparateurs sont normalisés de la même façon pour les imports et les propositions. Un second test vérifie le rejeu sans appel d’une réponse existante lorsque le catalogue est devenu trop volumineux pour une nouvelle requête.

Le schéma 5 exprime le choix dans deux variantes complètes de la position. La requête réelle contenait le type ajouté et a été acceptée. La génération a répété des observations d’organisation jusqu’à la limite de sortie de 5 000 jetons. Cette réponse incomplète reste disponible dans le journal brut, avec son coût de 0,0031819 USD.

Le schéma 6 imbrique le choix entre code et libellé dans une seule structure de position. Sur l’avis 2022-280, OpenAI a terminé en 1 434 jetons de sortie et a utilisé les codes du référentiel pour les deux fonctions ministérielles et le projet. Le code du projet correspond au type proposé et créé lors de l’essai précédent. L’appel a coûté 0,001369 USD. Sur la base isolée, la demande a été réarmée après les essais successifs. Le rejeu sans clé a renvoyé `openai-captured` et conservé le lot `df6cc5c1-97ca-48a8-aa44-54d73c9e9d1b`. Le journal reste à vingt tentatives et 0,0291790 USD réglés, avec zéro réservation. Les onze lots de propositions ont zéro observation publique et zéro événement de projection.

Un retrait successif des deux lots qui attestent le type proposé a conservé le type et le contenu du lot restant au premier retrait. Le second retrait a effacé les deux contenus et le type. Le pilotage budgétaire a conservé les deux coûts, et les cinq observations et l’événement du lot historique du pilote ont été vérifiés. Ce contrôle a annulé sa transaction.

La troisième vague a transmis de dix à onze options selon le contenu du référentiel au moment de la demande. Sur les douze requêtes archivées, onze ont réutilisé au moins un code d’origine OpenAI déjà présent dans leur catalogue, pour treize fonctions ou projets. Le référentiel de qualification contenait alors six types initiaux et cinq types proposés. L’intitulé exact de la fonction et les dates restent dans les observations, indépendamment du type réutilisé.

La campagne des 40 avis réservés a envoyé de 17 à 29 options. Elle a ajouté treize types et réutilisé un code d’origine OpenAI dans 51 positions réparties sur 38 avis. Parmi eux, six avis ont réutilisé un type créé plus tôt dans cette même campagne. Le référentiel final contient 30 types, dont six types initiaux et 24 propositions OpenAI. Toutes les positions de la campagne référencent un type présent dans le référentiel.

### Première calibration Decisions sur le vocabulaire professionnel

La commande `queue-concept-decision` inscrit une paire revue de descriptions professionnelles anonymes dans la file PostgreSQL de qualification. Les deux orientations produisent la même clé. Le worker réserve le coût maximal dans le journal parisien partagé avec Responses. La table `knowledge.concept_decision_question` conserve le résultat typé et son lien avec la tentative, la réponse brute et l’usage. La qualification de vocabulaire laisse l’autorité de rapprochement à la preuve documentaire. [Référence Decisions](https://developers.openai.com/api/reference/resources/decisions/methods/create)

| Exemple de calibration | Annotation | Probabilité retournée |
| --- | --- | ---: |
| DRH et directeur des ressources humaines | Équivalent | 0,46 |
| Deux formulations d’un poste de relations presse | Équivalent | 0,99 |
| Directeur de cabinet et directeur adjoint | Différent | 0,16 |
| Membre et président d’un conseil d’administration | Différent | 0,00 |
| Responsable de pôle et chef de pôle sans missions renseignées | Indéterminé | 0,48 |
| Sigle DA sans développement attesté et directeur adjoint | Indéterminé | 0,13 |

Les six réponses ont été conservées sous forme brute et typée pour 0,0001924 USD. Le transfert s’est limité à ces paires de concepts professionnels. Le rejeu sans clé de la paire « DRH » a repris le jugement existant. Le journal partagé de qualification reste à trente-deux appels et 0,0387216 USD, avec zéro réservation restante. Un test PostgreSQL a vérifié le report à budget épuisé, la reprise le jour même après libération de crédit, le rejeu après expiration du bail et le réarmement explicite après un refus d’accès.

Sur 18 nouvelles paires de descriptions anonymes, les deux annotations indépendantes concordent sur six équivalences, six différences et six cas indéterminés. L’interprétation des scores testée en calibration a donné cinq équivalences et six différences correctes. Une équivalence est restée en suspens. Quatre cas indéterminés sont restés ouverts et le jugement a conclu à tort à une différence sur deux paires. Il reste consultatif pour ces rapprochements.

Les dix-huit appels ont coûté 0,0005972 USD et pris 1,564 s en médiane, commande comprise. Les deux orientations de la première paire ont donné la même clé. Le rejeu sans clé a conservé la requête, la réponse, la tentative et le coût. À cet instant, le journal partagé comptait 127 tentatives, 0,1194467 USD réglés et zéro réservation. Les contrôles portent sur l’équivalence de vocabulaire à candidats constants. La comparaison de bout en bout avec décisions documentaires reste ouverte. Les entrées, annotations et mesures sont conservées dans `concept-decisions-qualification.tar.gz`.

Sur le corpus intégral, six paires avis HATVP–nomination portent un rejet ouvert de la preuve de cabinet signée. Le contrôle par la requête des candidats et la règle nominative en vigueur retrouve une seule paire dont l’écart d’intitulé suffit à expliquer le rejet. Dans cette paire, le titulaire, le cabinet, la date d’effet et les pièces de signature concordent. Les cinq autres objections documentaires persistent lorsqu’on réutilise localement l’intitulé de l’acte.

La question Decisions a porté sur « conseillère chargée des relations avec le Parlement » et « conseillère politique en charge des relations avec le Parlement », avec la mission et le périmètre génériques du cabinet ministériel. Les noms propres, les dates et les références du dossier sont restés dans PostgreSQL. Luna a donné une probabilité de 0,87 pour 0,0000347 USD. Les deux ordres et le rejeu sans clé retrouvent la même clé et la même tentative. Le résultat reste une proposition sémantique. Le registre conserve le motif de rejet et aucune arête publique n’est créée. Le journal parisien compte 3,630442 USD réglés et zéro réservation.

La règle nominative distingue désormais l’écart d’intitulé après validation du cabinet signé. La migration 369 réinscrit les dossiers dont le rejet générique est encore ouvert dans la file de réexamen existante. Dans une transaction annulée sur le corpus complet, la migration a ciblé cinq dossiers et conservé les autres entrées de la file. Le réexamen a enregistré un seul motif d’ambiguïté d’intitulé et conservé les cinq rejets documentaires ainsi que l’empreinte des preuves nominatives publiques.

## Lot 3 — Préparation des candidats sur corpus complet

Le journal et la trace d’origine attestent une expiration dans la résolution nominale lors du rejeu du stock JORF. Une copie isolée sur couche d’écriture en mémoire a confirmé une révision 9 publiée et la présence des lots 9 et 10. Les files de réexamen observées dans cet état étaient vides. Les 7 457 réexamens du journal historique demandent donc une reproduction spécifique.

L’essai `EXPLAIN (ANALYZE, BUFFERS)` sur la branche de recherche par citation avec 64 identités a atteint la limite mémoire de 2 Gio du conteneur avant de produire un plan. Les écritures dans la couche de copie empêchent d’attribuer cette consommation au nœud SQL. Ce premier essai a laissé indéterminé le nœud dominant du plan.

Une seconde copie a confirmé les 1 887 836 observations, les 813 lots et un reçu pour JORF 9. JORF 10 est présent sans reçu. Sur cette copie, arrêtée à la migration 264, l’union des candidats de citation et de date retrouve 7 457 identités. La file introduite par la migration 278 n’y existe pas.

Après actualisation des statistiques, la préparation sur quatre identités ayant une référence JORF a pris 5,54 s. Le plan faisait passer 40 413 décisions par identité avant de résoudre la citation et examinait environ 155 000 positions avant de restreindre le périmètre. La variante applique les clés de citation et de position avant les vérifications de visibilité. Elle a pris 76,8 ms. `EXCEPT ALL` dans les deux sens donne trois lignes de citation de chaque côté et zéro différence. Les lectures partagées ont baissé de 66 415 à 165 blocs et la variante a évité les 16 743 blocs temporaires du plan initial. Sur quatre autres identités, la branche datée de référence a produit sept candidats en 2,53 s.

La migration 308 applique cette correction à la fonction active. Les 306 scripts de migration ont été appliqués sur une base PostgreSQL 18.7 vide. Sur la copie du corpus, l’appel complet de la fonction sur les quatre identités de l’échantillon citation est passé de 15,24 s à 0,64 s. Les comparaisons `EXCEPT ALL` dans les deux sens n’ont relevé aucune différence sur les groupes citation, date et cessation. Avec un budget de 1, les quatre débordements et les cinq observations bloquées sont identiques. Dans ce dernier essai les deux appels partagent la transaction, qui conserve les premières inscriptions. Le retrait d’un article JORF et le retrait d’une observation ont écarté les mêmes décisions avant et après.

Les requêtes et les plans sont conservés dans `nominal-sample-plans.tar.gz`. Les comparaisons de la fonction et des retraits sont conservées dans `nominal-308-verification.tar.gz`. [Migration 308](../backend/Canonical/Migrations/308_bound_nominal_candidate_visibility_lookups.sql)

### Projection du stock intégral

Sur une copie issue du même corpus, la CLI du binaire `215d624` a appliqué les migrations et retrouvé les 813 lots et 1 887 836 observations. `retry-outbox` a remis en file JORF 10. PostgreSQL a enregistré le reçu `canonical_identity` de génération 1 le 11 décembre 2026 à 16 h 30 min 47 s, heure de Paris, soit 123,335 s après la publication RabbitMQ. Les 40 413 décisions de la révision 10 sont visibles. Les quinze rapprochements de carrière restent confirmés avec les mêmes paires d’observations. L’API a renvoyé la preuve d’un article. Les retraits d’un article et d’une observation ont masqué les deux décisions ciblées en conservant les observations. La troisième décision de contrôle est restée visible. Le broker et le worker partagent une boucle locale isolée avec la collecte et l’enrichissement externe désactivés.

### Reprise du stock JORF dans le corpus de prévisualisation

Le corpus de prévisualisation avait encore l’événement JORF 10 accepté et publié, sans reçu de projection. Le binaire Release de `f421813` a rejoué l’événement `e1dee387-fb46-8cb3-a58e-f3bb5287e530` sur une copie intégrale, par `retry-outbox`, RabbitMQ et le worker. Le reçu `canonical_identity` de génération 1 rend visibles 40 413 décisions de la révision 10 avec identifiant d’article et localisateur. Le nombre de tentatives d’analyse reste à 104.

Les 85 rapprochements nominatifs ont gardé leurs identités, leurs observations d’appui et leurs repères JORF. Un rapprochement nominatif supplémentaire et 22 preuves de décision gouvernementale deviennent visibles. Les quinze rapprochements de carrière restent confirmés pour les mêmes paires d’identités et retrouvent une preuve publique. Le changement de révision réassocie les observations JORF aux mêmes clés, articles, localisateurs et empreintes. Trois preuves d’audition reprennent le localisateur déjà complété dans les révisions parlementaires plus récentes. Les 447 preuves d’identité de l’Assemblée et les 203 preuves du registre des rapprochements d’affiliation gardent leurs empreintes. Le retrait de l’article `JORFARTI000046049967` sur la copie masque un rapprochement de carrière et conserve à l’identique les quatorze autres.

La prévisualisation a rejoué le même événement. Le reçu de génération 1 a été observé 77,3 s après le réarmement. Les 40 413 décisions sont visibles et aucun événement d’observation n’est en attente, en échec ou publié sans reçu. L’API publique restitue les quinze liens et leurs 136 pièces. La fiche de Célia Agostini et l’annuaire répondent en HTTP 200.

### Réexamens nominatifs historiques

La migration 278 a reproduit la file des 7 457 identités. Au premier arrêt de qualification, 384 réexamens étaient terminés, aucun en échec et 7 073 immédiatement éligibles sans tentative. Le débit mesuré aux réglages d’origine était de 29 à 30 identités par minute tant que les files nominale et de citations d’avis avançaient ensemble.

Le journal du worker attribue au stage nominal une médiane de 11,863 s sur six lots et à la sélection des citations d’avis de 15,436 à 15,739 s sur cinq passages. Le plan de cette seconde file a consacré 18,478 s sur 19,740 s à 46 évaluations de la fonction de preuve de l’avis cité. Sur deux groupes de seize identités, le rafraîchissement des statistiques de `pg_temp.nominal_affected_claimant` a ramené le stage de 11,675–12,229 s à 0,672–0,855 s. Les preuves obtenues sont identiques et aucun débordement n’a été observé. L’application actualise désormais ces statistiques avant la préparation des candidats. Le rapport et les preuves de la première reprise intégrale sont conservés dans `nominal-full-replay.tar.gz`.

Après épuisement de la file des citations d’avis, un échantillonnage de l’activité PostgreSQL a compté 103 passages dans la lecture des citations, 44 dans celle des nominations datées et 27 dans le stage de préparation. La jointure sur les noms documentaires balayait 154 718 positions projetées pour chacune des deux lectures. Le commit `252323c` applique la clé d’observation avant cette jointure. Sur seize identités déjà réexaminées, les médianes d’exécution PostgreSQL passent de 2 146 à 39 ms pour les citations et fins de fonctions et de 2 574 à 990 ms pour les nominations datées. `EXCEPT ALL` dans les deux sens donne zéro divergence sur les douze et sept lignes respectives. Les plans et les requêtes sont conservés dans `nominal-read-plans.tar.gz`.

La reprise du worker avec le commit `252323c` a conservé les 2 240 réexamens déjà terminés, zéro échec et les 5 217 demandes restantes. La collecte et l’enrichissement externe sont restés désactivés dans le réseau de qualification.

Le relevé final du 11 décembre 2026 à 17 h 12, heure de Paris, compte 7 457 réexamens terminés en une tentative chacun, zéro échec et aucune demande nominale ou de citation restante. Les quinze rapprochements de carrière conservent leurs paires d’observations et leurs quinze preuves. Les 40 413 décisions JORF publiées en révision 10 ont toutes un repère de preuve et un identifiant d’article. Sur cet état final, le retrait d’un article et celui d’une observation ont masqué les deux décisions ciblées en conservant les observations sources. La décision de contrôle est restée visible. Les requêtes et relevés finaux sont conservés dans `nominal-final-rechecks.tar.gz`.

Sur la base de prévisualisation, 5 106 des 7 457 dossiers restaient éligibles au réexamen. Sur un lot de 16 dossiers, PostgreSQL compile 900 fonctions et exécute la présélection en 5,20 s. Sans JIT, l’exécution prend 54 ms. Sur les 7 457 dossiers, les deux réglages produisent les mêmes 896 lignes de preuve, doublons compris, dans le même instantané. Le relevé mesure 11,93 s avec JIT et 6,48 s sans JIT. La migration 382 applique ce réglage à la seule fonction de préparation des candidats. [Migration 382](../backend/Canonical/Migrations/382_skip_jit_for_nominal_candidate_selection.sql)

Le rejeu sur la base de prévisualisation termine les 7 457 dossiers en une tentative chacun, avec zéro échec et zéro dossier restant. Le registre distingue un écart d’intitulé et cinq rejets documentaires pour les six dossiers de cabinet signés. Le jugement archivé demeure consultatif. Le rejeu local ne crée aucune transition d’identité et conserve les 70 641 demandes d’enrichissement et les 841 tentatives d’analyse. Les empreintes des 549 témoins de rapprochement, des 44 preuves gouvernementales et des retraits concordent avant et après le rejeu. Les 41 588 décisions JORF restent présentes. Les 66 tests ciblés couvrent notamment les nominations datées, les citations et les retraits associés.

### Index commun et deux nominations qualifiées

Les migrations 314 et 315 alimentent les clés de recherche depuis les nominations publiques projetées, avec les dates et références de l’acte. Le registre conserve l’observation qui soutient chaque entrée. La sélection parcourt les représentants distincts par clé indexée et s’arrête au vingt et unième représentant dans l’ensemble des blocs. Le test PostgreSQL couvre mille attestations d’une même cible, les blocs recouvrants, l’exclusion de la mention elle-même, l’isolation des périmètres et le retour de vingt et une à vingt cibles après retrait.

La copie locale du corpus contient 40 413 décisions projetées. La construction de l’index y a trouvé 11 361 nominations publiques et 45 442 entrées de recherche après ajout de la clé composée texte et article. Les deux avis déjà rapprochés sans renvoi commun retrouvent leur seule nomination attendue par le nom et le jour. L’avis 2021-176 retrouve l’article `JORFARTI000039025449` par le jour de signature, et l’avis 2024-8 retrouve `JORFARTI000046040512` par le jour d’effet. Les deux liens confirmés et leurs observations sont présents dans le registre historique. [Avis 2021-176](https://www.hatvp.fr/wordpress/wp-content/uploads/2022/06/2021-176-Jean-Paul-Delevoye.pdf) · [Avis 2024-8](https://www.hatvp.fr/wordpress/wp-content/uploads/2024/03/2024-8-Romain-Charvet.pdf)

Le retrait de l’article complémentaire du premier décret fait perdre l’attestation de signature complète et laisse sa nomination consultable. Le retrait de l’article principal, traité par la projection applicative, retire la candidature de l’index et le lien public. L’observation historique et l’autre rapprochement confirmé subsistent. Deux essais supplémentaires contrôlent la fenêtre avant projection. L’acceptation d’un retrait fournisseur et l’avancement d’une édition de portée ont chacun retiré l’ancienne candidature dès l’écriture d’ingestion, tandis que la ligne projetée existait encore. Une clé combinant l’article avec un autre texte donne zéro candidat. Après annulation des essais, la copie restitue les 40 413 décisions publiques, les quinze rapprochements de carrière et leurs quinze preuves. Le registre existant reste le support de l’arbitrage et de la publication pendant la comparaison. Les relevés sont conservés dans `reconciliation-appointments-qualification.tar.gz`.

### Sélection commune dans le stage d’arbitrage

Sur le corpus complet de qualification, la comparaison des candidatures de nomination a retrouvé les 45 paires datées et les 702 paires par référence de la branche historique. Les 86 paires confirmées qui appartiennent à ce périmètre figurent des deux côtés. Les migrations 316 et 317 permettent d’essayer la sélection commune des nominations datées dans le même arbitre, avec `SET LOCAL demotrack.qualification_appointment_index = 'on'`. La sélection habituelle reste active par défaut pour toutes les branches.

La comparaison du stage sur 45 titulaires retrouve 45 lignes identiques. Les deux rapprochements HATVP–JORF déjà qualifiés conservent leurs preuves et leurs liens dans le rejeu C#. Le retrait de l’article complémentaire dans le mode commun écarte le lien public dépendant de la date de signature. La nomination principale reste visible, ainsi que l’observation historique et le rapprochement de contrôle.

Un essai transactionnel a porté à 21 le nombre de cibles d’un bloc. Le report de la candidature et celui du dossier concurrent enregistrent tous deux le budget de 20. Le passage de 21 à 20 ferme les deux reports. Aucun de ces essais ne consomme d’appel OpenAI. Les relevés sont conservés dans `shared-nomination-qualification.tar.gz`.

La migration 318 applique en qualification une recherche unique par observation pour les nominations datées et citées. Elle conserve les citations originales pour l’arbitre, y compris les alias composés, et vérifie l’éligibilité de la nomination avant de compter son représentant. Les cessations gardent leur contrôle historique de contradiction et leur plafond de stage. Un texte, son article, un alias de l’article et la date de signature retrouvent la même nomination. Vingt articles postérieurs à l’observation sont écartés avant le décompte. Vingt et une nominations réparties entre un bloc de date et un bloc de référence créent un seul report au plafond de 20. Le retrait d’une cible lève ce report.

Sur les 7 457 titulaires de la copie du corpus, les deux modes préparent les mêmes 802 lignes, dont 45 paires datées et 703 triplets de citation. Les 86 rapprochements confirmés de ce périmètre sont présents dans les deux modes. L’arbitre C# a retrouvé les preuves des deux rapprochements datés HATVP–JORF et d’un rapprochement DILA–JORF par citation. Deux retraits isolés ont écarté la preuve datée dépendante de l’article complémentaire et celle du lien cité dépendante de l’article explicitement référencé.

Le stage commun est passé de 63,70 s à 22,87 s après report des filtres dans la recherche indexée et intégration de la lecture dans la requête du stage. Le chemin historique prend 17,69 s sur la même comparaison. Le mode commun reste limité à la qualification. Les rapports et scripts sont conservés dans `shared-nomination-citations-qualification.tar.gz`.

La migration 319 écarte en qualification les entrées dont aucune décision projetée du même nom ni aucune clé exacte ne permet une candidature. Les contrôles de visibilité et de preuve passent de 7 474 à 2 696 entrées. Deux comparaisons sur le même état font passer le stage indexé de 25,21 à 10,75 s et de 23,75 à 9,28 s. Le chemin historique prend 14,77 et 15,35 s dans ces essais. Les 802 lignes sont identiques dans les deux sens, doublons compris, et les 86 rapprochements confirmés du corpus sont retrouvés. Le test ciblé conserve les alias, écarte les décisions postérieures avant le décompte et ouvre puis ferme le report au passage du seuil de 20. Le rejeu C# retrouve les preuves HATVP–JORF et DILA–JORF et les retraits ciblés les révoquent comme prévu. Le mode par défaut reste celui du parcours historique. Les plans et rapports sont conservés dans `nominal-prefilter-qualification.tar.gz`. [Migration 319](../backend/Canonical/Migrations/319_prefilter_nominal_candidate_inputs.sql)

La migration 340 active le sélecteur indexé des nominations par défaut. Elle retire le commutateur de qualification et les branches de nomination remplacées. La définition active passe de 257 à 247 lignes telles que restituées par PostgreSQL. Sur la copie intégrale, les 7 457 titulaires donnent les mêmes 802 lignes, doublons compris, et les mêmes 86 rapprochements confirmés. La préparation prend 10,73 s avec le nouveau chemin, contre 19,51 s avec l’ancien dans cette comparaison.

La bascule met en file les dossiers existants susceptibles de dépasser le plafond de 20 nominations. Le rejeu C# part d’une décision encore confirmée avec 21 candidats dans l’ancien mode. Après migration et réexamen, sa preuve publique disparaît et le dossier entre en report. Le retrait d’une candidature ferme le report et rétablit la décision et sa preuve. Dans deux essais séparés, le retrait de l’article complémentaire masque le lien HATVP–JORF et conserve la nomination principale, et le retrait de l’article cité masque le lien DILA–JORF. L’application de la migration par la CLI conserve l’empreinte des 86 preuves publiques du stock. Aucun nom du stock de qualification ne nécessite un réexamen au nouveau plafond. Les 64 tests ciblés passent. Les relevés sont conservés dans `nominal-340-cutover-qualification.tar.gz`. [Migration 340](../backend/Canonical/Migrations/340_activate_nominal_appointment_selection.sql)

### Mandats régionaux

Sur les éditions archivées du RNE et de la région Île-de-France, 1 749 référents et 209 mentions sont éligibles à la comparaison. Le prototype SQL indexé retrouve à l’identique les 182 paires et leurs faits issus de la règle en place. Dix-sept couples de mandats avec des dates de début distinctes restent écartés. Un test retient les noms et prénoms comme deux preuves séparées. Des fins incompatibles conservent le rapprochement d’identité et interdisent la consolidation du mandat.

Le prototype écarte une paire après retrait de l’une ou l’autre observation, y compris si l’index contient encore la clé. Les requêtes SQL et leurs relevés sont conservés dans `regional-mandate-candidate-qualification.tar.gz`.

Le parcours applicatif a réexécuté `OfficialPositionAffiliationRule.RefreshPublicationAsync` avec les événements archivés du RNE et de l’Île-de-France. Les deux sélecteurs retrouvent à l’identique les 191 décisions d’affiliation confirmées et les 182 faits datés publics. La session C# du graphe retourne les mêmes deux preuves sur l’arête `579402`. La suppression de la clé de ce mandat dans l’index a démontré que le parcours expérimental interroge bien l’index.

Le retrait de chaque observation par `RefreshWithdrawalsAsync` révoque la décision d’identité et le fait corroboré et journalise les preuves précédentes. Le retrait de la preuve régionale laisse l’arête `579402` consultable avec sa seule preuve RNE. Le retrait de cette preuve RNE dans l’essai séparé masque l’arête. L’annulation restaure les deux preuves et les états de départ. Ce premier prototype utilisait une lecture de secours au débordement. La reproduction applicative est conservée dans `regional-mandate-application-qualification.tar.gz`.

Les migrations 320 et 321 reprennent cette qualification. L’index commun distingue les preuves de référence et les mentions. Sa clé conserve séparément prénom et nom, code INSEE régional, intitulé et jour de début. La projection recalcule les clés de l’édition courante dans son périmètre, sous le verrou existant. Un retrait recherche une seule fois les positions affectées. Cette sélection sert à retirer les clés sans preuve active et à réexaminer les liens enregistrés.

La comparaison SQL sur le corpus complet retrouve les mêmes 182 couples d’observations et d’identités. Avec 22 personnes admissibles dans un même bloc, la présélection s’arrête au 21ᵉ représentant et le sélecteur émet zéro paire. Après deux retraits, il émet vingt paires, avant même le nettoyage des clés. Les contrôles écartent les copies du même document, les observations de même source, les preuves restreintes et les représentants périmés avant de compter les candidats.

Dans le sens inverse, une référence a 21 mentions plausibles dans son périmètre et une autre référence n’en a qu’une. Même en filtrant la recherche sur cette seconde référence, le sélecteur suspend le périmètre en concurrence. Après deux retraits, la seconde référence redevient éligible. La sélection bornée est disponible pour qualification. L’arbitrage actif utilise encore le parcours historique. L’enregistrement et la réactivation ciblée des reports, les éditions concurrentes et le rejeu complet de la CLI restent à qualifier.

La réexécution des événements RNE et Île-de-France par la méthode de publication C# restaure chaque entrée d’index que l’essai a supprimée. Les deux modes conservent les 191 décisions d’affiliation confirmées et les 182 faits datés publics. Le retrait de chaque observation du lien témoin efface uniquement son entrée. Les effets sur le graphe et les preuves inscrites dans le journal sont identiques dans les deux modes. L’annulation restitue le corpus, le schéma et les séquences du journal. Les scripts et relevés sont conservés dans `regional-mandate-index-lifecycle-qualification.tar.gz`.

Les migrations 322 à 324 enregistrent le report d’un bloc régional par périmètre de concurrence. Une entrée de mention modifiée transmet son périmètre. Une référence modifiée peut concerner plusieurs périmètres. Le sélecteur vérifie le plafond avant de lire les preuves des mentions. L’ouverture et la fermeture du report réexaminent les décisions qui peuvent partager un titulaire dans le même périmètre ou une extrémité en concurrence inverse.

Le rejeu C# a reproduit quatre confirmations à tort avec le sélecteur précédent. Pour chacun des deux sens de concurrence, il a testé un lien déjà confirmé et un lien à établir. Le second mandat partageait l’un des titulaires avec un bloc de 21 candidats. Après correction, les quatre décisions restent ambiguës et donnent zéro preuve de lien public et zéro fait daté public. Le lien témoin d’un autre périmètre conserve sa décision et sa preuve.

Sur l’archive, les 182 paires régionales et les 191 résultats du sélecteur complet concordent avec les résultats historiques. Dans le test de débordement, l’ouverture à 22 candidats relance les 21 titulaires qui ont déjà une décision concurrente. La republication et le premier retrait laissent le report ouvert. Le second retrait ramène la liste à 20, ferme le report et relance exactement ces 20 titulaires une fois. Le retrait d’une mention laisse le rapport témoin d’un autre périmètre du même bloc intact. Le rollback restitue les preuves, les faits et les journaux. Les relevés sont conservés dans `regional-mandate-competition-qualification.tar.gz`.

L’initialisation explicite des reports du stock utilise la file d’affiliation existante. Sur la série de débordement, elle met 21 titulaires en file au premier passage. La répétition garde le même report et ajoute zéro demande. Après deux retraits effectués en mode historique, une nouvelle initialisation ferme le report devenu obsolète et relance les 20 titulaires encore éligibles.

Une attestation d’identité indépendante ajoutée dans un essai PostgreSQL fait passer un bloc de 21 à 20 représentants. Le report se ferme et l’arbitrage est relancé pour les 21 candidats documentaires. Le retrait de l’attestation ramène le bloc à 21 représentants et rouvre le report alors que le lien projeté est encore présent. Les 1 957 lignes de l’index régional et les 22 entrées de documents de mandat gardent leur empreinte dans cet essai. Les preuves synthétiques du contrôle distinguent aussi un cycle, qui laisse deux titulaires séparés, et un lien de mandat, qui reste écarté du calcul des représentants indépendants. Les relevés et le contrôle de restauration sont conservés dans `regional-independent-proof-qualification.tar.gz`.

La migration 331 rend la présélection bornée active pour les mandats régionaux et retire le commutateur de qualification. Sur la copie d’archive, la comparaison dans les deux sens retrouve les 191 candidatures et les 182 faits datés à l’identique. La lecture exhaustive des candidatures prend 1,396 s, contre 0,791 s pour l’ancien sélecteur sur ce relevé. La lecture des faits datés prend 0,851 s, contre 0,946 s.

Dans le scénario de bascule avec 22 références admissibles, l’initialisation ouvre le report et met 21 titulaires en file. La preuve du rapprochement et le fait corroboré sont masqués tant que le report est ouvert. L’arête conserve sa preuve directe RNE. Deux retraits ferment le même report et rendent 20 paires évaluables. Les preuves de l’ancienne décision restent masquées tant qu’elle attend son réexamen et qu’un rival demeure. L’annulation de l’essai restitue les 182 faits datés et les 11 retraits d’origine. [Migration 331](../backend/Canonical/Migrations/331_activate_regional_mandate_selection.sql)

Le rejeu par le service C# retire la confirmation initiale, traite les retraits des 21 références concurrentes et confirme de nouveau la seule paire restante. La file est consommée et les deux preuves documentaires d’origine redeviennent publiques.

Après application de la migration par la CLI, les reconstructions RNE et Île-de-France se terminent avec le code de sortie 0. Le relevé PostgreSQL montre les deux sessions actives et l’attente sur le verrou d’identité. Les empreintes restent identiques pour les 191 décisions confirmées, les 191 preuves d’affiliation publiques, les 182 faits datés, les 11 retraits et l’index régional. Les deux jeux d’éditions conservent leurs reçus. Ces contrôles utilisent une copie isolée sans appel OpenAI. Les relevés et scripts sont conservés dans `regional-mandate-cutover-qualification.tar.gz`.

### Résolution des citations nominatives d’avis HATVP

Le corpus de prévisualisation contient 46 sujets projetés pour les avis de mobilité et une citation nominative publiable. Dans le plan initial, PostgreSQL vérifie les 46 sujets et 803 entrées du catalogue avant de retrouver la paire. La migration 367 sélectionne d’abord la référence publiée et le sujet de même nom. Ce plan vérifie une seule entrée du catalogue et les deux sujets de la paire. Sur deux lectures réchauffées dans la même session PostgreSQL, le temps passe de 9,634 s à 455 ms. Le rafraîchissement lit la vue une seule fois et reprend tous les candidats d’un titulaire affecté, y compris ceux d’un autre périmètre.

La comparaison dans les deux sens retrouve la citation de l’avis 2023-232 par l’avis 2025-A-167, avec le même ancrage et les mêmes identifiants de preuve. Les retraits du PDF puis de l’observation nominative, testés séparément sur la copie intégrale, masquent la citation avec les deux versions de la vue. Après installation de la migration, un retrait par la CLI révoque la confirmation enregistrée. Les preuves d’identité de l’Assemblée et les tentatives d’analyse gardent leurs empreintes. La migration est appliquée à la prévisualisation. La citation publique et ses deux identifiants de preuve concordent, et la requête retrouve son candidat en 593 ms côté client. [Migration 367](../backend/Canonical/Migrations/367_bound_named_document_citation_proof_selection.sql)

### Retrait des surcharges historiques du rapprochement documentaire

La migration 377 retire les trois surcharges SQL à cinq, six et sept paramètres de `stage_lobbying_career_candidates`. Le projecteur de prévisualisation et la base de départ `8dcd189` appellent déjà la signature à huit paramètres. L’inspection des vues, des fonctions et des dépendances PostgreSQL retrouve seulement une chaîne de délégation entre les signatures retirées. Les trois tests PostgreSQL ciblés couvrent la mise en place du schéma, la publication, la concurrence et les retraits.

La CLI a appliqué la migration sur la prévisualisation. La définition conservée, les 15 preuves publiques des liens de carrière et les 24 retraits enregistrés gardent leurs empreintes. Les contrôles retrouvent aussi les 549 éléments témoins de rapprochement, les 44 lignes de preuve gouvernementales et les 41 588 décisions JORF. L’annuaire répond HTTP 200 après la migration. Un retour à un binaire antérieur au passage à huit paramètres demande de rétablir les signatures qu’il utilise. [Migration 377](../backend/Canonical/Migrations/377_drop_unused_lobbying_candidate_overloads.sql)

## Lot 5 — Auditions du Sénat

Le lecteur courant a été rejoué sur les sommaires et annexes HTML officiels, avec les mêmes octets à chaque lecture. Le sommaire doit désigner l’annexe de la même édition. Le lecteur extrait ensuite les mentions de fonction et leur repère dans l’annexe.

| Annexe officielle | Fonctions lues | Dont auditions datées |
|---|---:|---:|
| [Secteur nucléaire](https://www.senat.fr/rap/l26-223/l26-2237.html#toc53) | 23 | 23 |
| [Entreprises et climat](https://www.senat.fr/rap/r24-046/r24-04622.html#toc655) | 28 | 27 |
| [Accès aux services publics](https://www.senat.fr/rap/r24-895/r24-89523.html) | 0 | 0 |

La troisième annexe a été rejetée après la vérification de l’édition. Son titre déclenche le lecteur des intertitres « date - organisme ». Dans cette édition, la date figure sur une ligne à part et certaines lignes regroupent plusieurs personnes avec leurs rôles. La passe de contrôle avec l’autre branche HTML existante obtient aussi zéro fonction. Les paragraphes 29, 31 et 43 attestent au moins sept affiliations datées sur les groupes des 6 mai, 13 mai et 24 juin 2025. Le paragraphe 29 cite aussi une personne dont le rôle reste inconnu. La date situe l’audition et les dates d’emploi restent inconnues.

Ce témoin fixe un manque réel du lecteur à comparer. Les deux autres annexes servent de témoins déjà lus. Pour la bascule, vérifier les mentions exactes gagnées et perdues, les liens DILA et les retraits associés à l’annexe et à son sommaire. L’archive locale `senate-hearings-reader-baseline.tar.gz` contient les six pièces, leurs empreintes et les repères vérifiés. La mesure porte sur le lecteur actuel. [Conditions de reproduction du Sénat](https://www.senat.fr/mentions-legales.html)

### Essai Responses sur la structure des annexes

Huit paragraphes fictifs reprennent les formes de l’annexe rejetée, avec une date sur une ligne à part, plusieurs personnes dans un paragraphe et un organisme indiqué à la fin. Les titulaires, fonctions, organismes et dates sont inventés. Le jeu fixe cinq affiliations attendues, une personne sans rôle explicite et une contribution écrite.

Sol à effort élevé, avec `store: false`, retrouve les cinq affiliations attendues avec les rôles littéraux, leurs organismes, les dates d’audition et les deux numéros de paragraphe. Il écarte les deux cas d’exclusion. Le premier appel, associé au projet d’un ancien fichier pilote, a été refusé et sa réservation intégralement libérée. L’appel sur le projet de qualification approuvé a pris 6,06 s et coûté 0,005112 USD. La réponse est conservée dans le journal PostgreSQL commun. Le rejeu sans clé restitue les mêmes octets. Le budget partagé compte 1,6287169 USD réglés sur la journée et aucune réservation en cours.

L’essai évalue la lecture de cette structure. La section suivante compare le lecteur à Responses sur des extraits de l’annexe réelle. Les entrées fictives, la réponse et la comparaison sont conservées dans `senate-hearings-fictional-responses.tar.gz`. [API Responses](https://developers.openai.com/api/reference/resources/responses/methods/create)

### Comparaison sur l’annexe officielle

Les six paragraphes transmis sont les trois lignes de date et les trois lignes d’affiliations de la comparaison. L’entrée cite l’édition et l’URL officielles. L’annotation locale, figée indépendamment, attend sept associations de titulaire, rôle, organisme, date et paragraphes. Sol restitue les sept, avec les intitulés littéraux et les deux repères attendus. La personne sans fonction n’est pas ajoutée. Le lecteur maison produisait zéro affiliation sur cette annexe. L’appel avec `store: false` prend 10,79 s et coûte 0,010584 USD. Le rejeu du journal sans clé restitue les mêmes octets. Le journal de qualification conserve ensuite l’empreinte et le coût de cet essai après purge de la requête et de la réponse brutes. [Annexe du Sénat](https://www.senat.fr/rap/r24-895/r24-89523.html#toc647) · [Conditions de reproduction](https://www.senat.fr/mentions-legales.html)

En qualification, le mapping d’affiliations et l’admission PostgreSQL existants produisent 17 observations dont sept fonctions. La projection normale donne un reçu et sept arêtes visibles. Les dates d’audition sont présentes et les dates d’emploi restent inconnues. Deux transactions d’essai retirent séparément le sommaire puis l’annexe. Chaque retrait masque les sept positions et leurs arêtes. Les trois positions HATVP indépendantes restent visibles. Le relevé agrégé est archivé dans `senate-hearings-documented-responses.tar.gz`.

Responses et Decisions partagent désormais la création de tentative, la réservation, le contrôle du bail et le report persistant dans PostgreSQL. Les 45 tests ciblés passent, dont les cas de budget et de reprise PostgreSQL. Cette simplification retire neuf lignes C# nettes. La tranche suivante réutilise cette file pour une édition explicitement autorisée du Sénat.

### Lecture différable et projection d’une annexe autorisée

L’import `senat-hearings /rap/rapport/page.html` met en file une annexe approuvée par son sélecteur, son SHA-256 et ses paragraphes. La configuration `Canonical:SenateReading:Authorizations` porte ces éléments et la référence de transfert. La migration 338 rattache la tentative au document d’entrée PostgreSQL et aux URL du sommaire et de l’annexe. Les demandes HATVP conservent leurs références d’avis. L’import enregistre le document d’entrée sans créer de lot public. Le worker et `enrich senat-hearings` utilisent la même file, la réservation partagée et l’admission transactionnelle.

Sur l’annexe r24-895, un budget entièrement réservé a reporté la demande à échéance future, sans tentative ni bail restant. Après libération, la même demande a obtenu une réponse réelle pour 0,009462 USD et conservé le lot déjà publié en qualification. Dans une base fraîche, le rejeu de cette réponse sans clé a produit les sept fonctions et leurs sept arêtes, avec un reçu et une origine manuelle. Une autorisation absente interrompt la reprise. La remise en file de la même autorisation réutilise la même tentative, le même lot et la même génération.

Le retrait du sommaire ou de l’annexe masque les sept arêtes et purge les requête et réponse liées. Le retrait d’une fonction masque sa seule arête et purge également la charge de l’analyse. Les coûts et reçus subsistent. Les 127 tests ciblés passent, dont les tests HATVP, Decisions et Sénat. Les résultats administratifs du rejeu sont archivés dans `senate-durable-338-qualification.tar.gz`.

Cette première tranche s’appliquait aux sélecteurs explicitement approuvés lors de l’import manuel. Le catalogue automatique utilisait alors ses lecteurs HTML historiques.

### Comparaison sur deux annexes déjà lues

La variante `OrganizationContext` peut citer le paragraphe d’organisme en plus des paragraphes de date et de fonction. Le repère public associe les trois passages de la même audition quand l’organisme figure en intertitre. La demande à deux repères conserve son contrat et son empreinte.

| Extraits approuvés | Fonctions de référence dans les extraits | Fonctions retrouvées par Responses | Preuves d’organisme séparées |
|---|---:|---:|---:|
| [Secteur nucléaire](https://www.senat.fr/rap/l26-223/l26-2237.html#toc53) | 20 | 20 | 0 |
| [Entreprises et climat](https://www.senat.fr/rap/r24-046/r24-04622.html#toc655) | 6 | 6 | 6 |

Les deux lectures, sur 23 paragraphes au total, reprennent les mêmes titulaires, rôles, organismes, dates et repères de fonction après normalisation des libellés. Elles coûtent ensemble 0,023942 USD. Les lots déjà acceptés restent les producteurs de leurs 23 et 28 arêtes. Le retrait de l’annexe climat masque ses 28 arêtes et purge sa réponse. Le retrait du sommaire énergie masque ses 23 arêtes et purge sa réponse. Dans les deux essais annulés, les autres arêtes restent visibles. Le relevé agrégé est dans `senate-organization-controls-qualification.tar.gz`.

Les deux témoins confirment la reprise des fonctions déjà lues sur les extraits comparés. La lecture des annexes entières et le gain net de maintenance demandé pour une bascule restent à établir. La migration 339 retire deux anciennes fonctions SQL remplacées par le parcours commun de reprise et de retrait. Les 128 tests ciblés passent.

### Interprétation et preuves dans le parcours Responses

Responses interprète la date de l’audition et la portée de l’intitulé. Le C# rattache le résultat aux paragraphes autorisés et vérifie que les libellés cités s’y trouvent. Le retrait de la seconde interprétation enlève 20 lignes C# nettes du parcours. Les 83 tests ciblés passent.

Le rejeu en base isolée de la réponse déjà réglée pour le rapport r24-895 publie sept fonctions. La reconstruction produit sept arêtes. Un retrait du sommaire ou de l’annexe masque les sept, et le retrait d’une fonction masque son arête seule. Les trois retraits purgent la charge d’analyse correspondante et laissent le coût de l’appel initial dans le journal. Ce rejeu réutilise la réponse enregistrée sans appel OpenAI.

### Comparaison sur le texte des listes publiées

Le même contrat Sol a été rejoué sur les 15 paragraphes transmis de l’annexe nucléaire et les 118 de l’annexe climat. Sur la première, Sol retrouve les 23 fonctions déjà publiées. Sur la seconde, il propose 52 fonctions dont 24 concordances strictes avec les 28 fonctions historiques. Les quatre écarts portent sur une date d’audition explicitement donnée au §93 et sur la graphie d’un organisme dans trois fonctions aux §§116–118. Trois des nouvelles fonctions ont été vérifiées sur pièce aux §§4, 57 et 112, avec leur organisme et leur date.

Sol corrige la graphie de l’organisme dans les trois propositions alors que le §115 porte encore la graphie historique. Le rattachement exige un libellé présent dans le paragraphe cité et l’ensemble de la réponse reste enregistré hors projection. Les 51 fonctions des deux annexes conservent leurs preuves et leurs arêtes. Le gain de couverture sur le climat justifie de corriger la transcription des libellés, puis de vérifier la réduction du code actif lors du remplacement du lecteur.

Les deux réponses terminées coûtent 0,081452 USD. La lecture étendue du rapport r24-895 atteint le délai HTTP de 75 s et reste en résultat inconnu sans identifiant distant. Sa réservation de 0,129245 USD reste dans le budget commun. Le relevé agrégé est dans `senate-source-mapping-qualification.tar.gz`. [Annexe climat](https://www.senat.fr/rap/r24-046/r24-04622.html#toc655) · [Conditions de reproduction](https://www.senat.fr/mentions-legales.html)

### Lecture du libellé d’organisme depuis le paragraphe cité

Sur les mêmes 118 paragraphes de l’annexe climat, une consigne de copie exacte reproduit les trois corrections du libellé historique. Une variante permet à OpenAI de désigner un paragraphe qui contient le nom entier et au programme d’en reprendre directement la graphie. Elle produit 56 propositions et retrouve les trois formes littérales qui échouaient auparavant. Elle donne 26 concordances strictes sur les 28 fonctions historiques. Au §96, la date ajoutée figure au §93. Au §46, le résultat remplace le rattachement historique par une expression générique tirée de l’intitulé. Aux §§67–70, quatre propositions désignent leur propre paragraphe de fonction comme nom entier de l’organisme. Le rattachement exige un paragraphe d’organisme distinct dans ce cas.

Les deux appels ont coûté 0,126716 USD. Les réponses et les coûts sont enregistrés dans PostgreSQL. L’expérience établit que la copie depuis un intertitre résout la graphie, mais l’affiliation et son ancre restent incorrectes dans d’autres cas. Le catalogue conserve ses 28 fonctions et leurs preuves. Aucune des deux variantes n’est intégrée. Le relevé des résultats est dans `senate-source-spelling-trials.tar.gz`.

### Comparaison Sol et Terra sur l’annexe climat

Les deux appels reprennent les mêmes 118 paragraphes autorisés et utilisent le raisonnement élevé avec `store: false`. La consigne demande un organisme nommé explicitement et réserve la copie intégrale à un paragraphe qui ne contient que son nom. Les réponses et leurs coûts sont journalisés dans PostgreSQL sous le budget commun. Le rejeu relit les paragraphes dans l’archive officielle, résout les noms désignés par leur paragraphe et utilise le mapping canonique des fonctions.

| Modèle | Identifiants historiques et paragraphes repris | Fonctions supplémentaires rattachées à la source | Coût |
|---|---:|---:|---:|
| `gpt-6.2-sol` | 28 sur 28 | 24 | 0,059212 USD |
| `gpt-6.1-terra` | 28 sur 28 | 23 | 0,024914 USD |

Terra et Sol produisent 51 fonctions avec des identifiants, dates d’audition et repères identiques. Les deux conservent les libellés historiques des §§116–118 et le rattachement historique du §46. Ils reprennent aussi la date d’audition du 30 mai donnée au §93 pour la fonction du §96, jusque-là sans date, et laissent les dates d’emploi vides. Sol ajoute au §67 une fonction dont le cabinet est explicitement nommé. Le §66 annonce une table ronde. Les deux lectures s’abstiennent sur les fonctions des §§68–70, dont l’organisme n’est pas écrit dans ces paragraphes. [Annexe de la commission d’enquête sur les entreprises et le climat](https://www.senat.fr/rap/r24-046/r24-04622.html#toc655)

Dans deux bases isolées, l’admission canonique de l’édition de référence produit 28 arêtes. Le rejeu local des réponses enregistrées publie ensuite 52 arêtes pour Sol et 51 pour Terra, avec un reçu et tous les repères vérifiés par la lecture du graphe. Le retrait du sommaire pour Sol et de l’annexe pour Terra masque toutes les arêtes concernées. Le rejeu de l’événement et de l’édition ne les rétablit pas.

### Collecte des annexes autorisées

L’autorisation `Canonical:SenateReading:Authorizations` associe `VerbatimOrganization=true`, le sélecteur, l’empreinte de l’annexe, les numéros de paragraphes et la référence d’autorisation. Le catalogue et les archives placent cette sélection dans la file après vérification du sommaire et de l’annexe. Un écart d’empreinte laisse l’édition courante en place. Le comptage du budget et la reprise utilisent la file documentaire commune. La migration 350 conserve l’origine de la première mise en file pour chaque génération, même si le document est ensuite retrouvé par un autre point d’entrée. Les annexes qui utilisent encore le lecteur HTML, les PDF et les comptes rendus suivent leur parcours existant. [Migration 350](../backend/Canonical/Migrations/350_record_senate_analysis_collection_origin.sql)

Le rejeu du catalogue sur l’annexe climat conserve les 28 fonctions historiques pendant l’attente et le report budgétaire. Une réponse complète amputée d’une preuve échoue au contrôle de publication. Le worker reproduit la requête à l’octet près, puis la réponse Sol enregistrée publie 52 fonctions via la file et le projecteur existants. Les 28 repères historiques de fonction subsistent et les repères des personnes et organismes déjà publiés sont identiques. Une collecte identique réutilise le lot courant. Le retrait d’une observation masque sa propre arête. Le retrait du sommaire masque l’édition entière, purge les contenus des analyses et empêche le rejeu de les rétablir. Cette qualification réutilise la réponse enregistrée sans appel distant.

### Bascule de l’annexe climat en prévisualisation

Le 13 décembre 2026, le catalogue a remis en file les 118 paragraphes autorisés de l’annexe climat. Sur une copie intégrale du corpus, les 28 arêtes historiques sont restées accessibles pendant l’attente. Le rejeu de la réponse Sol `738dbdfe-80ff-4cd9-bf30-1f0e05840bfb` a publié 52 arêtes sur la même pièce. Les 28 clés, les identifiants des personnes et organismes, les dates déjà renseignées et les repères des preuves ont été conservés. Une collecte identique a réutilisé l’édition admise. Le retrait d’une observation a masqué sa seule arête. Le retrait de l’annexe ou du sommaire a masqué les 52 arêtes sans affecter les autres rapports. Après retrait du sommaire, la reconstruction a préservé le retrait et le contenu du reçu a été purgé dans la copie.

La prévisualisation sert l’édition 15 et les 52 preuves ont été relues par l’API publique. La fonction d’Antoine Peillon publiée au paragraphe 67 et sa source sont visibles sur sa fiche. Le Sénat totalise 260 fonctions dans 14 périmètres. Les 1 481 fonctions de l’Assemblée, leurs 17 rapprochements officiels et leurs cinq retraits ont gardé les mêmes empreintes de contrôle. Aucun appel OpenAI supplémentaire a été effectué. [Annexe de la commission d’enquête sur les entreprises et le climat](https://www.senat.fr/rap/r24-046/r24-04622.html#toc655)

À l’issue de cette première bascule, le lecteur historique fournissait 208 fonctions dans treize périmètres. La réponse de l’annexe nucléaire reprend 23 fonctions et relève du contrat de lecture v2. Le contrôle de publication réserve la reprise des preuves historiques au contrat v3 et a conservé l’édition de référence pendant l’essai sur la copie. Le rapport r24-895 attend une réponse complète avant publication.

### Bascule de l’annexe sur le commerce physique

L’annexe r25-821 fournit un témoin indépendant au format « Liste des personnes entendues ». Le HTML officiel correspond à l’empreinte `475385e717160f21e79f7a93ae2aec070c6450ab120d881a7b51738e34c06fc6` de la révision 14. La sélection couvre les 53 paragraphes de cette liste et les informations professionnelles qui y figurent. Elle conserve leur texte, leur numérotation et l’attribution de la source. Les requêtes directes utilisent `store: false` et un raisonnement élevé. [Annexe officielle du Sénat](https://www.senat.fr/rap/r25-821/r25-82123.html#toc338) · [Conditions de reproduction](https://www.senat.fr/mentions-legales.html)

| Lecture | Fonctions proposées | Citations littérales recevables | Clés historiques retrouvées | Coût USD |
| --- | ---: | ---: | ---: | ---: |
| Sol, consigne initiale | 82 | 80 | 52 sur 53 | 0,062482 |
| Terra, consigne initiale | 85 | 85 | 52 sur 53 | 0,031419 |
| Terra, consigne révisée | 82 | 82 | 53 sur 53 | 0,027180 |

Les deux premières requêtes diffèrent uniquement par le modèle. Sol a modifié un accent et un mot d’un intitulé. Terra a scindé en deux un intitulé historique qui rassemble plusieurs qualités pour le même organisme. Les deux réponses sont restées hors publication. La consigne suivante demande de transcrire les libellés à l’identique et de conserver les qualités qui forment un seul intitulé. `Model` et `PromptVersion` sont facultatifs dans `Canonical:SenateReading:Authorizations`. Les autorisations existantes retrouvent la première consigne Sol. La lecture qualifiée utilise `VerbatimOrganization=true`, `Model=gpt-6.1-terra` et `PromptVersion=2`. Les 82 dates d’audition concordent avec les 14 intertitres datés, dont 14 dates auparavant absentes de la projection historique. Les trois appels ont coûté 0,121081 USD sur le budget partagé.

La copie intégrale et la prévisualisation ont rejoué le reçu `713a8b8e-c920-4a65-b593-22ce6783dedf` avec la requête d’origine à l’octet près. La révision 16 conserve les 53 clés, extrémités, dates et repères historiques et ajoute 29 fonctions. Les 82 preuves répondent par l’API publique. Sur la copie, les retraits séparés d’une fonction, de l’annexe et du sommaire n’affectent que les preuves visées. La reconstruction conserve les retraits et ne réexécute pas la lecture. Les 17 rapprochements de l’Assemblée et leurs preuves, ses 1 481 fonctions et ses cinq retraits conservent leurs empreintes. La prévisualisation compte 289 fonctions sénatoriales réparties dans 14 périmètres. Les deux annexes basculées en fournissent 134.

La recherche nominative des auditions lit les preuves projetées lorsqu’une analyse a déjà été admise pour le rapport. Le retrait d’une autre fonction d’un même rapport laisse les preuves publiques restantes utilisables pour la recherche. Le retrait de l’organisme associé ou du document rend la mention indisponible. Une recherche reprise contrôle ses résultats projetés avant de conclure.

### Qualification de douze autres annexes du Sénat

Les douze annexes officielles retrouvent l’empreinte de leur édition active en prévisualisation. La collecte vérifie les sommaires et les renvois vers les annexes. Sept listes ne donnent pas de date d’audition. La consigne `PromptVersion=3` du contrat `VerbatimOrganization` associe dans ce cas une date nulle à un premier repère nul. Le dépôt demeure la date d’observation. Une personne citée avec une fonction et sans organisme reste dans la réponse conservée, mais ne produit aucune affiliation. Les consignes 1 et 2 gardent leur schéma, leur corps de requête et leur reprise.

| Annexe | Fonctions historiques | Fonctions après qualification | Dates d’audition complétées sur une fonction historique |
| --- | ---: | ---: | ---: |
| l26-223, secteur nucléaire | 23 | 23 | 0 |
| l24-401, adaptation au droit de l’Union européenne | 16 | 41 | 9 |
| r24-042, contrôle des eaux minérales | 21 | 33 | 5 |
| r24-156, suivi des lois Egalim | 32 | 47 | 4 |
| r25-120, construction publique | 13 | 44 | 0 |
| a26-139, financement de la sécurité sociale | 4 | 4 | 0 |
| l26-156-32, administration générale et territoriale de l’État | 9 | 12 | 0 |
| l26-203, quotient familial | 5 | 7 | 0 |
| l26-206, espèces et moyens de paiement | 4 | 8 | 0 |
| r24-154, aide humanitaire | 8 | 15 | 0 |

Les réponses Terra ont été conservées avec leur requête, puis rejouées à l’octet près sur une copie intégrale et en prévisualisation. Les dates chiffrées ont été rapprochées des intertitres officiels avant le rejeu. La comparaison conserve les 135 clés, extrémités, dates renseignées et localisateurs historiques. Les essais séparés de retrait d’une fonction, de l’annexe et du sommaire masquent les preuves concernées. Après reconstruction, les retraits subsistent et les charges associées sont purgées. Les 17 rapprochements officiels de l’Assemblée, leurs preuves et leurs cinq retraits conservent leurs empreintes. [Annexe de la construction publique](https://www.senat.fr/rap/r25-120/r25-12020.html#toc216) · [Annexe Egalim](https://www.senat.fr/rap/r24-156/r24-15612.html#toc103)

La revue sur la pièce qui a suivi le rejeu a retiré sept nouvelles arêtes. Au paragraphe 8 de r24-042, deux personnes sont mentionnées au titre du Collectif Eau 88 et aussi pour leurs responsabilités chez Vosges Nature Environnement. La réponse les rattache toutes deux à ce dernier organisme pour des intitulés qui réunissent les deux affiliations. Au paragraphe 52 de r25-120, la réponse rattache le mandat de sénateur à la commission avec la fonction de président. Quatre autres arêtes du rapport r24-042 reprennent une date dont le chiffre contredit le jour de semaine publié au paragraphe 29. Les sept preuves retirées renvoient HTTP 404. Les 234 autres arêtes ont été relues via l’API publique. Les dix annexes ajoutent 99 fonctions et complètent 18 dates d’audition sur des fonctions historiques. Le corpus de prévisualisation totalise 388 fonctions sénatoriales. [Annexe sur les eaux minérales](https://www.senat.fr/rap/r24-042/r24-04215.html#toc224)

Le rejeu du lecteur historique sur l’annexe Egalim produit 34 clés, dont deux de plus que l’édition de référence de la prévisualisation. L’essai a comparé les deux ensembles séparément. La réponse proposée retrouve les 32 clés publiées et 33 des 34 clés du lecteur relancé. L’admission sur le corpus complet conserve les 32 preuves réellement publiées. Pour le rapport r24-153, Terra rattache trois personnes à leur bureau ou département alors que les preuves historiques nomment leur direction. Pour r24-374, un rattachement indique la DRIEETS là où la preuve publiée indique la préfecture. À cette étape, les deux éditions ont conservé leur lecture historique.

Après la bascule de r25-120, le fichier de 124 lignes consacré à l’interprétation du format « Liste des personnes auditionnées » a été supprimé. La collecte manuelle et le catalogue utilisent le même parcours Responses pour ce format. Les repères des paragraphes sont conservés. Une correction qui attend une autorisation laisse le dernier lot admis en place. La collecte planifiée réessaie les entrées en attente. Sur la révision 21, la recollecte sans autorisation active conserve les 44 fonctions restantes après le retrait individuel. Sur la copie, la recollecte après retrait du sommaire renvoie `withdrawn`. Les règles partagées des PDF et des comptes rendus subsistent.

Les douze appels ont réglé 0,178973 USD sur le budget partagé. Le total de la journée comptable de Paris atteint 3,060191 USD, avec zéro réservation restante sur le plafond de 10 USD.

### Qualification des derniers formats HTML du Sénat

Sur les deux annexes différées, les essais Sol et Terra remplacent parfois l’organisme indiqué par le Sénat par un service cité dans l’intitulé. La consigne `PromptVersion=4` garde l’organisme indiqué par la liste, avec le bureau ou le sigle du service dans l’intitulé lorsqu’il précise la fonction. Elle sépare deux responsabilités attribuées à des organismes distincts et écarte les fonctions mentionnées uniquement pour un mandat passé. Les trois consignes précédentes restent rejouables. Les quatre réponses Terra utilisent le même schéma que la consigne 3 et laissent les dates d’audition non renseignées par la source à null. [Annexe sur les fraudes aux finances publiques](https://www.senat.fr/rap/r24-153/r24-1535.html#toc17) · [Annexe sur les aides de l’État aux entreprises](https://www.senat.fr/rap/r24-374/r24-3749.html#toc188)

| Annexe | Fonctions de référence conservées | Fonctions visibles après bascule |
| --- | ---: | ---: |
| r24-153 | 5 | 7 |
| r24-374 | 15 | 24 |
| l26-156-35-2, aménagement du territoire | 5 | 6 |
| l26-156-332, travail et emploi | 22 | 28 |

Sur r24-374, la revue sur pièce a retiré avant projection une nouvelle fonction qui réunissait la qualité de professeur et celle de membre du comité d’évaluation sous un seul organisme. Les 18 autres ajouts ont été rapprochés des passages officiels. Les deux annexes budgétaires étaient absentes de la prévisualisation. Leur référence a été reconstituée à partir des HTML officiels collectés le 13 décembre et de l’édition du référentiel DILA du 7 décembre, puis projetée avec le lecteur précédent avant de rejouer les réponses. [Annexe Aménagement](https://www.senat.fr/rap/l26-156-35-2/l26-156-35-219.html#toc149) · [Annexe Travail](https://www.senat.fr/rap/l26-156-332/l26-156-33216.html#toc184) · [Archive DILA](https://echanges.dila.gouv.fr/OPENDATA/RefOrgaAdminEtat/FluxAnneeCourante/dila_refOrga_admin_Etat_fr_20261207.zip)

Les quatre rapprochements de l’ANCT, la DGEFP, France Travail et France compétences gardent leurs identités, leurs deux clés d’observation et leurs localisateurs. La preuve du Sénat peut ajouter le repère du paragraphe de l’organisme. Dans la copie, le retrait du sommaire de l’aménagement masque le rapprochement ANCT et laisse les trois autres preuves intactes. Les retraits indépendants d’une fonction, de l’annexe et du sommaire ont aussi été vérifiés sur les deux annexes différées, y compris après reconstruction.

L’API publique restitue les 65 preuves des quatre annexes après la bascule. Les 16 périmètres d’audition visibles de la prévisualisation sont désormais issus de Responses et totalisent 433 fonctions. Les 17 rapprochements officiels de l’Assemblée, leurs preuves, ses 1 481 fonctions et ses cinq retraits conservent leurs empreintes.

Le dernier interpréteur d’affiliations HTML a été retiré, soit 157 lignes nettes de backend. L’import manuel et le catalogue passent par la même capture vérifiée. La recollecte des quatre annexes officielles sans autorisation active conserve leur révision analysée, sans appel ni nouvelle observation. La recollecte du sommaire retiré renvoie `withdrawn` sur la copie. Pour une même affiliation, le test de parité obtient les mêmes clés en lisant le PDF et en convertissant la lecture structurée de l’annexe HTML. La recherche nominative utilise les preuves HTML déjà admises. Quand elle découvre une annexe à analyser, elle indique une recherche incomplète. L’import manuel ou le catalogue peut mettre l’analyse autorisée en file.

Les six appels supplémentaires règlent 0,097419 USD. Le budget partagé de la journée comptable de Paris totalise 3,157610 USD, avec zéro réservation restante sur le plafond de 10 USD.

### Assemblée nationale — Repères des annexes d’audition

Le connecteur délimite les annexes et numérote leurs paragraphes avant d’interpréter les affiliations. Les listes intercalées ne décalent pas les paragraphes. La capture conserve les ancres de l’Assemblée et s’arrête aux contributions écrites. Les 43 tests ciblés couvrent aussi les annexes budgétaires, les rapports d’information et le rejet d’un document tronqué.

La copie intégrale contient 20 fonctions publiques pour l’annexe 16 du rapport budgétaire n° 3291. Les cinq rapprochements qualifiés retrouvent chacun une preuve d’audition et une preuve DILA. Dans deux essais annulés dans la même transaction, le retrait d’une mention puis celui d’une affectation DILA dans un autre rapprochement masquent chacun le seul lien concerné. Après annulation, les cinq liens sont de nouveau accessibles. [Annexe de l’Assemblée](https://www.assemblee-nationale.fr/dyn/opendata/RAPPANR5L17B3291-tIII-a16.html) · [Référentiel DILA](https://www.data.gouv.fr/datasets/referentiel-de-lorganisation-administrative-de-letat)

Après un premier délai d’attente, le serveur officiel a renvoyé le HTML de 1 274 088 octets. L’empreinte `6688cb4ac24f0d78cc5a8a2d288c152154b5b0fb73b9bf07a3fcccd4f9215afe` concorde avec celle de l’édition en base. Les vingt paragraphes conservés et les cinq rapprochements retrouvent leurs repères dans cette copie. L’annexe ne date pas la prise de fonctions. Les conditions du site de documents parlementaires demandent une diffusion gratuite et non commerciale, l’intégrité du document reproduit et l’attribution de la source. [Mentions du site des documents parlementaires](https://www.assemblee-nationale.fr/dyn/info-site)

Le rapport n° 629 sert d’essai indépendant. Son HTML porte l’empreinte `1a8f0e0a4f484da0957a2aa39e53ed36b1b08896f5937a04b006cc415a00d29c`, identique à la pièce en base. Les deux modèles reçoivent les mêmes paragraphes numérotés et le même schéma strict dans Responses, avec raisonnement élevé et `store: false`. L’extraction reste limitée aux deux listes d’auditions et à leurs intertitres, soit 37 et 45 paragraphes. La qualification locale conserve les liens vers l’éditeur sans republier les annexes. [Rapport n° 629](https://www.assemblee-nationale.fr/dyn/opendata/RAPPANR5L17B0629.html) · [Conditions de réutilisation](https://www.assemblee-nationale.fr/dyn/info-site)

| Modèle | Fonctions historiques retrouvées | Ajouts du rapport n° 3291 | Ajouts du rapport n° 629 | Coût des deux réponses |
|---|---:|---:|---:|---:|
| Terra | 40 sur 40 | 8 | 3 | 0,022480 USD |
| Sol | 40 sur 40 | 8 confirmables et 1 attribution ambiguë | 3 | 0,047968 USD |

Les 40 fonctions historiques conservent leurs libellés, leurs paragraphes de preuve et leurs clés d’observation. Les deux modèles retrouvent les cinq fonctions déjà rapprochées du référentiel DILA. La relecture des ajouts vérifie les cas avec deux fonctions sur une même ligne et ceux où l’employeur apparaît dans un intertitre. Au paragraphe 25 du rapport n° 3291, Sol rattache une fonction supplémentaire à un organisme que la phrase ne permet pas de choisir avec certitude. Terra omet cette attribution et retrouve les onze autres ajouts. Les quatre appels sont enregistrés dans le journal budgétaire, pour un total de 0,070448 USD. [Tarifs Terra](https://developers.openai.com/api/docs/models/gpt-6.1-terra) · [Tarifs Sol](https://developers.openai.com/api/docs/models/gpt-6.2-sol)

Sur une copie intégrale, `SnapshotStore` et le projecteur canonique publient les réponses Terra déjà enregistrées en deux lots avec reçus. Le nombre de fonctions publiques passe de 20 à 28 pour le rapport n° 3291 et de 20 à 23 pour le rapport n° 629. Les 40 clés et leurs localisateurs restent identiques. Les dates de prise de poste et d’audition restent inconnues. Les cinq rapprochements retrouvent les mêmes identités, textes sources et localisateurs des deux côtés. La lecture de la preuve depuis la racine du graphe a été vérifiée sur les cinq rapprochements. Une découverte de racine à froid a expiré pendant l’essai sur le rapport budgétaire.

Le retrait d’une observation d’audition masque son arête et un seul des cinq rapprochements. Le retrait d’une autre preuve DILA masque le rapprochement qui l’utilisait. Le retrait de l’URL officielle masque ensuite toutes les arêtes du rapport concerné pour chacune des deux annexes. Le nouvel envoi de l’événement et le rejeu de la même édition laissent les retraits en vigueur. Ce premier rejeu qualifie les observations et leur projection sur deux éditions.

Le connecteur utilise Terra pour les éditions configurées dans `Canonical:AssemblyReading:Authorizations`. Chaque entrée donne `Report`, `ApprovedSha256` et la référence `TransferAuthorization`. Les éditions à une annexe indiquent `Anchor` et `Paragraphs`. Les éditions à plusieurs annexes déclarent ces mêmes champs pour chaque élément de `Sections`. La capture vérifie la couverture, l’empreinte du HTML et l’ensemble des repères autorisés. Le worker reprend les paragraphes exacts déjà enregistrés, avec le budget du jour de Paris et les droits en vigueur avant l’envoi. Une nouvelle empreinte constatée lors de la collecte met l’édition en attente et invalide la génération précédente. La recherche d’affiliation lit les mentions publiques déjà admises pour ce périmètre. Pour les rapports ayant une demande documentaire, le stockage refuse un lot redéposé par le parseur historique. À cette étape, le parseur servait encore les éditions sans autorisation de lecture documentaire.

Le rejeu du worker utilise les deux réponses Terra déjà enregistrées, avec les mêmes instructions et paragraphes. Il publie 28 et 23 fonctions et conserve les cinq rapprochements, leurs clés et les localisateurs d’origine. Les positions ajoutent le repère de l’organisme lorsque le texte le donne dans un autre paragraphe. Une réservation à la limite du budget diffère la demande en conservant la capture. Une révocation pendant l’attente de la réservation empêche l’envoi et libère la somme réservée. Le retrait d’une observation efface aussi la capture et les données de l’analyse liée. Le rejeu de la pièce et le retrait des preuves ont été vérifiés sur la copie PostgreSQL. Le transport d’essai relit les réponses HTTP archivées. Les 173 tests ciblés couvrent les captures de l’Assemblée et du Sénat, ainsi que l’enveloppe et la tarification Responses.

Le premier inventaire de la base de qualification comptait 108 éditions actives et projetées, avec 492 preuves de fonction dans 27 éditions et neuf preuves de rapprochements confirmés dans quatre éditions. Le tome I du rapport n° 1191 conserve 105 preuves de fonction, réparties entre deux annexes. Son HTML officiel correspond à l’empreinte de l’édition active. Le rejeu local capture les 13 et 92 paragraphes concernés avec leurs localisateurs et leurs extraits d’origine. La requête distingue les annexes et utilise une numérotation unique. Lors de l’admission, la preuve d’organisme doit appartenir à l’annexe de la fonction et retrouve son numéro local dans le localisateur. Les deux exemples à annexe unique conservent leurs requêtes sérialisées et leurs empreintes. [Rapport n° 1191, tome I](https://www.assemblee-nationale.fr/dyn/opendata/RAPPANR5L17B1191-tI.html)

Les intertitres en liste peuvent nommer un organisme sans le répéter dans le paragraphe de la personne entendue. `Lists` autorise ces intertitres par ordinal physique dans l’annexe. Le localisateur de fonction conserve son paragraphe et ajoute l’ordinal de liste quand l’organisme y figure. L’empreinte de l’édition lie les repères physiques au texte. Les listes 31 et 32 de la seconde annexe portent le même libellé et produisent des empreintes distinctes quand on les autorise à tour de rôle. Les entrées historiques par paragraphes conservent leur forme. Le corpus de comparaison contient 154 paragraphes et 34 intertitres. Il comprend 15 paragraphes de plus que la sélection initiale, notamment des lignes portant plusieurs affiliations et des auditions communes dont l’intertitre ne suffit pas à attribuer un employeur. Les contributions écrites restent hors de la sélection. [Rapports en open data](https://data.assemblee-nationale.fr/foire-aux-questions) · [Licence ouverte](https://data.assemblee-nationale.fr/licence-ouverte-open-licence)

| Lecture du rapport n° 1191 | Fonctions historiques retrouvées | Ajouts attestés | Coût Responses | Délai de l’appel direct |
|---|---:|---:|---:|---:|
| Terra, raisonnement élevé | 105 sur 105 | 18 | 0,035685 USD | 69,55 s |
| Sol, raisonnement élevé | 105 sur 105 | 18 | 0,073584 USD | 63,64 s |

Les deux modèles retrouvent les mêmes clés et paragraphes de fonction. Les 18 ajouts ont été relus dans l’édition officielle et concordent entre modèles. L’annexe de la commission indique notamment deux fonctions distinctes dans la même ligne aux paragraphes 5, 69 et 105. Les paragraphes 74 et 75 nomment l’organisme dans la ligne individuelle et figurent sous un intertitre d’audition commune. Terra est retenu pour le rejeu, à résultat égal et au coût mesuré le plus bas. Les deux appels totalisent 0,109269 USD. Le journal de Paris enregistre 0,576736 USD réglés pour la journée, avec zéro réservation restante à l’issue de ces deux essais.

Le parcours standard de capture, d’admission et de projection a rejoué la réponse Terra exacte sur une copie intégrale de PostgreSQL. Il publie 123 fonctions, avec les clés, les identités, les organismes et les repères des 105 fonctions historiques. Les neuf rapprochements qualifiés de l’Assemblée conservent leurs deux preuves et leurs empreintes. Le graphe restitue les 18 nouvelles preuves et un exemple d’organisme cité dans une liste. Le retrait individuel masque uniquement la preuve concernée et efface les contenus de l’analyse. Le retrait de l’URL officielle masque le rapport entier. Le rejeu après retrait maintient ces effets et les neuf rapprochements des autres rapports. Les 45 tests ciblés passent.

La même réponse a ensuite été admise sur la base de prévisualisation par le worker standard. Le rejeu de l’édition réutilise le lot admis. La fiche de la personne citée au paragraphe 41 affiche son rattachement à Klépierre et la route de preuve retrouve le paragraphe 40 qui nomme l’organisme. La seconde lecture HTTP sert la preuve depuis Redis. Les deux rejeux utilisent le reçu archivé et n’engagent aucun nouvel appel OpenAI.

Les quatre éditions qui portaient les neuf rapprochements confirmés ont servi de contrôle de continuité. La comparaison couvre aussi le rapport n° 629, déjà qualifié sur une copie intégrale. Les anciennes réponses de l’annexe 16 et du rapport n° 629 ont été rejouées après comparaison des passages, des consignes, du modèle et du schéma. Les écarts de sérialisation des passages et de formulation de la notice de réutilisation n’altèrent ni les extraits ni leur provenance.

| Édition admise en prévisualisation | Fonctions historiques | Fonctions après admission | Rapprochements préexistants conservés |
|---|---:|---:|---:|
| Rapport n° 3291, tome III, annexe 16 | 20 | 28 | 5 |
| Rapport n° 629 | 20 | 23 | 0 |
| Rapport n° 3559 | 12 | 15 | 2 |
| Rapport n° 3291, tome III, annexe 3 | 17 | 42 | 1 |
| Rapport n° 3291, tome III, annexe 40 | 11 | 38 | 1 |

L’annexe 3 a mis en évidence une erreur de rattachement à la DGAL au paragraphe 13. Le service nommé dans la fonction relève du secrétariat général selon l’organigramme officiel. Avec `PromptVersion=2`, Terra cite le SAFSL et transcrit le libellé complet au paragraphe 4 en une seule fonction, conformément à l’arrêté de nomination. Les approbations historiques conservent leur consigne et leurs clés de réutilisation. [Organigramme du secrétariat général](https://agriculture.gouv.fr/telecharger/142919) · [Arrêté de nomination](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000053650113)

L’autorisation `Notes` couvre les notes explicitement liées aux paragraphes autorisés. Le connecteur exige une cible isolée et un lien de retour vers le paragraphe d’origine. Le modèle cite la note, et le lecteur prend la borne du texte de celle-ci. Pour l’annexe 40, les dates du 1er novembre et du 30 octobre 2026 sont enregistrées au jour près avec les repères des notes 12 et 13. Elles documentent une succession. [Annexe 40 officielle](https://www.assemblee-nationale.fr/dyn/opendata/RAPPANR5L17B3291-tIII-a40.html)

Le rejeu sur des copies intégrales a vérifié la projection des 66 ajouts, la conservation des 80 fonctions historiques et de leurs preuves, puis les retraits individuels et d’URL. Les cinq éditions préservent les neuf rapprochements déjà qualifiés et le graphe en expose deux de plus. Le retrait maintient les preuves masquées après rejeu et efface les contenus d’analyse concernés. Les nouveaux appels de comparaison et de reprise ont coûté 0,095668 USD. Le journal de Paris affiche 0,672404 USD réglés pour la journée, avec zéro réservation restante.

#### Inventaire complet des annexes

Les 108 HTML officiels ont été récupérés avec le SHA-256 de leur édition active. Le catalogue et le connecteur C# valident les 108 couvertures. Le rejeu avant et après le partage du parcours RINF restitue les mêmes fonctions et les mêmes clés historiques sur chaque édition. Les 576 positions publiques recensées avant la bascule RINF ont toutes un repère accessible à la capture. L’écart observé avant le changement concernait le paragraphe 103 du rapport d’information n° 3074. Son titre contient un saut de ligne qui nécessite de restituer un espace avant de reconnaître la liste d’auditions. [Catalogue des dossiers législatifs](https://data.assemblee-nationale.fr/travaux-parlementaires/dossiers-legislatifs) · [Rapport d’information n° 3074](https://www.assemblee-nationale.fr/dyn/opendata/RINFANR5L17B3074.html)

| Structure reconnue par le connecteur | Éditions | Fonctions publiques avant la bascule RINF |
|---|---:|---:|
| Annexe standard | 24 | 282 |
| Annexe numérotée | 16 | 20 |
| Annexe budgétaire | 8 | 150 |
| Liste avec puces Symbol | 1 | 123 |
| Liste de rapport d’information | 1 | 1 |
| Aucun repère d’annexe reconnu | 58 | 0 |

Parmi les 50 éditions dont le titre d’annexe est reconnu, trois n’ont aucun paragraphe capturable. Les 47 autres ont au moins un paragraphe sous une ancre. Après la bascule RINF, sept sont déjà projetées à partir de Responses. Le corpus de comparaison restant comprend 20 éditions avec des fonctions historiques et 20 où l’ancien parcours n’en avait publié aucune. L’inventaire par empreinte, les résultats du connecteur et les cohortes sont conservés dans le dossier local `demotrack-assembly-layouts.Mo8AZ2`.

Le rapport d’information n° 3074 réutilise le parcours commun des paragraphes. La boucle séparée de lecture des affiliations RINF a été supprimée. Le repère `#_Toc256000044 / annexe / paragraphe 103` conserve sa forme historique. Le premier essai Terra sur les 95 paragraphes envisageait 58 fonctions, dont 42 rattachements tirés des seules rubriques de délégation. Il conservait le complément de l’organisme dans l’intitulé historique. `PromptVersion=3` demande un rattachement individuel explicite et sépare le complément d’employeur du titre. Le second essai retrouve la position historique et 14 fonctions explicites supplémentaires. Le total des deux appels s’élève à 0,038579 USD. Le journal parisien affiche 0,710983 USD réglés pour la journée, avec zéro réservation restante. [Rapport d’information n° 3074](https://www.assemblee-nationale.fr/dyn/opendata/RINFANR5L17B3074.html)

Le rejeu du reçu Terra publie 15 fonctions sur la copie intégrale et en prévisualisation. Le graphe restitue les preuves des 14 ajouts. L’intitulé, l’organisme et le paragraphe historiques restent associés à la même observation canonique. Les onze rapprochements des autres rapports gardent leurs preuves. Le retrait individuel et celui de l’URL maintiennent leur effet après rejeu, et les contenus d’analyse ciblés sont effacés. Les 57 tests du connecteur passent.

#### Annexes numérotées et nouveaux rapports

La capture autorisée suit les sauts de colonne Word et franchit les signets internes `_Hlk` insérés dans un paragraphe. Elle reconnaît les titres séparés par un saut de ligne et s’arrête aux contributions écrites. Dans une annexe numérotée, `Lists` peut autoriser des entrées simples qui attestent un organisme ou une fonction. Les entrées ont leur propre ordinal physique. Les numéros de paragraphe et les preuves historiques restent identiques. Les 108 éditions archivées ont été relues localement avec leurs empreintes. Le lecteur historique restitue les mêmes clés et localisateurs sur chacune de ses éditions. Les 71 tests du connecteur passent.

| Éditions rejouées | Fonctions historiques conservées | Fonctions après admission | Nouveaux rapprochements |
|---|---:|---:|---:|
| 0468 annexe 45, 3291 annexes 27, 38 et 44, 0630, 3536, 3523, 3540 | 23 | 51 | 3 |
| 0477, 0478, 3533, 3525, 0634, 0913 et 0624 | 23 | 97 | 1 |

Les quinze réponses Terra ont été admises et projetées avec leurs reçus sur une copie intégrale. Elles conservent les 46 fonctions historiques, les onze rapprochements déjà qualifiés et les deux preuves de chaque rapprochement. Le graphe restitue les preuves des 102 ajouts. Pour le rapport n° 634, le paragraphe de fonction cite un organisme dans la liste. Pour le rapport n° 913, un élément de liste porte lui-même le nom et la fonction. Chaque retrait d’une observation masque sa preuve et purge la capture ainsi que les corps d’analyse concernés. Le retrait par URL tient après rejeu et laisse les autres rapports accessibles. Les quinze réponses admises représentent 0,086024 USD de dépenses Responses. Leur rejeu se fait sans nouvel appel. [Rapport n° 634](https://www.assemblee-nationale.fr/dyn/opendata/RAPPANR5L17B0634.html) · [Rapport n° 913](https://www.assemblee-nationale.fr/dyn/opendata/RAPPANR5L17B0913.html)

Le même rejeu sur la base de prévisualisation porte le stock de l’Assemblée de 590 à 692 fonctions publiques sur 108 éditions. Vingt-deux éditions proviennent désormais de Responses. Le frontend affiche notamment la fonction de procureur européen attestée par l’élément 2 de la liste du rapport n° 913. La route de preuve retrouve le localisateur et la clé exacte. Redis sert la répétition de la même lecture.

Le rapport n° 3291 cite deux fonctions sous le même nom dans l’annexe 44. La nomination officielle confirme la sous-direction. La mention sous l’intertitre DGAFP attend une seconde preuve. Dans l’annexe 31 du rapport n° 468, la réponse a modifié la clé historique de la fonction chez TF1. Dans le rapport n° 3527, la vice-présidence du réseau Mob’In et le porte-parolat de la filière FFMISD relèvent de deux organismes distincts. La réponse a rattaché les deux au réseau. Ces deux éditions attendent une réponse qui préserve la preuve et l’organisme corrects. [Annexe 44](https://www.assemblee-nationale.fr/dyn/opendata/RAPPANR5L17B3291-tIII-a44.html) · [Arrêté de nomination](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000053594732) · [Les deux fonctions publiées par Mob’In](https://mobin-solutions.fr/rencontre-nationale-de-la-diplp-mobin-prend-la-parole/)

Les dix tomes de l’avis n° 462 totalisent 219 fonctions historiques. Terra propose 424 lignes et reprend 190 des anciennes clés avec leurs preuves. Les 29 écarts comprennent des corrections. Le tome I restitue la fonction de président en écartant la modalité de visioconférence. Le tome IV écarte l’attribution d’un mandat de député à la fédération qui le précède dans la liste. Une ligne proposée dans le tome V échoue au contrôle de transcription exacte. La comparaison de ces dix tomes coûte 0,196583 USD. L’admission attend la vérification des changements de fonction et de leurs effets sur les preuves et les retraits. [Tome I](https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0462-tI.html) · [Tome IV](https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0462-tIV.html)

Les quarante éditions de la cohorte ont chacune une réponse complète issue de leur requête préparée par le connecteur. Les dernières réponses totalisent 1 024 propositions et retrouvent 275 des 306 clés historiques. Les propositions restent soumises à la comparaison documentaire pour les vingt-cinq éditions en attente. Le journal de Paris affiche 1,238851 USD réglés pour la journée, sur un plafond partagé de 10 USD, avec zéro réservation restante. Les preuves de qualification et les reçus de la cohorte sont conservés dans le dossier local `demotrack-assembly-cohorts.K4ik5o`.

#### Continuité des preuves lors d’une correction de fonction

Une correction confirmée à la relecture documentaire peut renseigner `PreviousKey`, `CorrectedKey` et `Locator` dans `Canonical:AssemblyReading:Authorizations:<entrée>:Corrections:<indice>`. Les deux clés désignent la même personne et le même fait au repère primaire d’une pièce dont l’empreinte concorde. La fonction conserve l’ancienne clé et attache la clé corrigée comme alias de retrait. La correction modifie la génération de publication. À requête identique, la réponse archivée reste réutilisable.

La publication conserve les alias déjà admis. Une preuve portant un rapprochement confirmé reste en attente si la correction la modifierait. Le contrôle observe aussi le lot déjà projeté lorsque la projection a du retard sur l’admission. Après réattribution d’une fonction, une identité encore attestée dans l’annexe conserve un passage qui la documente.

Le tome VII de l’avis n° 486 donne 20 fonctions, soit huit reprises à l’identique, la fonction d’ingénieure de recherche rattachée à La Rochelle Université et onze ajouts. Sur la copie PostgreSQL, le premier essai garde l’ancien lot actif. La filiation qualifiée permet ensuite d’admettre le reçu déjà conservé sans appel fournisseur. L’ancien identifiant retire la fonction corrigée et la preuve correspondante. Les dix-neuf autres fonctions restent visibles et la capture suivante reste bloquée par le retrait. Le retrait préalable de la fonction de l’avis n° 468 empêche aussi l’envoi de l’annexe et laisse les autres positions lisibles. Un rejeu simulé du tome I de l’avis n° 462 confirme qu’une sortie qui réintroduit l’ancien intitulé en omettant l’alias ne remplace pas le lot corrigé. [Tome VII de l’avis n° 486](https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0486-tVII.html)

Les rapports n° 3529, 3530, 3548, 928, 625 et 626 et le tome VI de l’avis n° 462 ajoutent 77 fonctions. Ces sept éditions ont été rejouées sur la copie intégrale, puis en prévisualisation, avec conservation des 23 fonctions historiques et vérification des retraits. Avec le tome VII de l’avis n° 486, la prévisualisation atteint 780 fonctions publiques de l’Assemblée et trente éditions issues de Responses. Les quinze rapprochements qualifiés restent lisibles avec leurs preuves. Le journal budgétaire reste à 1,238851 USD réglés. Dix-sept éditions de la cohorte attendent encore une décision ou un rejeu vérifié.

#### Révision des rattachements et retraits éditoriaux

La consigne 4 distingue l’organisme employeur du service interne, la fonction d’un grade ou d’une tâche de séance et le poste d’une de ses répétitions. Les dix-sept éditions restantes ont été soumises avec les mêmes passages autorisés. Le tome III de l’avis n° 462 retrouve ses 17 clés et ajoute deux fonctions. L’annexe 31 de l’avis n° 468 retrouve la clé du responsable des affaires publiques de TF1 et conserve la clé de la secrétaire générale du groupe Canal Plus malgré une correction d’intitulé. Le rapport n° 635 gagne vingt fonctions. Le contrôle documentaire des rattachements contestés s’appuie aussi sur les actes de nomination et l’organigramme contemporain. [Radio France](https://www.radiofrance.com/presse/radio-france-sibyle-veil-reconduite-dans-ses-fonctions-de-presidente-directrice-generale-de) · [Direction du budget](https://www.economie.gouv.fr/files/files/2024/Organigramme-de-la-direction-du-Budget-AVRIL-2024.pdf) · [Arrêté de nomination](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000049765704)

Les rapports n° 475, 3543, 3497 et 3483 ajoutent respectivement 39, 35, 30 et 129 fonctions. Le rapport n° 3543 retrouve un rapprochement supplémentaire. Les qualifications de présidents de mission du rapport n° 3497 et des fonctions secondaires du rapport n° 3483 restent à compléter. Le rejeu des sept réponses archivées a ajouté 264 fonctions en prévisualisation. Les preuves sont accessibles dans le graphe. Les retraits individuels et d’URL ont été vérifiés sur une copie intégrale avec conservation des rapprochements précédents.

Un retrait éditorial peut renseigner `PreviousKey` et `Locator` dans `Canonical:AssemblyReading:Authorizations:<entrée>:Retirements:<indice>`. L’empreinte autorisée et le repère primaire bornent les preuves retirées. Les marqueurs empêchent une nouvelle analyse de la même édition de réintroduire la fonction. L’empreinte d’admission inclut la décision, avec réutilisation de la réponse lorsque la requête est identique. Un reçu vide demande des retraits explicitement prouvés pour remplacer toutes les fonctions antérieures. Les rapprochements qualifiés et les observations qui ont d’autres soutiens restent protégés.

Terra et Sol ont reçu la même consigne et les mêmes passages sur les rapports n° 931 et 3527. Le premier donne les mêmes douze fonctions avec les deux modèles. Les deux rattachements de fédération qui restent ambigus retardent l’admission. Pour le second, les 34 fonctions se conservent et Sol rattache correctement le porte-parolat à la FFMISD et la vice-présidence à Mob’In. Les deux essais Sol coûtent 0,059906 USD. Les autorisations peuvent sélectionner ce modèle lorsqu’il apporte une amélioration vérifiée. Le journal parisien affiche 1,627128 USD réglés et zéro réservation restante. [Fonctions et organismes publiés par Mob’In](https://mobin-solutions.fr/rencontre-nationale-de-la-diplp-mobin-prend-la-parole/)

Le tome IV de l’avis n° 462 passe de 29 à 48 fonctions. Le contrôle a constaté l’attribution historique d’un mandat de député à la FNADE. Le retrait éditorial masque cette preuve publique pour le SHA et le repère approuvés. La fonction de coordination du collectif Rénovons a conservé sa clé lors de la correction d’organisme. Le rejeu du reçu en base n’a déclenché aucun nouvel appel. Sur la copie PostgreSQL, une réponse simulée qui réintroduit la fonction erronée ne remplace pas le lot admis. Le retrait ordinaire avec l’ancienne clé de la fonction corrigée laisse les 47 autres fonctions visibles. Le retrait par URL masque les fonctions du tome. [Tome IV de l’avis n° 462](https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0462-tIV.html)

Le tome IX retrouve ses vingt fonctions historiques, dont trois corrections de libellé, et ajoute dix-sept fonctions. Le rôle d’Arnaud Torres à l’ANR est corroboré par la délégation officielle. Les preuves des 34 fonctions du rapport n° 3527 et les retraits ont été vérifiés avec le reçu Sol. La prévisualisation compte 1 114 fonctions publiques de l’Assemblée et quarante éditions issues de Responses. Elle conserve les seize rapprochements qualifiés et leurs preuves. Sept éditions de la cohorte attendent encore l’arbitrage de fonctions scindées, de rattachements ou de transcriptions. [Tome IX de l’avis n° 462](https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0462-tIX.html) · [Délégation ANR de septembre 2024](https://anr.fr/fileadmin/documents/2024/DS-FLORIANI-Daniela-11092024.pdf)

#### Séparer les fonctions attestées au même repère

Une décision de retrait éditorial peut ajouter deux clés ou plus dans `Retirements:<indice>:Successors`. Les fonctions doivent être attestées pour la même personne au même repère primaire et dans l’édition de l’empreinte approuvée. Chaque fonction garde sa clé. L’ancienne clé permet de retirer toutes les fonctions qui en sont issues. Le retrait d’une seule fonction conserve les preuves des autres. Une nouvelle lecture de cette édition reprend cette filiation. L’absence d’un successeur ou sa répétition dans la réponse brute conserve l’édition courante.

Le tome II de l’avis n° 462 passe de 39 à 57 fonctions. Le reçu conserve 29 fonctions historiques, corrige sept rattachements à clé constante, distingue les deux fonctions de chacune des deux lignes scindées et ajoute 17 autres fonctions. La ligne du paragraphe 23 ne suffit pas à attribuer un intitulé et fait l’objet d’un retrait éditorial. Le rejeu documenté conserve les seize rapprochements Assemblée et leurs deux preuves. Sur une copie PostgreSQL, un successeur manquant ou proposé deux fois, dans les deux ordres, laisse les 57 fonctions en place. Le retrait ciblé d’un successeur ramène le total à 56. Le retrait de son ancienne clé ramène le total à 55. Le retrait de l’autre ancienne clé masque ses deux successeurs et leurs preuves. [Tome II de l’avis n° 462, liste des personnes auditionnées](https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0462-tII.html#_Toc256000035)

Le rejeu du reçu enregistré publie l’édition en prévisualisation sans nouvel appel OpenAI. L’API sert les quatre preuves des fonctions scindées depuis la base de qualification. Le sigle FNSEA et le nom complet avaient produit deux identifiants pour Laurent Saint Affre. À ce stade, la prévisualisation totalisait 1 132 fonctions publiques pour 41 éditions issues de Responses.

La projection rattache les fonctions issues d’une scission approuvée à la personne attestée sur la ligne. Les deux identifiants de Laurent Saint Affre ouvrent sa fiche de référence. Elle affiche les deux fonctions et leurs preuves séparées. La reconstruction du tome II sur une copie intégrale retrouve les 57 fonctions, les repères, les extrémités et les seize rapprochements intersources. Un retrait ciblé masque la fonction retirée et le lien d’identité fondé sur cette preuve, et laisse l’autre fonction accessible. Le retrait de la ligne historique masque les fonctions qui en sont issues. Le test PostgreSQL vérifie aussi le remplacement d’une preuve lorsque la personne conserve une autre fonction attestée et le cas d’un rapprochement indépendant déjà confirmé.

#### Continuité des preuves et organismes mentionnés

La consigne 5 précise que l’organisme associé à une fonction s’établit par son propre libellé et que l’affiliation d’une personne ne s’étend pas aux lignes voisines. Un poste répété cite la dernière occurrence lorsque celle-ci atteste la même fonction et le même organisme. Les versions utilisées par les reçus précédents restent disponibles.

Les tomes I, V et X passent respectivement de 28 à 43, de 26 à 60 et de 8 à 51 fonctions avec Sol. Le tome I distingue la présidence du groupe Monde rural de la responsabilité exercée auprès de la FNSEA. Il omet deux fonctions de la Confédération des acteurs du tourisme retrouvées par un essai à 45 propositions. Le tome V conserve la preuve Coop FR et retrouve la présidence de l’opération Milliard comme une fonction distincte. Le tome X rattache le commandement de Patrice Bellon au service militaire adapté et laisse deux rattachements locaux à France Travail sans fonction admise. [Tome I](https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0462-tI.html#_Toc256000023) · [Tome V](https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0462-tV.html#_Toc256000049) · [Tome X](https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0462-tX.html#_Toc256000075)

Le worker reproduit à l’octet près les trois requêtes des reçus payés. Sur la copie PostgreSQL, chaque admission a son reçu de projection. Les retraits par observation et par URL laissent les 16 rapprochements et leurs preuves accessibles et expurgent la réponse concernée. Le rejeu en prévisualisation porte le total des auditions de l’Assemblée à 1 224 fonctions publiques et 44 éditions issues de Responses. Les essais de cette consigne et de ses variantes coûtent 0,341342 USD. Le journal de Paris affiche 2,277338 USD réglés sur 10 USD et zéro réservation.

Au premier essai, le rapport n° 931 demandait de préciser les organismes de deux fédérations. La réponse du tome VII attribuait la présidence de Manche numérique à une autre personne que son titulaire documenté. Celle du tome VIII fusionnait deux fonctions et altérait la casse du libellé cité au paragraphe 58. [Convention Manche numérique de juin 2024](https://www.cherbourg.fr/fileadmin/user_upload/Ma_ville/Vie_politique/actes_reglementaires_du_CCAS/CA_du_CCAS/DEL2024_089_Approb_Conv.Acces_centrale_achat_Manche-numerique.pdf) · [Tome VIII](https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0462-tVIII.html#_Toc256000049)

La relecture du rapport n° 931 confirme que la fédération de la chimie mentionnée sous Force ouvrière et la fédération Chimie mines textile énergie mentionnée sous la CFTC sont les organismes où les deux personnes exercent leur fonction. Le compte rendu de l’Assemblée et la publication de Force ouvrière donnent les noms complets. Le reçu Terra conservé reprend les libellés de l’annexe et publie douze fonctions, qui conservent chacune leur passage de preuve. Le rejeu et les retraits ont été vérifiés sur une copie intégrale avec les seize rapprochements précédents. La prévisualisation passe à 45 éditions issues de Responses et 1 236 fonctions. [Rapport n° 931, annexe des auditions](https://www.assemblee-nationale.fr/dyn/17/rapports/cion-soc/l17b0931_rapport-fond.pdf#page=71) · [Publication de Force ouvrière](https://www.force-ouvriere.fr/congres-la-fedechimie-fo-mobilisee-pour-le-salaire-et-la) · [Compte rendu de l’Assemblée](https://www.assemblee-nationale.fr/dyn/opendata/CRCANR5L17S2025PO865164N039.html)

La consigne 6 distingue deux responsabilités indépendantes sur une même ligne et demande de vérifier le rattachement lorsqu’un titre de direction apparaît plusieurs fois. Sur le tome VII, Sol restitue 28 fonctions contre 22 précédemment. Il attribue les trois fonctions mises en cause à Orange, Bouygues Telecom et Altice-SFR en conservant leurs clés historiques. La présidence de Manche numérique est rattachée à Antoine Delaunay. Sa fonction de conseiller départemental reste absente de la réponse. Le tome VIII passe de 15 à 63 fonctions. Les quatre corrections conservent leur ancienne clé et les deux fonctions de Denis Saussereau sont distinguées aux repères exacts. [Tome VII](https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0462-tVII.html#_Toc256000047) · [Tome VIII](https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0462-tVIII.html#_Toc256000049)

Les deux requêtes du worker sont identiques aux requêtes payées. Les preuves, les retraits par observation et par URL et la conservation des seize rapprochements ont été vérifiés sur la copie intégrale. Le rejeu des réponses archivées porte la prévisualisation à 1 290 fonctions publiques et 47 éditions issues de Responses. Le journal de Paris affiche 2,398718 USD réglés sur 10 USD après les deux essais de la consigne 6, pour 0,121380 USD.

L’inventaire indépendant des 61 éditions que la collecte structurelle a classées comme vides retrouve 47 annexes d’auditions contenant des fonctions nominatives. Les formats comprennent notamment les titres « Personnes entendues » et les listes de personnes auditionnées par un rapporteur pour avis. Une autre annexe mêle auditions et contributions écrites. Pour les treize autres rapports, l’inventaire ne suffit pas à établir l’absence d’annexe. La bascule de la collecte suit la qualification de ces formats et de leurs passages professionnels admissibles. [Avis n° 459, tome I](https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0459-tI.html) · [Rapport n° 474](https://www.assemblee-nationale.fr/dyn/opendata/RAPPANR5L17B0474.html)

#### Titres et listes retrouvés dans les archives

Sur les 108 HTML archivés, la collecte retrouve 90 éditions avec une annexe ancrée et des paragraphes, contre 48 auparavant. Les 1 744 passages sélectionnés dans les 47 éditions déjà admises sont identiques au rejeu. Les titres « Personnes entendues » et les variantes pour les rapporteurs pour avis exploitent les mêmes repères. Dans le tome IX de l’avis n° 471, la collecte s’arrête au titre « Déplacement ». Dans les tomes II et III de l’avis n° 472, elle s’arrête aux contributions écrites ou au questionnaire. Les passages de 37 des 42 éditions supplémentaires restent à qualifier. [Tome IX de l’avis n° 471](https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0471-tIX.html) · [Tome II de l’avis n° 472](https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0472-tII.html) · [Tome III de l’avis n° 472](https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0472-tIII.html)

Les passages professionnels sélectionnés dans le tome I de l’avis n° 459, le tome II de l’avis n° 472 et les rapports n° 468 (annexe 28), 474 et 3531 établissent respectivement 9, 16, 7, 11 et 13 fonctions avec Sol. Terra, avec les mêmes passages du rapport n° 474, reprend les onze fonctions et rattache en plus la fonction de préfet de la région Occitanie à la préfecture départementale de Haute-Garonne. Le reçu Sol conserve le rattachement départemental attesté. Les six requêtes rejouées sont identiques aux requêtes payées. Elles ont coûté 0,090656 USD. Le journal de Paris affiche 2,489374 USD réglés sur 10 USD et zéro réservation. [Rapport n° 474, annexe des auditions](https://www.assemblee-nationale.fr/dyn/opendata/RAPPANR5L17B0474.html#_Toc256000004)

La copie intégrale de PostgreSQL conserve les 16 rapprochements déjà qualifiés et leurs deux preuves. Elle vérifie les retraits individuels et d’URL pour chaque édition ainsi que le retrait de la preuve du nouveau rapprochement du rapport n° 3531. Le rejeu des réponses archivées sur la base de prévisualisation publie 56 fonctions sans appel supplémentaire. Le total atteint 52 éditions issues de Responses, 1 346 fonctions publiques de l’Assemblée et 17 rapprochements qualifiés. [Rapport n° 3531, annexe des auditions](https://www.assemblee-nationale.fr/dyn/opendata/RAPPANR5L17B3531.html#_Toc256000009)

Le titre « personnes auditionnées ou rencontrées » rend accessibles 137 paragraphes du tome II de l’avis n° 459. Dans les trois annexes mixtes, la capture exige un intertitre distinct pour les contributions écrites et s’y arrête. L’ancre du titre identifie l’annexe même lorsque le numéro de l’annexe possède sa propre ancre. Les rapports n° 3291 (annexe 20), 3498 et 3549 donnent respectivement 14, 8 et 5 paragraphes. Ces relevés décrivent la structure des annexes et précèdent la sélection des passages professionnels. [Avis n° 459](https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0459-tII.html#_Toc256000039) · [Rapport n° 3291](https://www.assemblee-nationale.fr/dyn/opendata/RAPPANR5L17B3291-tIII-a20.html#_Toc256000025) · [Rapport n° 3498](https://www.assemblee-nationale.fr/dyn/opendata/RAPPANR5L17B3498.html#_Toc256000008) · [Rapport n° 3549](https://www.assemblee-nationale.fr/dyn/opendata/RAPPANR5L17B3549.html#_Toc126242167)

Sur les 108 HTML archivés, 94 éditions ont désormais une annexe ancrée avec des paragraphes. Toutes les sections ancrées auparavant repérées conservent leurs localisateurs. Les 1 801 passages des 52 éditions publiées via Responses sont identiques au rejeu, et le lecteur historique restitue les mêmes affiliations sur les 108 archives.

La comparaison avec les liaisons actives en prévisualisation identifie huit éditions encore inédites parmi les 37 restantes pour la première extension. Le lecteur retrouve 36 paragraphes, six entrées de liste et les citations et localisateurs de 33 fonctions annotées manuellement. À consigne, schéma et effort élevé identiques, Sol et Terra retrouvent chacun les 33 fonctions avec les mêmes titulaires, intitulés, organismes et localisateurs, sans proposition supplémentaire. L’ancien lecteur donne zéro fonction sur ces huit éditions. Les 16 réponses sont complètes. Sol coûte 0,053492 USD et Terra 0,023780 USD, soit 0,077272 USD au total. Le journal parisien clôt cette comparaison à 2,566646 USD réglés sur 10 USD et zéro réservation. [Licence des données ouvertes de l’Assemblée](https://data.assemblee-nationale.fr/licence-ouverte-open-licence)

Lors d’une collecte sans autorisation configurée, un rapport déjà rattaché à une analyse ou à une capture en file conserve son édition sans téléchargement ni appel au lecteur historique. La transaction d’acceptation vérifie encore ce rattachement pour les collectes concurrentes. L’import planifié avance comme pour une édition inchangée. Sur PostgreSQL isolé, l’import manuel et l’import planifié après capture conservent l’identifiant et le localisateur de la preuve. Après retrait par URL, un nouvel import renvoie `withdrawn` et la preuve reste masquée. Seul l’import initial télécharge le rapport.

Le rejeu des huit réponses Terra sur la copie intégrale produit huit reçus de projection. Le graphe restitue les 33 nouvelles preuves. Pour chaque édition, le retrait d’une observation masque sa fonction, puis le retrait de l’URL reste effectif après rejeu. Les deux opérations laissent les 17 rapprochements Assemblée–DILA et leurs preuves accessibles. Dans un essai séparé sur cette copie, le retrait d’une preuve d’audition déjà rapprochée dans l’annexe 16 du rapport n° 3291 révoque son lien. Les 16 autres conservent leurs deux repères.

Sur la base de prévisualisation, le même rejeu porte le total à 60 éditions issues de Responses et 1 379 fonctions publiques de l’Assemblée. Les 33 preuves répondent en HTTP 200 avec les clés, repères et empreintes attendus. Les fiches de deux personnes affichent les données sur le frontend. Les 17 rapprochements déjà qualifiés gardent les mêmes identités et les mêmes preuves. Le rejeu utilise uniquement les réponses conservées lors de la comparaison.

#### Retrait du lecteur d’affiliations de l’Assemblée

L’examen des 108 éditions projetées retrouve les 1 379 fonctions publiques dans les 60 éditions traitées par Responses. Les 48 autres éditions ne portent aucune fonction publique. Le retrait des règles lexicales, du lecteur des rapports d’information et de l’admission directe enlève 218 lignes C# nettes du backend. Le connecteur conserve le catalogue, les contrôles du document et la capture des passages autorisés. Le rejeu des 60 éditions a comparé 1 843 passages, avec les mêmes textes, repères, entrées de liste et notes.

La collecte enregistre les rapports en attente d’autorisation dans la file PostgreSQL avec leurs métadonnées et leur empreinte. La recherche d’affiliation lit les preuves déjà publiées. Un résultat indéterminé reste incomplet. Après autorisation, le worker relit le document et prépare les seuls passages approuvés. La mise en file vérifie le bail et la génération sous verrou. Le test d’intégration reprend une ancienne attente devenue inactive, confirme le report sans autorisation, rejette une écriture tardive de l’ancienne génération et publie après autorisation. Le retrait par URL masque ensuite la preuve.

Les 48 attentes sont enregistrées sur la copie intégrale et en prévisualisation. Le dernier inventaire retrouve des paragraphes sous une ancre pour 34 de ces éditions. La reconstruction des 108 éditions sur la copie conserve les 1 379 fonctions et leurs preuves, les 17 rapprochements avec leurs deux pièces et les cinq retraits existants. Un retrait ciblé dans l’annexe 16 du rapport n° 3291 révoque son lien et laisse les 16 autres intacts. Le journal de qualification reste à 2,566646 USD réglés et zéro réservation.

#### Admission de trois annexes mixtes

Sol et Terra ont reçu les mêmes 21 paragraphes professionnels des annexes mixtes avec la consigne 6 et un effort élevé. Dans l’annexe 20 du rapport n° 3291, les deux réponses donnent huit fonctions, dont deux responsabilités distinctes d’Youssef Achour chez Upcoop. Terra est retenu à résultat égal pour son coût. Dans le rapport n° 3498, Terra restitue les dix fonctions annotées. La onzième proposition de Sol correspond à une adhésion au Synea. Dans le rapport n° 3549, Sol conserve en un seul intitulé le mandat de Ghizlane Ruf et la précision sur ses relations avec le secteur privé. Terra les répartit en deux lignes. Sol est retenu pour les cinq fonctions de ce rapport. Les six réponses ont coûté 0,042607 USD. [Rapport n° 3291](https://www.assemblee-nationale.fr/dyn/opendata/RAPPANR5L17B3291-tIII-a20.html#_Toc256000025) · [Rapport n° 3498](https://www.assemblee-nationale.fr/dyn/opendata/RAPPANR5L17B3498.html#_Toc256000008) · [Rapport n° 3549](https://www.assemblee-nationale.fr/dyn/opendata/RAPPANR5L17B3549.html#_Toc126242167)

Le rejeu des réponses archivées a produit trois reçus de projection sur la copie intégrale. Chaque retrait d’observation masque la preuve ciblée et expurge la capture et la réponse liées. Le retrait de chaque URL reste effectif après rejeu. Les 17 rapprochements Assemblée–DILA conservent leurs identités et leurs deux preuves. Les 23 fonctions ajoutées répondent en prévisualisation avec leur clé, leur repère et leur empreinte de document. Le total atteint 1 402 fonctions publiques, 63 éditions issues de Responses et 45 rapports en attente.

#### Fonctions des personnes auditionnées ou rencontrées dans l’avis n° 459

La comparaison porte sur 115 paragraphes et 82 références annotées du tome II. Avec la consigne 6, Sol donne 55 concordances strictes et deux écarts de transcription. Terra donne 53 concordances strictes. La relecture relève notamment un thème de rencontre inclus dans le libellé de l’EBAF, une coprésidence de comité de parents et cinq pertes de précision géographique. Les deux appels coûtent 0,120608 USD. [Annexe de l’avis n° 459](https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0459-tII.html#_Toc256000039)

La consigne 7 précise le rattachement au sein des délégations, le périmètre des fonctions et la distinction entre lieu, sujet et organisme de la personne. Sur les mêmes paragraphes, Terra rend 79 affiliations étayées, dont 57 concordances strictes et 22 formulations équivalentes. L’EBAF retrouve son libellé, les précisions géographiques sont conservées et la coprésidence du comité de parents est écartée. Les trois écarts de couverture correspondent à une occurrence redondante et à deux rattachements implicites. Les affiliations biographiques sont conservées comme fonctions citées dans l’annexe. L’appel coûte 0,030276 USD. Les neuf appels de cette qualification totalisent 0,193491 USD et le journal parisien affiche 2,760137 USD réglés sur 10 USD.

Le worker reproduit à l’octet près la requête payée de la consigne 7 et les trois requêtes retenues de la consigne 6. Sur la copie intégrale, le rejeu de l’avis produit son reçu et vérifie les 79 repères dans le graphe. Le retrait d’une observation masque sa preuve et laisse les autres fonctions visibles. Le retrait de l’URL reste effectif après rejeu et les 17 rapprochements déjà qualifiés gardent leurs deux preuves. Le même rejeu en prévisualisation porte le total à 1 481 fonctions publiques sur 64 éditions issues de Responses, avec 44 rapports en attente. L’API restitue les 102 preuves des quatre annexes avec leur clé, leur repère et leur empreinte exacts. Les 111 tests ciblés passent.

#### Annexe 1 du rapport n° 3547

La collecte retrouve le HTML d’origine avec la même empreinte. Terra lit les six paragraphes annotés et les deux listes d’organismes. Les six fonctions concordent avec la relecture documentaire, avec leurs organismes et leurs repères. L’appel coûte 0,006163 USD. Le rejeu du reçu exact ajoute les six preuves sur la prévisualisation. Les 17 rapprochements déjà qualifiés gardent leurs deux preuves et une nouvelle capture réutilise la même interprétation. Dans une transaction annulée, le retrait d’une observation masque l’arête ciblée et laisse lisible sa voisine. [Annexe des auditions](https://www.assemblee-nationale.fr/dyn/opendata/RAPPANR5L17B3547.html#_Toc256000025)

### Journal officiel — Délégations de signature et maintien en détachement

Le lecteur de référence est celui de `a3f6a8a`. Le rejeu soumet les mêmes segments XML à `ReadArticle` et à Responses avec `gpt-6.2-sol` en raisonnement élevé. Les onze articles de référence proviennent du stock DILA du 8 novembre. Quatre articles de l’édition du 8 décembre servent d’essai indépendant. [Stock officiel](https://echanges.dila.gouv.fr/OPENDATA/JORF/Freemium_jorf_global_20261108-140000.tar.gz) · [Édition quotidienne](https://echanges.dila.gouv.fr/OPENDATA/JORF/JORF_20261208-002515.tar.gz)

| Articles comparés | Bénéficiaires attendus | Parseur | OpenAI avec la consigne révisée |
|---|---:|---:|---:|
| Deux articles du ministère de la Justice | 51 | 16 | 51 |
| Délégations individuelles et maintien en détachement, avec cinq articles d’attributions générales | 4 | 3 | 4 |
| Deux articles nominatifs de l’édition du 8 décembre, avec une abrogation et un article de publication | 17 | 0 | 17 |

Au premier essai, OpenAI retrouve les 51 bénéficiaires du ministère de la Justice. Sur le premier article, il laisse vide le localisateur de la clause commune. La consigne révisée lui demande d’indiquer le segment qui désigne la personne et la plage qui confère le pouvoir. Le rejeu retrouve les 19 identifiants historiques avec leurs passages, la date d’effet du maintien au 1ᵉʳ septembre 2025 et les deux alinéas d’une délégation jusqu’alors muette. Il relève aussi une extension de pouvoir pronominale pour une bénéficiaire déjà comptée. Les articles d’attributions, d’abrogation et de publication ne donnent aucun bénéficiaire supplémentaire. [Liste du ministère de la Justice](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000050055609) · [Délégation à deux alinéas](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000050479240) · [Maintien en détachement](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000052143740) · [Édition du 8 décembre](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000055201788)

La consigne révisée coûte 0,067160 USD sur quatre appels. Les essais terminés coûtent ensemble 0,122882 USD. Une tentative sans réponse exploitable conserve 0,135130 USD de réservation et n’a pas été relancée. Le relevé agrégé et les empreintes des entrées sont dans `jorf-responses-qualification.tsv`.

#### Import JORF avec la file documentaire

L’interprétation 27 capture les articles de mesure après vérification de leur appartenance au texte officiel. PostgreSQL conserve l’archive préparée et les articles en attente. Le worker réutilise la file documentaire et son budget partagé. L’archive entre dans le même chemin d’acceptation et de projection que l’interprétation 26 lorsque toutes ses lectures sont disponibles. Un retrait fournisseur prend effet dès la collecte de son manifeste.

Sur une base isolée, un stock de référence conserve sa preuve pendant l’attente d’une édition quotidienne. Au plafond de 10 USD, la demande reste en file avec zéro soumission. Le rejeu des réponses collectées le 8 décembre publie 17 décisions supplémentaires. Une édition ultérieure retire huit décisions avant la fin de ses propres analyses. La liaison de la réponse retirée est révoquée et son contenu expurgé. Le rejeu de l’édition précédente laisse les huit décisions retirées.

Un appel réel dans le budget commun a ensuite traité un article du stock pour un maintien en détachement. PostgreSQL conserve la réponse. La décision projetée reprend l’identifiant historique et la date d’effet du 1ᵉʳ septembre 2025. Le rejeu retourne la même édition. L’unique appel coûte 0,002920 USD. [Arrêté de maintien](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000052143740)

Le parcours 27 a été qualifié avec l’ancien réglage `Canonical__JorfResponses__Enabled=true`. L’interprétation 31 a basculé les délégations de signature et les maintiens en détachement. L’interprétation 33 confie aussi les nominations et fins de fonctions institutionnelles à la file documentaire et retire ce réglage.

#### Préparation et reprise du stock de novembre

Le stock officiel du 8 novembre a mis en file 170 745 articles candidats aux deux types de mesures. La vérification locale a encodé toutes les requêtes avec zéro soumission OpenAI. Le collecteur conserve les segments dans les captures documentaires et la liste des articles dans l’archive en attente. PostgreSQL vérifie l’état des demandes avant la lecture de l’archive. Deux reprises du stock ont rendu le résultat `analysis-pending` en 1,03 et 1,10 seconde, avec zéro téléchargement. L’assemblage final lit les réponses par groupes et vérifie leur liaison aux captures.

Le collecteur abandonne le plafond calculé sur la taille estimée des objets de l’archive. Le rejeu PostgreSQL a conservé les 17 décisions ajoutées, la prise d’effet des huit retraits et la réutilisation des réponses.

#### Activation sur une collecte existante

Quand l’édition de stock annoncée correspond au stock complet déjà admis, la collecte automatique le reprend comme base, ainsi que les éditions quotidiennes déjà réglées. Une interprétation explicitement mise en file reste éligible à la reprise. La collecte d’un nouveau stock et les retraits fournisseur suivent le contrôle normal de remplacement.

Le rejeu par `import jorf auto` a conservé le stock et une édition quotidienne de version 26, avec leurs identifiants de preuve. Il a admis la première édition analysée et ses 17 décisions, puis l’édition suivante en réutilisant trois réponses documentaires et en appliquant huit retraits. Cette seconde édition a consommé zéro nouvel appel. Le même essai a repris une réinterprétation du stock explicitement mise en file.

#### Nominations et fins de fonctions institutionnelles

Le rejeu a comparé le lecteur 26 et Sol en raisonnement élevé sur les mêmes articles XML de trois arrêtés de référence et sur une édition indépendante. OpenAI retrouve les 31 décisions historiques, leurs dates d’effet et les passages qui donnent les 31 identifiants historiques. L’édition indépendante apporte une nomination d’un service pénitentiaire, explicite après l’introduction « Par arrêté », absente de la sortie du parseur. La reconduction et les articles de publication restent hors du résultat. [Nominations de novembre](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000052987678) · [Nominations d’octobre](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000052372956) · [Dates communes et exception](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000048991170) · [Édition indépendante](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000055233787)

Les trois appels coûtent 0,039092 USD dans le budget commun. Les réponses ont ensuite été rejouées dans la file documentaire avec l’interprétation 28. Pendant l’attente, les décisions historiques restent accessibles. Après acceptation par PostgreSQL et projection, les 31 décisions gardent leurs identifiants, leurs dates, leurs passages et leurs références. Les 29 preuves d’émetteur de cabinet sont identiques. L’édition indépendante apporte la nomination supplémentaire. Le rejeu du stock réutilise les réponses et les archives préparées avec l’interprétation 27 gardent leur version.

La réinterprétation d’une édition déjà admise en version 27 réutilise ses quatre réponses sans soumission supplémentaire. Le manifeste suivant retire huit décisions avant la fin de ses analyses. Les deux versions révoquent leurs liaisons et la réponse commune est expurgée. Un rejeu de l’édition antérieure laisse les huit décisions retirées.

Sur le stock complet du 8 novembre, la collecte standard produit 11 880 identifiants de nomination ou de fin de fonctions. La version étendue en produit directement 315, dont 274 nominations gouvernementales et 41 nominations par arrêté avec preuve d’émetteur. Elle capture les 7 861 articles qui portent les 11 565 autres identifiants pour les soumettre à Responses. Ce périmètre comprend 8 018 faits d’arrêtés, 3 527 de décrets et 20 de décisions. Parmi eux, 5 669 ont une date d’effet et 2 643 portent une preuve d’émetteur. L’inventaire compare la collecte avant analyse.

Les six articles indépendants couvrent les trois types d’actes, les nominations collectives, les preuves d’émetteur et une clause de publication. Sol rend les dix identifiants historiques avec leurs dates et leurs preuves identiques, et ne relève aucun fait dans la clause de publication. Il propose également de classer une radiation du corps des magistrats comme fin de fonctions. Cette clause atteste la sortie d’un corps. La fin de la fonction précédemment exercée demande une preuve propre. Les six réponses coûtent 0,025554 USD. [Décret de nomination](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000054659042) · [Arrêté collectif](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000050960388) · [Décision de nomination](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000054427929)

La consigne de l’interprétation 33 exige une fin explicite de la fonction. Sur ces six articles, elle restitue les dix décisions historiques à l’identique et écarte la radiation. Les réponses coûtent 0,021862 USD. Sur PostgreSQL, le rejeu compare les empreintes exactes des requêtes, maintient les dix preuves visibles pendant l’attente et retrouve les mêmes décisions, dates, références et preuves d’émetteur après projection. Le retrait d’une nomination de cabinet reste effectif après réimport et les neuf autres preuves restent visibles.

Le titre du texte publié détermine le périmètre de l’article après la jointure DILA. La collecte couvre aussi les articles dont le titre est absent, abrégé ou différent. L’attribution d’une preuve d’émetteur suit les règles d’ancrage précédentes. Le parseur institutionnel est retiré. Sur le stock complet, l’interprétation 33 conserve les mêmes 238 601 articles candidats et les mêmes 315 décisions directes avec leurs preuves. Les 274 nominations gouvernementales et les 41 nominations des douze arrêtés de composition du cabinet du Premier ministre suivent leurs lecteurs dédiés.

#### Corpus pour les arrêtés de composition du cabinet du Premier ministre

Le stock DILA du 8 novembre a fourni 29 articles et clauses issus des douze arrêtés pris en charge par le lecteur dédié. Le rejeu hors réseau de l’interprétation 33 conserve les 41 identifiants historiques, leurs dates, leurs passages et leurs preuves d’émetteur. Le décodage institutionnel existant restitue les mêmes 41 preuves à partir de lignes structurées de référence ancrées dans les articles.

La revue des passages distingue 129 nominations explicites, dont 88 supplémentaires, et quatre fins de fonctions. Douze clauses de publication restent sans décision. La comparaison fixe les octets transmis avant les appels et garde à part les dates manquantes, l’intérim qui cite la titulaire d’un poste, et le bénéficiaire que le texte désigne par une initiale. Ces cas seront évalués séparément lors de l’admission.

Les deux modèles ont reçu les mêmes 29 entrées et le même schéma institutionnel, avec raisonnement élevé. Les 58 réponses ont été conservées dans le budget commun. Après conversion par le décodeur JORF, Terra et Sol retrouvent les 41 identifiants historiques avec leurs dates, passages, références et attestations d’émetteur. Chaque modèle produit 133 propositions. Terra retrouve 131 lignes de référence et Sol 132. Terra conserve un grade dans le nom d’un bénéficiaire. Les deux modèles omettent le point d’une initiale imprimée. Aucun ne transforme une clause de publication en décision. Les réponses et leurs empreintes sont conservées avant le rejeu de publication.

| Modèle | Preuves historiques exactes | Lignes conformes après décodage | Coût des 29 appels |
| --- | ---: | ---: | ---: |
| Terra | 41 sur 41 | 131 sur 133 | 0,076955 USD |
| Sol | 41 sur 41 | 132 sur 133 | 0,178534 USD |

La consigne précisée conserve les initiales telles qu’imprimées et laisse le grade dans l’extrait. Sur l’article de 54 décisions, les deux modèles restituent les 54 lignes de référence. Sur les 29 articles, Terra avec cette consigne retrouve les 133 décisions et les 41 preuves historiques exactes. Ses 29 appels coûtent 0,076424 USD. L’essai Sol supplémentaire coûte 0,039112 USD. Après ces 88 appels, le journal partagé de la journée comptable totalise 3,528635 USD, avec zéro réservation restante.

L’interprétation 34 transmet les articles des arrêtés de composition du cabinet du Premier ministre à Terra et supprime le parseur spécialisé, soit 26 lignes applicatives nettes. Les anciennes demandes institutionnelles conservent leurs corps de requête. Un changement de cabinet dans les passages cités empêche d’attribuer la preuve du signataire à la nomination d’un autre cabinet. Les intertitres de pôle relevant du même cabinet conservent cette preuve. Le rejeu PostgreSQL du sous-ensemble officiel retrouve les 29 requêtes fournisseur à l’octet près. Les 41 preuves restent visibles pendant l’attente et la projection publie 92 décisions supplémentaires après la dernière réponse. Le même import réutilise la version admise. Le retrait d’une observation et celui d’un article distinct laissent les autres preuves intactes. La reconstruction conserve les deux retraits sans soumission au fournisseur. Les 41 clés historiques figurent dans la révision 10 de la prévisualisation. La publication des réponses du nouveau lecteur a été qualifiée sur le sous-ensemble isolé.



#### Périmètre du cabinet du Premier ministre sur le stock intégral

Le rejeu hors réseau de l’archive DILA du 8 novembre d’empreinte `6e09df4105f15b62ff363c74c39637e1c9007a801aa8cca2f4bbeddb27edeb1a` retrouve les 274 décisions gouvernementales directes et les 238 601 autres articles institutionnels à l’identique. Les 29 demandes de lecture qualifiées conservent leurs octets. L’interprétation 34 capture 1 880 articles rattachés à 790 arrêtés de composition du cabinet du Premier ministre, publiés entre le 1er février 1990 et le 23 octobre 2026.

Les 1 851 articles restants tiennent chacun dans le format de transport. La somme de leurs réservations maximales serait de 101,41 USD si toutes restaient engagées. Le règlement dépend de l’usage réel de chaque requête. Le budget partagé peut différer des demandes au cours de la campagne. L’acceptation d’une édition complète attend toutes ses demandes. Une édition quotidienne remplace uniquement les articles qu’elle désigne après la date du stock courant. Ces deux trajets ne fournissent pas de correction partielle de l’ancien stock à sa date d’origine.

Un second corpus de 16 articles a été fixé et annoté avant l’appel à Terra. Il répartit les cas entre quatre décennies et inclut quatre listes de 61 à 82 segments. Les seize réponses sont complètes. L’annotation compte 256 mentions. Deux identiques dans un même arrêté correspondent à des répétitions du texte publié, soit 254 décisions distinctes. La revue de la source a également corrigé une annotation qui incluait la limite de durée dans le nom d’une bénéficiaire.

Le décodeur reconnaît déjà les deux dates rendues au format français. Une réponse contient un espace de largeur nulle dans un nom imprimé sans cet espace. Le contrôle du localisateur rejetait alors les 52 lignes de cet article. La normalisation élimine ce caractère dans le nom et pour sa comparaison au passage cité. Le passage publié reste disponible à l’identique. Le rejeu des seize réponses passe de 202 à 254 décisions exactes. Le premier corpus de 29 articles conserve ses 133 décisions et ses 41 preuves historiques. La comparaison supplémentaire coûte 0,101772 USD, pour un total journalier partagé de 3,630407 USD et zéro réservation restante. [Test de décodage des noms JORF](../tests/Demotrack.Tests/JorfCabinetTests.cs)

#### Publication ciblée d’articles du stock

La commande `import jorf stock:articles:<identifiants séparés par des virgules>` associe la sélection au dernier stock intégral accepté et vérifie l’empreinte de son archive. Elle réutilise la collecte, la file d’analyse et le journal de projection du JORF. Les preuves existantes restent consultables pendant l’attente. Seuls les articles sélectionnés sont remplacés à la projection. Si une nouvelle lecture contient des décisions mais perd la clé historique d’une décision ou de sa personne, l’admission conserve l’édition publiée pour que les retraits continuent de s’appliquer. Une édition quotidienne plus récente qui couvre l’article ou son acte prévaut, y compris si elle ne contient aucune décision nominative. L’acceptation d’un nouveau stock rend les corrections de l’ancien stock inéligibles.

Sur PostgreSQL 18, le rejeu de 29 réponses archivées a retrouvé les corps de requête à l’octet près. Les 41 décisions historiques ont gardé leurs clés et leurs preuves, 92 décisions ont été ajoutées et le quotidien témoin hors sélection a gardé son empreinte. Un second import retrouve le lot admis. Le retrait d’une observation reste effectif après reconstruction. Le test d’intégration couvre aussi le remplacement d’un article sans décision, le quotidien reçu après la correction et l’arrivée d’un nouveau stock avant la projection de la correction. Le rejeu n’a envoyé aucune requête à OpenAI.

Sur la base de prévisualisation intégrale, les mêmes 29 réponses archivées ont produit la révision JORF 11. Le reçu `bbb90c84-b57c-8d3f-8ee4-fa3d0f689c41` est arrivé 34,642 s après publication dans RabbitMQ. La lecture publique passe de 40 413 à 40 505 décisions. Les 41 preuves précédentes gardent leurs clés et leurs localisateurs. L’empreinte des décisions hors sélection et les 549 lignes témoins de rapprochement et de preuve concordent. Les fiches de Luc Liogier et de Brieuc Pont répondent HTTP 200 avec les articles qui attestent leur nomination. Le budget partagé demeure à 3,630407 USD réglés et zéro réservation.

Le corpus indépendant de seize articles a suivi le même chemin. Les seize requêtes ont été retrouvées à l’octet près dans le journal des appels et leurs réponses ont été rejouées sans nouvel appel. La révision 12 publie 254 décisions supplémentaires dont le titulaire, la nature, la date d’effet et le segment concordent avec l’annotation indépendante. Le reçu `1002258b-3a07-8752-9533-f61c49971c7c` est arrivé 39,297 s après publication. La prévisualisation compte 40 759 décisions JORF. Les décisions des 29 premiers articles, l’empreinte hors sélection et les 549 lignes témoins concordent. Dans une transaction annulée, le retrait d’une nouvelle décision a masqué sa preuve et préservé une décision de la révision 11. Les 45 articles publiés ont ajouté ensemble 346 décisions. Le reste des arrêtés du stock reste à traiter.

La migration 370 conserve l’intitulé de fonction renvoyé pour les nouvelles décisions institutionnelles dans `ingestion.nominal_decision_observation.extracted_role_title`. La route des décisions l’expose dans `extractedRoleTitle`, à côté du titre de l’acte et des citations. La colonne est nullable et la migration ne recalcule pas les éditions déjà admises. Sur PostgreSQL 18, le rejeu des 29 réponses archivées conserve les 41 clés et preuves historiques et retrouve les 133 intitulés extraits. La route restitue l’intitulé et son passage sur une décision témoin, puis répond 404 après son retrait et la reconstruction. Une décision indépendante sans intitulé extrait garde sa preuve et sa réponse d’origine. Le rejeu utilise les mêmes requêtes sans nouvel appel fournisseur.

Les 100 articles encore inédits de 2026 dans ce stock couvrent 43 arrêtés et 150 segments. Avant l’envoi à Terra, les requêtes natives ont retrouvé les 100 empreintes de l’inventaire intégral et deux relecteurs ont annoté les actes. Terra a retrouvé les 28 nominations et 29 fins de fonctions avec les titulaires, dates d’effet et repères annotés. Les 43 articles sans décision sont restés vides. Les 57 intitulés sont étayés par les segments officiels. Parmi eux, 20 reprennent un pôle explicite et quatre précisent un rattachement au cabinet du Premier ministre déjà indiqué sur le passage.

Les 100 appels ont coûté 0,139237 USD. Le registre parisien totalise 3,7696787 USD réglés et zéro réservation à leur issue. Les corps de requête et les réponses réglées sont disponibles pour reconstruction locale.

La prévisualisation a rejoué les 100 réponses et reçu la projection RabbitMQ `2930d0da-b073-8568-94fb-7a5f9f7dec5f`. La révision JORF 13 ajoute les 57 décisions et porte le stock public à 40 816. Les lectures des décisions hors sélection et les 549 lignes témoins de rapprochement et de preuve concordent. Dans une transaction annulée, le retrait d’une décision de 2026 la masque et conserve les preuves du témoin indépendant. L’API et le frontend présentent l’intitulé extrait avec le titre de l’arrêté et son passage de preuve. [Décision témoin](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000055009648)

Les 86 articles de 2025 encore à traiter couvrent 40 arrêtés et 229 segments. Les requêtes natives retrouvent les 86 empreintes de l’inventaire intégral. Deux relecteurs annotent les actes avant l’envoi à Terra. La comparaison signale 29 noms suivis d’une date dans deux annotations. Les passages officiels confirment les dates d’effet individuelles renvoyées dans ces 29 cas. Après correction des annotations, les 113 nominations et 15 fins de fonctions concordent par titulaire, décision, date d’effet et segment. Tous les intitulés figurent dans les segments cités. Les 40 articles sans décision sont restés vides. [Premier arrêté](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000052262726) · [Second arrêté](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000052380835)

Les 86 appels coûtent 0,135344 USD. À la fin de la campagne, le registre parisien totalise 3,9329397 USD réglés et zéro réservation pour la journée. Les 86 couples requête et réponse ont été exportés depuis PostgreSQL avec leurs empreintes.

La révision JORF 15 rejoue ces 86 réponses et reçoit la projection RabbitMQ `5574e078-27b7-8361-b27c-d47d4d264c58`. Les 128 décisions ajoutées portent la prévisualisation à 41 147 décisions JORF publiques. Les preuves hors sélection et les 549 lignes témoins de rapprochement et de preuve gardent leurs empreintes. Dans une transaction annulée, le retrait d’une observation ne masque qu’une nomination de son article, et le retrait d’un article distinct masque sa décision sans affecter le témoin de la révision 14. La fiche de la conseillère presse affiche l’intitulé extrait et le passage portant sa prise de fonctions le 10 septembre 2025.

Les 72 articles examinés pour 2024 couvrent 38 arrêtés et 302 segments. Le relevé initial a écarté cinq articles dont les décisions étaient déjà publiées. Quatre autres articles étaient des clauses de publication sans décision couvertes par la révision 11. Leurs réponses enregistrées sont reprises pour la comparaison. Le contrôle de version a protégé ces quatre clauses et la sélection de publication contient les 68 articles restants. Les 68 nouveaux appels à Terra coûtent 0,129128 USD. Le registre parisien totalise 4,0620677 USD réglés et zéro réservation à leur issue.

L’article 1 de l’arrêté du 1er octobre 2024 imprime « à compter du 1er octobre » pour une nomination. Le décodeur conserve le jour et le mois dans la citation et laisse la date d’effet canonique inconnue. Les trois autres nominations du même article sont décodées, dont deux avec leur date entière. Les 161 nominations et neuf fins de fonctions concordent par titulaire, décision, date disponible et segment. Tous les intitulés figurent dans les passages cités et les 38 articles sans décision sont restés vides. Les 111 tests JORF passent. [Arrêté du 1er octobre 2024](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000050295042)

Les 68 réponses sélectionnées sont rejouées en prévisualisation sans nouvel appel. Le reçu RabbitMQ `d81b0ceb-b0ab-84cf-b63b-21e9dfa2bf0a` confirme la révision JORF 16. Les 170 décisions ajoutées portent la prévisualisation à 41 317 décisions JORF publiques. Les preuves hors sélection et les 549 lignes témoins gardent leurs empreintes. Dans une transaction annulée, le retrait d’une observation laisse les trois autres nominations de l’article accessibles. Le retrait d’un article distinct masque sa décision et laisse le témoin de la révision 14 visible. Le frontend affiche la nomination et sa preuve avec la date partielle. L’API laisse le champ de date d’effet vide et sert la seconde lecture depuis Redis.

#### Inventaire du parseur historique sur le stock

Le rejeu local sur les 170 745 articles préparés du stock du 8 novembre trouve 28 380 délégations de signature dans 23 904 articles et 153 maintiens en détachement dans 153 articles. Une date d’effet est associée à 28 délégations et 117 maintiens. Les 153 articles de maintien avec décision et 12 articles où le lecteur est muet ont été encodés pour la comparaison. Cet inventaire et son encodage ont consommé zéro appel OpenAI.

Un refus d’accès simulé libère la réservation et conserve l’article en file. Le stock admis reste visible pendant l’attente. Au rejeu après rétablissement de l’accès, le worker reprend la demande et l’édition peut être projetée.

#### Comparaison des maintiens en détachement du stock

La file documentaire traite les 165 articles préparés avec Sol en raisonnement élevé. Les 164 appels coûtent 0,529052 USD dans le budget commun. Un article réutilise une réponse. Le décodeur rejetait 25 réponses qui rendaient la date sous la forme « 1er juin 2025 ». Il accepte désormais ce format du JORF et le convertit au même format canonique que les dates ISO. La migration 345 reprend les réponses déjà conservées. Sur une copie PostgreSQL, 24 demandes deviennent exploitables et aucun nouvel appel n’est effectué.

Sur 164 réponses exploitables au premier passage, 118 décisions restent identiques et 31 gagnent une date d’effet. Sur trois décisions, le nom restitué diffère et la date est reprise du segment précédent. Le passage qui porte le maintien et l’identifiant de preuve restent identiques. Les 19 maintiens supplémentaires correspondent à des bénéficiaires ou des périodes distincts explicitement indiqués dans les articles. Ce passage laisse un article rejeté après une erreur de transcription du nom. [Exemple de périodes distinctes](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000036667943) · [Exemple de date reprise au segment précédent](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000023941540)

#### Bascule des maintiens en détachement

L’interprétation 29 transmet le texte en Unicode et distingue les maintiens successifs des fonctions successives au sein d’un seul maintien. Le document capturé fournit l’identifiant de l’article. Le nom et le passage cité restent ancrés dans ce document. Sur le dernier passage, les 165 articles donnent 172 décisions. Les 153 décisions historiques conservent leurs identifiants, passages et dates déjà établies. Parmi elles, 32 gagnent une date d’effet seule et trois reprennent aussi une graphie plus complète. L’article auparavant rejeté retrouve son nom officiel, son identifiant et la date du 31 janvier 2026. [Article](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000054269137)

Le rejeu PostgreSQL du sous-ensemble conserve les 153 preuves pendant l’attente et après projection. Il publie les 19 décisions supplémentaires. L’identifiant historique permet de retirer une décision dans la nouvelle édition et un rejeu du stock laisse la décision retirée. Le dernier passage coûte 0,445940 USD. Les quatre séries de comparaison coûtent 1,850810 USD au total. Le rejeu PostgreSQL consomme zéro appel externe.

La collecte utilise la file pour les maintiens en détachement et le parseur C# correspondant est supprimé. Les éditions déjà admises servent de base pendant la collecte. Le rejeu reprend les demandes préparées en version 27, conserve quatre réponses lors du passage en version 30 et confirme les huit retraits anticipés. Lorsqu’un stock étendu est déjà admis, son successeur conserve ce périmètre et attend les réponses manquantes si les nouvelles soumissions étendues sont désactivées.

#### Délégations de signature sur le stock historique

L’essai compare 133 articles sélectionnés dans le stock du 8 novembre. Il comprend 28 articles avec une date déjà extraite, 12 articles à nombreux bénéficiaires, 45 autres articles avec une délégation historique et 48 articles où le lecteur est muet. La consigne d’origine de Sol livre 132 réponses exploitables et laisse une tentative en résultat inconnu. Sa réservation reste comptabilisée. Les réponses retrouvent 318 décisions sur 319, dont 317 identiques et une avec une date d’effet supplémentaire.

La revue des écarts confirme 145 délégations supplémentaires, trois erreurs sur une délégation de gestion de titres et deux renvois dont la portée demande une vérification complémentaire. Le maintien de la délégation pendant les permanences est explicite dans une décision historique omise par Sol. [Gestion de titres](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000029213650) · [Délégation de permanence](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000038040275)

Les essais appariés comparent six articles difficiles, dont celui des permanences et celui de la gestion des titres. Terra en raisonnement élevé retrouve les 16 identifiants historiques avec la consigne d’origine pour 0,027538 USD. Il rend encore les trois délégations de gestion. Sol avec la consigne précisée retrouve aussi les 16 identifiants, écarte ces trois lignes et laisse un renvoi à vérifier. Les six réponses coûtent 0,060778 USD. [GPT‑6.1 Terra](https://developers.openai.com/api/docs/models/gpt-6.1-terra)

Le rejeu de la consigne précisée sur les 133 articles donne 503 décisions. Les 319 identifiants historiques et leurs dates déjà établies concordent. Sur ces décisions, 318 restent identiques et une gagne une date d’effet. Les 184 ajouts ont été rapprochés des articles publiés. Parmi eux, 146 concordent avec les résultats revus du premier essai, dont le renvoi de l’article 2 à la délégation explicite de l’article 1. Les 38 autres proviennent d’un article nominatif dont la première requête était restée en résultat inconnu. Le rejeu complet coûte 0,719724 USD, en comptant les six réponses réutilisées. [Délégation initiale](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000002414442) · [Renvoi](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000001630678) · [Liste des 38 bénéficiaires](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000036970375)

Le parcours par défaut utilise cette consigne et le parseur C# des délégations est supprimé. Les 133 requêtes préparées par le worker ont la même empreinte que les requêtes qualifiées. Le rejeu des réponses PostgreSQL maintient les 319 preuves visibles pendant l’attente, puis publie les 184 ajouts. Un retrait appliqué avec l’identifiant historique reste effectif après réimport du stock. Le rejeu de qualification consomme zéro appel externe.

Le parcours quotidien reprend une archive en attente préparée en version 27 et réutilise ses quatre réponses en version 30. L’édition suivante retire huit décisions avant la fin de ses analyses. Le rejeu de l’ancienne édition laisse ces retraits effectifs. Un stock complet déjà admis en version 30 conserve le périmètre institutionnel dans son successeur en version 32 si les soumissions institutionnelles sont désactivées.

#### Publication des délégations et des maintiens sur le stock intégral

L’import ciblé du stock DILA retrouve à l’octet près les 298 requêtes correspondant aux réponses déjà réglées. La prévisualisation rejoue ces réponses sans nouvel appel à OpenAI. Le reçu de projection RabbitMQ `a08a091b-aaac-8729-9b3e-2a877b6df41d` confirme la révision JORF 14. Les 472 décisions historiques gardent leurs identifiants, passages cités et dates déjà établies. La projection ajoute 184 délégations et 19 maintiens, pour 41 019 décisions JORF. Les preuves hors sélection et les 549 lignes témoins de rapprochement et de preuve gardent leurs empreintes.

Dans une transaction annulée, le retrait d’une délégation par sa clé historique et le retrait d’un article de maintien masquent exactement les deux décisions visées. La nomination indépendante reste visible. L’API et le frontend affichent une délégation issue de la liste des 38 bénéficiaires et le maintien daté du 31 janvier 2026. [Délégations](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000036970375) · [Maintien en détachement](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000054269137)

### Décrets de nomination et de composition du Gouvernement

Le stock officiel du 8 novembre contient 274 décisions gouvernementales déjà publiées sur 48 articles appartenant à 44 décrets. Les deux revues à l’aveugle couvrent tous les articles de ces décrets, soit 137 articles et 852 segments natifs. Elles retrouvent les 274 nominations historiques et relèvent 255 nominations et 16 fins de fonctions supplémentaires. Les 48 articles sans décision sont inclus dans la comparaison.

Terra en raisonnement élevé retrouve les 529 nominations et les 16 fins de fonctions par titulaire, décision, date d’effet et segment. Le décodeur institutionnel retrouve les 274 identifiants historiques avec leurs citations, localisateurs et dates. Parmi les 85 variantes d’intitulé, 84 portent sur la typographie. Dans l’autre cas, l’intitulé rattache le haut-commissaire à la même ministre que la phrase de délégation publiée. Les 137 réponses sont conservées avec leurs requêtes et leurs empreintes. Elles coûtent 0,368642 USD. Le registre parisien totalise 4,4307097 USD réglés et zéro réservation. [Décret du 3 septembre 2019](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000039025449)

La prévisualisation avant bascule conserve onze preuves de rapprochement gouvernemental et vingt-deux lignes de liaison nominative. L’API restitue les huit décisions distinctes qui soutiennent ces preuves. Dans une transaction annulée, le retrait d’un article a masqué ses deux preuves et préservé les neuf autres.

Le rejeu sur une copie intégrale publie la révision JORF 17. Le reçu de projection `ed37a8c4-606b-8e21-a9e0-139b10016da4` rend publiques les 545 décisions de la sélection, soit 271 ajouts et un total de 41 588 décisions JORF. Les preuves hors sélection gardent leurs empreintes, ainsi que les 549 lignes témoins de rapprochement et de preuve. Les onze preuves de rapprochement gouvernemental et les vingt-deux lignes de liaison conservent leurs pièces. Le lecteur spécialisé des nominations du Gouvernement est retiré de la collecte, qui réutilise la file documentaire des actes institutionnels. Le trajet backend perd deux lignes au total, migration du retrait comprise.

Sur la copie, le retrait fournisseur d’un article du décret puis son retrait manuel ont été essayés dans deux transactions annulées. Chacun rend inaccessibles deux preuves de rapprochement fondées sur la date de signature. Les nominations de l’article voisin restent publiques. Après annulation, les onze preuves sont de nouveau visibles. Le retrait manuel de l’article 3 du décret du 8 février 2024 masque ses six nouvelles nominations, tandis que les 41 582 autres décisions et les onze preuves de rapprochement restent publiques. L’annulation restitue les six nominations.

La prévisualisation publie la même révision avec le reçu `134d3329-f41f-8041-87e1-f8b793dd9840` et le même total de 41 588 décisions JORF. Les 274 clés historiques et les 549 éléments témoins concordent. Les huit décisions de rapprochement vérifiées par l’API gardent les mêmes citations, localisateurs, dates et références. Les fiches de Marina Ferrari et les deux fiches du décret relatif à Sabrina Agresti-Roubache affichent les trois nouvelles décisions vérifiées. La deuxième lecture de chaque décision provient de Redis. L’annuaire affiche ses cinq rubriques. Le rejeu utilise les 137 réponses archivées sans nouvel appel OpenAI.

Le décret de composition du 8 février 2024 nomme deux fois Sabrina Agresti-Roubache, pour la ville et la citoyenneté. Le décret d’attributions du 6 mars confirme que les deux fonctions sont exercées par la même personne. Les deux décisions sont nouvelles dans Demotrack. Elles conservent chacune leur citation et restent rattachées à deux fiches JORF tant qu’un rapprochement documentaire ne les relie pas. C’est le seul nom répété à l’identique dans un même acte parmi les 545 décisions annotées. [Article de nomination](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000049111527) · [Décret d’attributions](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000049246220)

Les XML du stock officiel confirment la chaîne de preuve. Le visa structuré cite l’identifiant et la date du décret de nomination. Dans la rubrique des signataires, un même bloc associe les deux attributions au titulaire. L’article 1 reprend les deux attributions dans la même proposition nominative. Le prototype compare ces éléments aux 22 décisions publiées de l’acte cité. Une seule paire concorde, aux segments 5 et 7. Le retrait simulé d’une nomination, l’ajout d’un candidat concurrent, l’absence du visa, un nom différent et une autre fonction interrompent le rapprochement. Le décret d’attributions au numérique, qui cite le même acte et porte une seule fonction, sert de témoin indépendant et ne produit aucun lien. [Article d’attributions à la ville et à la citoyenneté](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000049246226) · [Article d’attributions au numérique](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000049246115)

Sur la base de qualification, la recherche existante par référence d’acte et titulaire retrouve les deux décisions et leurs deux observations de personne distinctes. Les observations sont publiques et leurs identifiants concordent avec les sujets des nominations. Le résultat sert au test du raccordement documentaire.

Le lecteur natif du stock peut capturer cette preuve sur demande. Il conserve l’article, le titre des fonctions, le groupe de signature et les visas directs, avec leurs localisateurs et leurs dates. Les entrées répétées, les métadonnées contradictoires et les fonctions tronquées sont écartées. Les 143 tests JORF passent. Le rejeu des 137 requêtes gouvernementales retrouve les mêmes corps et les mêmes clés historiques. La capture tourne hors réseau.

Le rejeu du stock complet dure 162 s et extrait quatre décrets d’attributions. La recherche locale retrouve deux décisions candidates et une seule paire concordante. Les trois autres décrets citent des actes d’attribution et laissent les nominations sans rapprochement. Le lecteur prépare aussi 411 527 articles d’analyse au format de la version 35. La copie de qualification est alignée sur la révision JORF 17 et les mêmes 549 témoins de rapprochement et de preuve.

#### Admission du décret d’attributions et retrait

Sur la copie intégrale, le lot `jorf-attributions` accepte les quatre décrets du stock avec l’empreinte de l’archive DILA. Le reçu `c5f4c26d-bcac-8ce3-8fd4-82b60e0fb864` confirme la projection, qui rapproche uniquement les deux fiches de Sabrina Agresti-Roubache. L’API et le graphe renvoient le même identifiant et la réponse expose les deux nominations et le décret qui les relie. La lecture répétée est servie par Redis. Les 41 588 décisions JORF, les 549 témoins, les 44 lignes gouvernementales de rapprochement et les huit réponses historiques de l’API gardent leurs preuves et leurs empreintes. L’import ne fait aucun appel OpenAI.

Sur la copie intégrale, le retrait du document `JORFARTI000049246226` sépare les deux fiches dans l’API et le graphe. Les deux décisions restent publiques avec leurs citations. La reconstruction garde le retrait et la décision antérieure reste traçable avec ses preuves. Le test PostgreSQL vérifie aussi l’abstention face à un rôle concurrent dans un autre article du même acte, ainsi que l’attente de projection d’une réinterprétation d’article ou d’un nouveau stock complet.

La prévisualisation a reçu la projection `fe2b574f-ce0e-8acd-86c8-9ced877e0422`. Les deux adresses de fiche affichent l’identité corroborée, les preuves des nominations et le lien vers l’article d’attributions. Leurs pages de décisions montrent les deux fonctions. PostgreSQL conserve les 41 588 décisions JORF, les 549 témoins et les 44 lignes de preuve gouvernementales. Les huit réponses historiques de l’API concordent avec celles relevées avant l’import. L’annuaire affiche cinq organisations de premier niveau et la deuxième lecture de la réponse API provient de Redis.

### BODACC — Lecture des mentions d’administration

Sept fragments d’avis concernant des personnes morales couvrent trois paires de mentions concordantes et un départ. Le lecteur actuel vérifie les sept fragments quand il reçoit le titulaire et la fonction. Sol en raisonnement élevé extrait les sept faits, avec les citations littérales et les dates de publication. Il distingue le départ des mentions en cours, retrouve les deux dates de modification et relève onze intitulés dans les sept faits. La réponse ne fournit aucune date d’effet dépourvue d’indication dans le document.

L’appel coûte 0,013594 USD dans le budget commun. Le rejeu réutilise le résultat PostgreSQL. L’essai couvre l’interprétation du texte libre et donne le même nombre de faits corroborés. [Avis Orange](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B202200792248) · [Avis Enedis](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B202000394353) · [Avis AlgoLinked](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B201602371983) · [Avis de départ](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B202601163185)

Quatre autres avis testent les formulations libres que le lecteur peine à reconnaître. Il retrouve la prise de fonction explicitement datée, soit un fait sur cinq. Avec les mêmes fragments, Sol retrouve les cinq faits et leurs citations littérales. Les quatre ajouts concordent avec les avis. Il distingue le départ et le successeur, la nomination comme liquidateur et l’intitulé composé « président directeur général ». L’appel coûte 0,011808 USD et le rejeu réutilise la même tentative. [Prise de fonction](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B200800011812) · [Départ et succession](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B200800051447) · [Nomination du liquidateur](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B200800051394) · [Intitulé composé](https://www.bodacc.fr/pages/annonces-commerciales-detail/?q.id=id:B200800051428)

Le parcours des mandats HATVP utilise la file documentaire pour interpréter les extraits d’administration de personnes morales. Sur les listes structurées, l’extrait suit la zone où figurent le rôle ou le titulaire du mandat. Le rapprochement requiert un SIREN attesté, deux avis distincts et les pièces de la position déclarée. Les contrôles de rectification et la publication des preuves utilisent les tables BODACC existantes. Le découpage et l’interprétation historiques des mentions sont retirés.

Le rejeu PostgreSQL part d’une déclaration HATVP reconstituée, de deux avis DILA bruts et de leurs deux lectures Sol enregistrées. Les champs d’administration de 983 et 1 008 caractères donnent chacun l’extrait contigu de 54 caractères déjà qualifié. Au plafond budgétaire, la demande reste en file sans soumission. Une lecture reçue avant un contrôle d’historique incomplet est reprise depuis PostgreSQL. Deux avis structurés deviennent visibles après projection. Un historique raccourci conserve le mandat confirmé. Le rectificatif retire la preuve et expurge la requête et la réponse correspondantes. Rejouer l’avis et reconstruire l’ancienne projection la laissent retirée. Le retrait du mandat entier interrompt la collecte avant tout appel.

La collecte transmet à la confirmation les références d’avis déjà vérifiées et utilise la lecture complète de l’historique pour tous les mandats. La capture BODACC partage la vérification d’identité des documents avec le Sénat et le JORF. Ce changement retire 42 lignes C# nettes. Les 157 tests ciblés passent. Le rejeu des deux avis retrouve les mêmes extraits et les preuves structurées stockées à l’identique, avec les mêmes effets pour le report, la reprise et les retraits.

La migration 371 déplace les douze intitulés de référence du dictionnaire C# vers PostgreSQL. L’admission des demandes et leur traitement consultent la même table. Sur la base intégrale, les 1 889 positions éligibles, leurs clés et leurs intitulés canoniques concordent avant et après. Les requêtes d’admission sélectionnent les mêmes 1 887 demandes. Dans une transaction annulée, un alias ajouté rend 162 positions éligibles dans les deux parcours. Sa suppression restitue la sélection initiale. Les deux mandats corroborés conservent leurs preuves. Le retrait temporaire d’un avis commun les masque tous les deux.

La recherche par clé du worker atteint son délai SQL de deux secondes avec le plan initial qui parcourt le lot de déclarations. Le parcours retrouve désormais d’abord l’observation par sa clé dans le lot HATVP actif, puis vérifie son éligibilité et ses preuves. Le témoin se lit en 3,5 ms côté PostgreSQL. La requête d’admission du lot intégral prend 313 ms avant et 333 ms après la migration sur ce relevé.

Les deux mandats corroborés de SEDIBEX préparent les mêmes trois passages professionnels DILA. Les vérifications de rectificatifs retrouvent les deux avis historiques de 2014. Les deux requêtes natives concordent à l’octet près et un seul appel Sol coûte 0,021754 USD. Le rejeu confirme les deux mandats et retrouve les mêmes SIREN, avis, dates et localisateurs. Les deux empreintes historiques se recalculent à partir des citations littérales renvoyées. Une confirmation qui reproduit ces empreintes conserve la publication d’origine. Le contrôle de position avant réservation retrouve d’abord l’observation par son identifiant numérique. La lecture isolée passe d’une expiration à 4,8 ms sur le témoin.

Sur la copie intégrale, les deux baux se règlent en réutilisant une seule réponse et les quatre preuves gardent leurs identifiants et leurs empreintes. Le retrait par le chemin applicatif d’un avis commun masque les deux rapprochements et expurge la réponse liée. Le même rejeu en prévisualisation termine les deux contrôles. Les deux réponses HTTP publiques sont identiques octet pour octet et le frontend affiche le mandat avec ses avis. [Licence de l’API BODACC](https://www.data.gouv.fr/dataservices/api-bulletin-officiel-des-annonces-civiles-et-commerciales-bodacc)

#### Admission des preuves BODACC dans la transaction commune

L’entrée BODACC vérifie la position HATVP, les avis retirés et la conservation d’un mandat confirmé. L’admission commune verrouille le bail puis la réponse et publie le lot, son périmètre et son événement dans la même transaction. BODACC et le registre des entreprises utilisent le même mécanisme pour réutiliser un lot. Une empreinte identique permet d’enregistrer l’origine de la collecte. Une confirmation qui reproduit les preuves historiques conserve leur origine.

Les rejeux PostgreSQL avant et après le changement refusent une position ou un bail périmé, réutilisent le lot à empreinte identique et produisent les mêmes deux preuves structurées. La demande différée reprend après libération du budget. Un historique incomplet laisse le mandat confirmé en place. Le rectificatif retire la preuve et expurge la réponse. Le rejeu et la reconstruction conservent le retrait.

Sur la copie intégrale, une réponse persistée suffit à réexaminer les deux mandats historiques. Leurs quatre preuves conservent les identifiants de lot et d’avis, les empreintes et les localisateurs. Le retrait d’un avis commun masque les deux rapprochements et expurge la réponse liée. Les 549 éléments témoins de rapprochement, les 44 preuves gouvernementales et les 41 588 décisions JORF concordent après ce retrait ciblé. Les quatre preuves BODACC historiques concordent aussi dans la prévisualisation après la bascule HATVP v5.

Le rejeu du registre sur le corpus intégral avance la date de dernière vérification en conservant le lot et sa révision. Les 69 tests ciblés passent. Le formateur C# relève les mêmes écarts préexistants sur les trois fichiers.

## Lot 5 — Communiqués de nomination de Bercy

Le 13 décembre 2026, le flux RSS officiel renvoie 116 entrées. Dix-sept portent les deux catégories retenues par le collecteur. Le rejeu du lecteur C# restitue les trois nominations de l’édition 2. Les trois dates d’effet, localisateurs et empreintes des items concordent avec leurs preuves publiques PostgreSQL. [Flux de Bercy](https://presse.economie.gouv.fr/search/nomination/feed/rss2/)

| Item historique | Date d’effet publique | SHA‑256 de la preuve RSS |
|---|---|---|
| [154302](https://presse.economie.gouv.fr/nomination-de-fabrice-lenglart-au-poste-de-directeur-general-de-linsee/) | 2025-06-30 | `ed5d16c130342f6a86a5a7b78659c14602fcec6c957020b2bad73236661fca8e` |
| [133020](https://presse.economie.gouv.fr/nominationdeclairecheremetinski/) | 2024-07-01 | `8f8e23c0f8c26ca521ce3617fcc169ed3816e8e7abdd985995a6c540894baac8` |
| [127695](https://presse.economie.gouv.fr/nomination-de-florian-colas-au-poste-de-directeur-general-des-douanes-et-des-droits-indirects/) | 2024-04-04 | `08620c01e99a703a2db9d58bf56f06bd21531269df2bade9f85b61b5fe66721d` |

La comparaison soumet les mêmes passages aux deux modèles en raisonnement élevé. Le premier groupe contient les trois items historiques. Le second contient cinq cas annotés avant l’appel, avec une nomination sans jour de prise de fonction, une prise de fonction annoncée au 13 mai, une élection multilatérale, un appel à candidatures et une nomination d’entreprise saluée par les ministres. [DGFiP](https://presse.economie.gouv.fr/nomination-de-guillaume-robert-au-poste-de-directeur-general-adjoint-de-la-direction-generale-des-finances-publiques/) · [Affaires juridiques](https://presse.economie.gouv.fr/nomination-de-clemence-olsina-au-poste-de-directrice-de-la-direction-des-affaires-juridiques/) · [Fonds de réponse aux pertes et préjudices](https://presse.economie.gouv.fr/jean-christophe-donnellier-inspecteur-general-de-la-direction-generale-du-tresor-elu-copresident-du-fonds-de-reponse-aux-pertes-et-prejudices/) · [Appel Insee](https://presse.economie.gouv.fr/lancement-dun-appel-a-candidature-pour-le-poste-de-directeur-general-de-linsee/) · [Renault Group](https://presse.economie.gouv.fr/eric-lombard-et-marc-ferracci-saluent-la-nomination-de-francois-provost-nouveau-directeur-general-de-renault-group/)

La sélection manuelle retient les paragraphes éditoriaux nécessaires à la comparaison des faits professionnels. Les noms de personnes sont remplacés dans l’entrée, les numéros de paragraphes restent ceux de l’item RSS. Les photos, contacts, pièces jointes et citations de tiers restent hors du transfert. Le cas Renault vérifie le classement d’une nomination d’entreprise et l’attribution de la décision à son conseil. La qualification s’appuie sur les mentions propres à l’espace presse et les dispositions du CRPA applicables aux informations publiques. [Éditeur de l’espace presse](https://presse.economie.gouv.fr/mentions-legales/) · [CRPA L321-1](https://www.legifrance.gouv.fr/codes/article_lc/LEGIARTI000032255214) · [CRPA L322-1 et L322-2](https://www.legifrance.gouv.fr/codes/section_lc/LEGITEXT000031366350/LEGISCTA000032255218/)

Les deux modèles retrouvent les trois nominations publiées et leurs dates d’effet. Ils distinguent l’intérim de la nomination à la DGFiP, conservent l’absence de date d’effet précise pour l’élection et écartent les fonctions du prédécesseur. L’appel à candidatures ne produit aucune fonction. Sol retrouve l’enseignement du droit public absent de la réponse Terra. Il signale aussi une affectation passée à Bruxelles dont le titre reste inconnu. Terra renvoie une ligne générique supplémentaire qui regroupe plusieurs postes au Trésor. Sol prend moins souvent un mois de nomination pour un mois de prise de fonctions. La nomination et l’élection au Fonds vert montrent encore la nécessité de distinguer date de décision et date d’effet dans le contrat. Les 54 lignes proposées par Terra et les 55 de Sol comprennent des passages de carrière sans poste nommé et le cas d’entreprise. Leur total ne mesure pas les fonctions admissibles.

Le calcul des identifiants existants à partir des libellés proposés change deux clés d’organisme sur trois avec chaque modèle. Un contrôle de continuité séparé présente les trois observations historiques avec des références opaques. Terra et Sol confirment les trois références. Les deux rejettent la date d’effet volontairement décalée d’un jour et répondent « insuffisante » lorsque le seul jour précis appartient au prédécesseur. Le régime d’ancres existant reste nécessaire pour les désignations administratives attestées dans un autre paragraphe.

| Lecture | Tentative Terra | Tentative Sol |
|---|---|---|
| Trois items historiques | `a7ede2c9-5b8c-474e-8766-8000651cd867` | `d2b465a4-da16-42b6-b6d2-40e5b54e70b1` |
| Cinq cas hors développement | `e0079b32-41e8-41f8-bf8f-02de8eaa8c03` | `bf18b246-a2fe-4c56-aa04-0305739d3a57` |
| Continuité et deux contre-exemples | `26b38730-a36a-4c00-a050-cc4a1c5fce09` | `a0f21ff3-97a1-444d-9a88-fbb1bbf63c52` |

Les six réponses et les entrées exactes sont conservées dans `knowledge.document_analysis_attempt`. Les appels coûtent 0,169497 USD au total, dont 0,054373 USD pour Terra et 0,115124 USD pour Sol. Chaque réservation est passée par le budget commun. Les réponses d’extraction arrivent entre 48 et 55 secondes. Les contrôles de continuité arrivent en 13 secondes environ.

Le rejeu sur PostgreSQL 18 isolé importe les trois nominations issues du RSS, puis ajoute à la notice 154302 deux fonctions lues par Sol et vérifiées dans les paragraphes 13 et 14. Après acceptation du snapshot et projection, les cinq arêtes sont visibles. Les trois d’origine conservent leurs identités aux deux extrémités, leurs clés d’observation, leurs dates, leurs localisateurs et leurs empreintes de preuve. Le retrait par le permalien de la notice 154302 masque ses trois fonctions et laisse visibles les deux autres nominations. Un nouveau rejeu respecte ce retrait. Un test avec un employeur corrigé vérifie aussi que le retrait par son ancienne clé suit la nomination corrigée, tandis que les autres fonctions gardent leur visibilité, y compris chez l’employeur partagé.

### Préparation automatique et projection de qualification

La capture technique retrouve les 17 communiqués sur 116 entrées sans interpréter leur titre ou la fonction. Quatre des neuf nouveaux items perdent leur passage principal avec le filtre HTML du lecteur historique. La capture conserve les paragraphes éditoriaux autour des sauts de ligne et du soulignement et accepte les marges numériques observées. Les liens et les images laissent une séparation entre les segments. Le lecteur historique conserve son filtrage et restitue les trois nominations à l’identique, avec les mêmes empreintes et localisateurs.

Sur les neuf items restants, Sol extrait six nominations administratives et identifie trois communiqués d’entreprise. Toutes les citations renvoient à des passages présents dans l’entrée. La préparation exclut les contacts, les âges et les dates de naissance rencontrés. La lecture distingue la publication au Journal officiel du 17 octobre et la prise de fonctions annoncée le 8 novembre pour le service des ressources humaines. Le jour et le mois de prise de fonction peuvent être reliés à l’année explicite du communiqué. Le communiqué de nomination de Sarah Lacoche donne la date d’annonce. La date d’effet et l’auteur de la décision restent inconnus. [Service des ressources humaines](https://presse.economie.gouv.fr/1591-nomination-de-veronique-gronner-cheffe-du-service-des-ressources-humaines-du-ministere-de-leconomie-des-finances-et-de-la-relance/) · [Direction de la DGCCRF](https://presse.economie.gouv.fr/16052023-cp-nomination-de-sarah-lacoche-en-tant-que-directrice-generale-de-la-concurrence-de-la-consommation-et-de-la-repression-des-fraudes/)

La revue des fonctions anciennes écarte trois périodes de travail à dominante RH qui n’identifient aucun poste. Pour la nomination de Bertrand Dumont, le relevé ajoute au paragraphe de nomination et à la date du communiqué un passage qui donne la désignation administrative complète du Trésor. [Direction générale du Trésor](https://presse.economie.gouv.fr/nomination-de-bertrand-dumont-au-poste-de-directeur-general-du-tresor/)

Le rejeu sur PostgreSQL 18 publie cinq nominations datées en plus des trois d’origine et conserve la nomination sans date en accès restreint. Les trois preuves existantes conservent leurs clés, leurs dates, leurs localisateurs et leurs empreintes. Le retrait par permalien d’une nouvelle nomination laisse sept arêtes publiques et reste effectif après rejeu. Les nominations d’entreprise et les fonctions anciennes de ce second corpus restent en qualification. Les 14 tests Bercy passent sur PostgreSQL 18.

Les trois appels, conservés dans le journal d’analyse sous `caf1b1eb-f02a-4eda-9d9b-732367e186d1`, `f2a0e5e1-21db-4268-8e7c-c1bc530c75e9` et `f3d1298f-ff6f-4259-a7a9-1996108eec38`, coûtent 0,182414 USD au budget commun. Leurs réponses arrivent en 57 à 66 secondes.

### File et admission de la collection

Bercy partage avec Écologie le stockage des captures de collection, la lecture de la file et la transaction d’admission. Seules les demandes de la capture courante peuvent contribuer à la nouvelle édition. La collecte vérifie les autorisations du titre, des extraits et des faits publics transmis pour la continuité. Le retrait par URL, empreinte du permalien ou identifiant numérique suit la même publication. Une URL modifiée après un retrait avant admission ne rend pas le communiqué transférable.

Sur PostgreSQL 18 isolé, le test d’intégration active la configuration Bercy et rejoue l’import standard avec des réponses simulées. La première réponse attend les autres. L’admission conserve la nomination historique et publie la nouvelle avec son ancre. Le test retire ensuite cette nomination, republie la collection avec la seule preuve restante et réutilise les réponses disponibles. Il vérifie aussi le retrait d’une notice jamais publiée avant changement de permalien. Les 43 tests ciblés passent.

Le format de production a également été soumis à Sol pour les items 121683 et 127695. Le premier rend la date d’effet du 12 janvier 2024 avec les paragraphes 3, 13 et 27. Le second confirme le 4 avril 2024 et conserve la clé de la nomination, l’identité de l’organisme et le localisateur historique. Les tentatives `92b59823-e797-4944-af0e-6c6c9a7b6358` et `49dfaeea-e406-4d61-b37e-8791dbf4d9c9` coûtent ensemble 0,015518 USD sur le budget commun. [Communiqué du Trésor](https://presse.economie.gouv.fr/nomination-de-bertrand-dumont-au-poste-de-directeur-general-du-tresor/) · [Communiqué des douanes](https://presse.economie.gouv.fr/nomination-de-florian-colas-au-poste-de-directeur-general-des-douanes-et-des-droits-indirects/)

Un second rejeu sur PostgreSQL 18 fait circuler ces deux réponses réelles dans la file et le lecteur de production. Les corps de requête sont identiques octet pour octet aux envois enregistrés. La première réponse attend la seconde, leur admission produit la révision 2 et la projection montre les deux nominations avec leurs preuves. Un import identique réutilise la révision 2.

### Bascule du flux Bercy

Les dix-sept items du flux archivé passent par le contrat de production. Les envois couvrent les titres et les extraits nécessaires à la nomination, à la date et à la désignation de l’organisme. Le contrat distingue onze nominations administratives, quatre nominations d’entreprise, une élection et un appel à candidatures. Les dix-huit tentatives de qualification du contrat coûtent 0,115556 USD, dont une nouvelle lecture après ajout du paragraphe qui donne le nom complet de la DGCCRF. Les deux premières réponses ont été réutilisées sur le corpus complet. [Communiqué de la DGCCRF](https://presse.economie.gouv.fr/16052023-cp-nomination-de-sarah-lacoche-en-tant-que-directrice-generale-de-la-concurrence-de-la-consommation-et-de-la-repression-des-fraudes/)

Sur une copie de 6,5 Gio de la base complète, le worker rejoue les dix-sept réponses réelles à partir des corps de requête enregistrés. La révision 3 publie neuf nominations. Les nominations de Sarah Lacoche et de Guillaume Robert restent en accès restreint avec une date d’effet inconnue. Les trois nominations historiques conservent leurs identifiants de personne et d’organisme, leurs clés d’observation, leurs dates, leurs localisateurs et leurs empreintes. Le périmètre Bercy ne compte aucun lien d’identité visible dans les deux relevés. Un retrait par le permalien du communiqué 79793 réduit la portée publique à huit nominations. Le rejeu produit la révision 4 avec ces mêmes preuves et réutilise toutes les réponses nécessaires. [Nomination à la DGFiP](https://presse.economie.gouv.fr/nomination-de-guillaume-robert-au-poste-de-directeur-general-adjoint-de-la-direction-generale-des-finances-publiques/) · [Communiqué sur la fonction RH](https://presse.economie.gouv.fr/1591-nomination-de-veronique-gronner-cheffe-du-service-des-ressources-humaines-du-ministere-de-leconomie-des-finances-et-de-la-relance/)

Le lecteur C# de nominations et son branchement de collecte directe sont supprimés. Le même import après suppression garde la révision 4 et les huit preuves publiques, avec zéro envoi. Sur l’API de la copie, Redis sert une nouvelle lecture du voisinage du directeur général du Trésor. Un retrait distinct par la CLI rend aussitôt la nomination et sa preuve indisponibles, pendant la durée de vie normale de cette entrée de cache. Les 48 tests ciblés réussissent sur PostgreSQL 18.

Sur la base de prévisualisation, le rejeu des 17 réponses archivées publie la révision 3 avec neuf nominations publiques, dont les trois nominations historiques avec leurs preuves à l’identique. Deux nominations dont la date d’effet est inconnue restent en accès restreint. Le transport local fournit une réponse archivée lorsque la requête préparée concorde octet pour octet avec le corps enregistré. La projection émet son reçu. La fiche de Bertrand Dumont répond en HTTP 200 et la preuve de sa nomination est servie par Redis à la deuxième lecture.

### Publications d’employeurs

L’article Groupe SOS sur OpenClassrooms et l’attribution de la page 8 du rapport France Invest de septembre 2025 fournissent deux témoins de carrière avec rapprochements et retraits déjà qualifiés. Les mentions des éditeurs réservent la reproduction de ces publications. Le dossier de qualification ne contient pas d’autorisation de transfert pour ces deux pièces. Les lecteurs actuels restent actifs sur ces périmètres. [Témoins de carrière](refonte-postgresql.md) · [Mentions du Groupe SOS](https://www.groupe-sos.org/mentions-legales/) · [Mentions de France Invest](https://www.franceinvest.eu/mentions-legales/)

## Lot 6 — Traitement différé par Batch et regroupement Decisions

Le lot fictif reprend la requête Sol déjà passée en direct sur les cinq affiliations inventées. Il ajoute une variante fictive à sortie volontairement limitée à 128 jetons pour vérifier la reprise. La confirmation distante rattache le lot à une tentative et à sa réservation dans le budget commun. Un nouveau processus reprend le suivi à partir de cette confirmation.

| Même requête de référence | Affiliations exactes | Coût calculé selon l’usage | Délai |
|---|---:|---:|---:|
| Responses en direct | 5 sur 5 | 0,005112 USD | 6,06 s |
| Responses dans Batch | 5 sur 5 | 0,002486 USD | 36 s pour le lot |

Les deux lignes du lot reçoivent HTTP 200. La deuxième réponse est incomplète à cause de sa limite de sortie. Le règlement enregistre les deux usages, soit 0,003617 USD au total. Après lecture, le fichier d’entrée et le fichier de résultat sont supprimés et l’API confirme leur absence. [API Batch](https://developers.openai.com/api/docs/guides/batch) · [Tarifs OpenAI](https://developers.openai.com/api/docs/pricing)

La reprise soumet uniquement la ligne incomplète, avec la limite de sortie de la requête de référence. Elle retrouve ses cinq affiliations inventées en 27 s pour 0,002626 USD. Ses deux fichiers distants sont supprimés et leur absence est vérifiée. Le journal PostgreSQL contient deux tentatives réglées à partir de leurs usages, pour 0,006243 USD et sans réservation Batch restante. Le chemin direct reste en service. Les coûts, les empreintes des entrées et les contrôles de suppression sont conservés dans `batch-fictional-qualification.tar.gz`.

Un lot du stock JORF reprend les six requêtes Sol de la comparaison des délégations de signature, à empreinte de requête égale. Le rejeu associe chaque réponse à sa tentative après redémarrage du processus de qualification. Les six réponses produisent les mêmes 52 décisions, dates et localisateurs en direct et en Batch. Le coût passe de 0,060778 à 0,030194 USD. Le règlement Batch intervient 86,1 s après la première réservation. L’API confirme la suppression des fichiers distants et PostgreSQL règle les six réservations dans le budget commun. [API Batch](https://developers.openai.com/api/docs/guides/batch)

Le worker peut utiliser Batch pour le stock de délégations de signature. PostgreSQL conserve les tentatives, les empreintes des fichiers, le rattachement de chaque ligne et les identifiants distants. La collecte quotidienne garde la priorité dans la file. Le règlement est imputé à la journée de réservation. Une provision encore ouverte protège le plafond lorsque l’exécution distante est incertaine.

Le rejeu PostgreSQL du worker avec les six réponses réelles simule la perte des accusés de réception du téléversement et de la création du lot. Les deux reprises retrouvent les mêmes ressources. Un résultat temporairement indisponible est relu. Le résultat partiel conserve les lignes terminées et seule la ligne explicitement expirée repart en file. Le résultat d’un article retiré est comptabilisé et expurgé. Le stock est ensuite projeté par son parcours habituel et les fichiers du lot sont supprimés.

Le pilote suivant traite deux autres articles DILA avec le worker et le projet de qualification. Un garde-fou du pilote interrompt le premier passage avant tout appel distant. Le client Batch téléverse une fois le manifeste vérifié, puis le worker redémarré retrouve ce fichier, crée le lot, lit les réponses et règle les deux tentatives. Chaque article fournit une délégation et atteint l’état `analysis-ready`. Le lot coûte 0,002570 USD sur 0,11118375 USD réservés dans le journal commun. La création, le traitement et la suppression prennent 27 min 8 s. Les fichiers d’entrée et de sortie répondent HTTP 404 après suppression.

Le rapprochement des reçus Batch avec le stock de prévisualisation retrouve les mêmes deux décisions avec leurs clés et leurs preuves déjà publiées. Aucun retrait ciblé ni remplacement quotidien ultérieur ne concerne leurs articles. Les deux reçus restent disponibles pour le rejeu. Une nouvelle publication sur ce stock ajouterait zéro décision. [Premier article](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000045779976) · [Second article](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000045791752)

### Questions Decisions avec un contexte commun

Luna compare trois fonctions anonymes à la même description de directeur de cabinet. Les trois appels unitaires consomment 1 028 jetons facturés pour 0,0001028 USD. La requête groupée réutilise la description de référence, consomme 1 001 jetons et coûte 0,0001001 USD. PostgreSQL conserve les quatre réponses et règle les usages dans le budget commun. [Regroupement Decisions](https://developers.openai.com/api/docs/guides/decisions#ask-multiple-questions)

| Annotation du cas | Probabilité unitaire | Probabilité groupée |
|---|---:|---:|
| Même fonction et mêmes responsabilités | 0,34 | 0,92 |
| Fonction adjointe avec responsabilités différentes | 0,00 | 0,04 |
| Intitulé seul, responsabilité indéterminée | 0,00 | 0,05 |

Un refus simulé sur la troisième réponse laisse les deux autres résultats exploitables dans le rejeu de qualification. Le gain de coût est de 2,6 % dans cet essai. Le service utilise les jugements unitaires, qui disposent déjà de leur reprise persistante. L’essai groupé reste consultatif et ne change aucun rapprochement.

## Lot 7 — Lectures du graphe

Le voisinage, l’expansion, le chemin et les voisins communs renvoient les arêtes en résumé. Les parcours en largeur sélectionnent les arêtes publiques par groupes de huit nœuds, dans l’ordre du parcours et dans la limite du budget restant. Chaque résumé conserve les libellés, les périodes et le signalement des dates contradictoires.

### Reconstruction hors réseau et admissions du worker

Sur l’ancien chemin, reconstruire une première édition DILA encore en attente publie le lot et crée une demande de consultation du registre sans événement d’admission. Le nouveau chemin reconstruit les lots déjà publiés. Le premier message du worker publie une nouvelle édition et inscrit ses demandes avec son identifiant d’événement. Les demandes antérieures et leurs baux sont conservés.

Les tests JORF vérifient un correctif d’article déjà projeté alors qu’un quotidien ou un nouveau stock a été accepté. La reconstruction garde le correctif jusqu’à la publication du remplacement. Les vérifications de visibilité continuent d’appliquer les retraits explicites. La migration 380 borne la recherche des mises à jour quotidiennes à la révision reconstruite. [Migration 380](../backend/Canonical/Migrations/380_bound_jorf_rebuild_to_published_revision.sql)

Sur la copie intégrale, les reconstructions du registre et des preuves parlementaires HATVP conservent les empreintes des demandes, des tentatives et des reçus. Le réexamen parlementaire en attente conserve son origine. Les 549 éléments témoins de rapprochement, les 44 preuves gouvernementales, les 41 588 décisions JORF et les retraits comparés concordent. Les 16 tests ciblés passent.

Un second rejeu conserve les suivis du registre mis en échec pour l’essai, leur contexte documentaire et les décisions de rapprochement. `retry-registry-followup` réarme chaque suivi pour le même événement. Un second réarmement est refusé tant que le suivi est déjà en attente. L’admission des demandes reste une opération du worker.

La route de preuve retrouve une arête par son identifiant ou dans le voisinage d’une racine indiquée. Elle vérifie la publication de l’arête, de ses extrémités et de ses preuves dans le même snapshot PostgreSQL. La première preuve figure sur chaque page. Les corroborations et avis BODACC supplémentaires sont limités en SQL et utilisent des curseurs ordonnés par identifiant de preuve ou de document. L’explorateur ouvre les sources de la relation choisie. Une relation retirée ramène vers la page filtrée et ferme le détail.

Sur l’archive locale, les routes HTTP ont retrouvé les deux preuves de la relation RNE et Île-de-France. Le retrait annulé de l’appui a laissé la preuve principale visible. Le retrait de la preuve principale a masqué l’arête. La route BODACC a retrouvé une corroboration et deux avis sur trois pages à un élément. Les empreintes de l’archive concordent après les essais.

Le rendu Next.js relié aux routes PostgreSQL a affiché le voisinage sans sources détaillées puis les deux références à l’ouverture du lien. L’ancienne réponse et son résumé contenaient la même arête. Sur cette page témoin, le corps JSON passe de 2 581 à 650 octets. Les scripts et relevés sont conservés dans `graph-summary-evidence-qualification.tar.gz`.

Un chemin de deux sauts avec les plafonds maximaux a dépassé le délai de deux secondes dans le lecteur historique et dans la nouvelle lecture. Le profil SQL situe le délai dans la sélection des voisins de l’organisation, avant le chargement des preuves. La migration 328 écarte les comparaisons d’une arête datée avec elle-même avant de vérifier les preuves concurrentes. Les 182 faits datés publics de l’archive concordent après la modification. Dans le plan comparatif, l’exécution du voisinage à 235 arêtes passe de 2,383 à 1,805 s hors planification. Ce gain SQL laisse le délai du parcours complet à qualifier.

La recherche de chemin consulte les arêtes par pages ordonnées. Elle conserve le budget commun des arêtes et des nœuds entre les pages. Le chargement des preuves du résultat regroupe les arêtes sélectionnées et garde la preuve principale en tête. Dans les essais sur l’archive, cette requête a rendu les deux preuves principales attendues et leurs corroborations en 365 à 386 ms.

Avec la migration 328 appliquée dans la transaction d’essai, le même parcours retrouve les arêtes 579402 puis 579398 avec un budget de 29 arêtes. Un budget de 28 donne une réponse tronquée. Un second chemin atteint sa cible dans la page suivante. Avec une arête de moins dans le budget, le parcours signale aussi une troncature. Le premier essai au délai normal de deux secondes expire. La répétition du dernier rejeu retrouve le premier chemin en 1,990 s. Ce relevé mesure le chemin dans le magasin PostgreSQL et le parcours C# avec la migration appliquée. La route HTTP exercée sur l’archive avec son schéma d’origine renvoie encore 503 pour ce cas aux plafonds maximaux. Les variantes SQL de visibilité ont conservé les résultats et les retraits témoins, avec des temps à chaud comparables à la requête actuelle. Les essais et mesures sont conservés dans `graph-path-budget-qualification.tar.gz`.

L’expansion et la recherche de chemin acceptent `view=summary`. La sélection garde les identifiants, les types et le sens des arêtes. Une requête groupée hydrate la page retenue avec les libellés, les périodes et le signalement des contradictions. Les preuves et notices détaillées restent consultables par arête. Le scénario k6 demande ce format pour les deux routes. Pendant cette qualification, le format enrichi était servi par défaut. L’inventaire du dépôt a trouvé Next.js sur le voisinage résumé et la preuve individuelle, et le scénario k6 sur l’expansion et le chemin.

Sur l’API HTTP avec la migration 328, le chemin témoin renvoie à chaud les mêmes arêtes et leurs preuves restent consultables séparément. Le corps JSON passe de 5 408 à 1 546 octets. L’appel isolé historique prend 1,956 s et deux relevés du résumé donnent 1,841 et 1,889 s. Le premier appel renvoie 503 dans les deux formats. Une expansion BODACC sans filtre de type avec les plafonds maximaux a également expiré sur cette archive. Avec un filtre de type, une profondeur de 1 et les limites de 30 nœuds et 50 arêtes, l’expansion retrouve le mandat. La preuve individuelle retrouve la même corroboration et les deux avis sur trois pages. Le retrait de la preuve principale masque l’arête. Le retrait de la corroboration maintient l’arête et sa preuve principale. Les empreintes de l’archive concordent après restauration.

Le palier exploratoire k6 à 10 utilisateurs sur 60 s, avec l’API seule, fournit 107 réponses HTTP 200. Le p95 du chemin est de 734 ms sur 10 mesures. L’expansion atteint 1 029 ms sur 12 mesures et dépasse la cible de 300 ms. La fiche personne, la recherche textuelle, la chronologie, les relations directes et la recherche multicritère dépassent aussi leurs cibles sur ce palier. Le volume de mesures par opération reste inférieur aux 200 requises et les écritures concurrentes restent à exercer. L’expansion et le premier appel de chemin restent à corriger. Les journaux, les scripts et le contrôle de restauration sont conservés dans `graph-traversal-summary-http-qualification.tar.gz`.

La lecture des résumés réutilise maintenant la sélection du parcours dans la même transaction PostgreSQL. Elle consulte les libellés des seules extrémités retenues et les champs datés des seules arêtes retenues par leur identifiant. Le mandat BODACC conserve son extrémité légale et les dates de la position qui porte la preuve. Les vues de l’emploi déclaré et des relations juridiques fournissent leurs champs existants. La requête interroge uniquement les familles présentes dans la sélection.

Les huit sorties C# du rejeu ont la même empreinte qu’avant le changement. Les cas couvrent l’expansion du service, son chemin direct, le chemin régional et l’expansion BODACC. L’emploi déclaré, l’immatriculation, le lobbying et le mandat régional concordent aussi avec la lecture du voisinage dans les deux sens et dans une lecture mixte. À chaud, la seule hydratation du résumé passe de 243,5 à 40,7 ms sur le service et de 336,3 à 43,3 ms sur le chemin régional. La sélection du voisinage du service prend encore 345 ms dans le même essai. Les 182 faits datés retrouvent leur empreinte après restauration de l’archive.

Le rejeu HTTP retrouve les mêmes arêtes et les mêmes preuves. Le retrait de la corroboration maintient l’arête et le retrait de la preuve principale la masque. Le chemin régional de deux sauts répond en 1,549 s à chaud et renvoie encore 503 au premier appel. Au palier exploratoire suivant, les 107 requêtes répondent HTTP 200. Le p95 de l’expansion passe de 1 029 à 841 ms sur 12 mesures et reste au-dessus de la cible de 300 ms. Celui du chemin passe de 734 à 649 ms sur 10 mesures. Les relevés et scripts sont conservés dans `graph-selected-metadata-qualification.tar.gz`.

La migration 329 prépare les identifiants des relations juridiques et mandats d’entreprise par membre, direction, curseur, identifiants sélectionnés et type demandé. La recherche utilise les index existants et ouvre les vues de publication quand un candidat subsiste. Les vues contrôlent la publication dans le même instantané. Le parcours garde la déduplication et la limite après la publication et les autres filtres. Sur le prototype, la planification de la seconde frontière du service passe de 124 à 14 ms.

Sur l’implémentation finale, les huit sorties C# du rejeu gardent leurs empreintes. La sélection des voisins du service passe de 727 à 524 ms au premier appel et de 345 à 130 ms à chaud. Les lectures d’emploi déclaré, d’immatriculation, de lobbying et de mandat régional concordent dans les deux sens et dans une lecture mixte. L’unité avec le plus d’immatriculations dans cette archive n’en a qu’une. Ce cas vérifie le filtre de type et l’égalité des résultats. L’effet sur les unités à fort degré reste à mesurer.

Le chemin régional de deux sauts renvoie HTTP 200 au premier appel en 2,136 s côté client puis en 1,147 s à chaud. La réponse contient les mêmes arêtes. Les preuves individuelles, les avis BODACC paginés et les retraits témoins concordent. Les empreintes de l’archive concordent après restauration. Au palier exploratoire à 10 utilisateurs, les 108 requêtes répondent HTTP 200. Le p95 de l’expansion passe de 841 à 607 ms sur 12 mesures, avec une médiane de 164 ms. La cible de 300 ms reste hors d’atteinte sur ce palier. Le p95 du chemin passe de 649 à 475 ms sur 10 mesures. Les plans et journaux sont conservés dans `graph-derived-candidates-qualification.tar.gz`.

Les paliers exploratoires de 60 s à 100 et 500 utilisateurs ont repris les dix lectures sur la même archive, avec l’API seule. Le client mesure le temps du départ de la requête à la réception. Les percentiles ci-dessous concernent les réponses réussies. Le taux de refus rapporte les 429 à toutes les requêtes.

| Utilisateurs | HTTP 200 | HTTP 429 | Refus | Offert / servi par seconde | p95 expansion | p95 chemin | p95 employeurs communs |
|---:|---:|---:|---:|---:|---:|---:|---:|
| 100 | 836 | 189 | 18,43 % | 15,1 / 12,3 | 1 124 ms | 770 ms | 7 495 ms |
| 500 | 955 | 4 775 | 83,33 % | 80,2 / 13,4 | 1 210 ms | 964 ms | 7 736 ms |

Le limiteur autorise 16 requêtes actives et 4 en file. Un relevé PostgreSQL pendant le palier à 500 montre 16 sessions actives en cours d’exécution. Le CPU du poste atteint au moins 97 % d’activité sur 38 échantillons sur 68 au palier 100 et 59 sur 71 au palier 500. Aucun 503, blocage mutuel ou débordement en fichier temporaire n’a été observé. La recherche d’employeurs communs porte les plus fortes latences parmi les dix lectures. Les paliers dépassent la cible de 1 % d’échecs avec moins de 200 mesures par opération réussie et sans écritures simultanées.

Le scénario k6 permet de mesurer la preuve seule avec `DEMOTRACK_LOAD_EVIDENCE_EDGE`. Sur l’arête régionale 579402, dix utilisateurs ont enregistré 272 réponses HTTP 200 en 140 s. Les 250 lectures après les dix premières secondes mesurées présentent un p50 de 90 ms, un p95 de 100 ms et un p99 de 103 ms. Chaque corps JSON occupe 2 161 octets. L’essai couvre cette arête et sa corroboration. Les statuts, les percentiles par opération, les compteurs PostgreSQL et les mesures CPU sont conservés dans `graph-api-load-qualification.tar.gz`.

Le plan des employeurs communs passe environ 1,9 s à sélectionner les travailleurs admissibles et 1,4 s à résoudre les identités de la page candidate. Les preuves de voisinage sont relues par travailleur. Les deux plans de comparaison sans charge ne contiennent pas de phase JIT pour la requête principale. Le prototype groupé par adaptateur passe de 4,06 à 2,11 s pour la première page et conserve l’empreinte des trois lignes, preuves comprises.

La migration 330 réutilise la même lecture groupée pour l’appel individuel. Sur l’archive, l’ancienne et la nouvelle requête produisent les mêmes résultats pour la liste, la pagination des fonctions d’un employeur, le filtre par nom, la page suivante et une recherche vide. Le retrait d’une observation d’emploi produit le même résultat dans les deux versions. Les méthodes ignorées sont vérifiées sur 16 membres. La comparaison complète retourne les mêmes voisins dans les deux sens, avec la même multiplicité, pour les 1 561 membres du registre projeté. Les 182 faits datés publics gardent leur empreinte. Le rejeu HTTP retrouve les mêmes preuves et effets de retrait du graphe.

Après la migration 330, le rejeu de 60 s à 100 utilisateurs sert 1 041 requêtes sur 1 069. Les 28 refus 429 représentent 2,61 %, contre 18,43 % au palier précédent. Le p95 des employeurs communs passe de 7 495 à 3 726 ms sur 106 réponses réussies. Celui de l’expansion passe de 1 124 à 573 ms sur 111 réponses et celui du chemin de 770 à 508 ms sur 98 réponses. Le rejet reste supérieur à 1 % et l’expansion à 300 ms. Les profils et vérifications sont conservés dans `shared-employer-identity-proof-qualification.tar.gz`.

Le rejeu après migration 330 à 500 utilisateurs sert 1 135 requêtes sur 5 734, soit 16,5 réponses réussies par seconde contre 13,4 au premier palier. Les 4 599 refus 429 représentent 80,20 %, contre 83,33 %. Le p95 des employeurs communs passe de 7 736 à 5 482 ms sur 112 réponses réussies et celui de l’expansion de 1 210 à 1 031 ms sur 99 réponses. Le p95 du chemin passe de 964 à 1 072 ms sur 114 réponses. L’empreinte de l’archive concorde après restauration. Les écritures concurrentes et le seuil de refus restent à qualifier. Les relevés du second palier sont conservés dans `graph-api-load-500-after-330.tar.gz`.

### Publication et retrait pendant les lectures

La copie isolée du corpus complet à la migration 330 exécute l’API, le worker, PostgreSQL et RabbitMQ sans accès réseau externe. Un lot témoin synthétique utilise le chemin d’acceptation habituel avec trois observations. Lors du premier essai, la projection livre son reçu et l’API sert la nouvelle preuve. Le retrait expire après 30 s et la transaction est annulée. La tentative suivante reproduit l’expiration pendant le rafraîchissement des identités par périmètre, sans verrou bloquant observé.

Le plan initial prévoit de parcourir près de 1,95 million d’observations pour vérifier la visibilité. Le correctif sélectionne d’abord les représentants dans les mêmes périmètres et réutilise la vérification publique par identifiant. Le plan mesure 1 367 vérifications ciblées et 1,21 s pour l’instruction complète au repos. Sur une preuve d’audition déjà archivée, le retrait par clé de document masque la preuve et écarte l’ancien représentant. Le retour arrière restaure les deux.

Le rejeu avec une API et un worker démarrés pour l’essai dure 60 s à 10 utilisateurs. Le reçu `canonical_identity` arrive 3,19 s après l’acceptation. La preuve de l’arête témoin `582388` répond HTTP 200 puis HTTP 404 après un retrait de 2,11 s. La preuve régionale `579402` reste identique et aucune publication n’est en attente à la fin. Les 182 faits datés publics et les 11 retraits d’origine conservent leurs empreintes.

Les dix parcours k6 totalisent 110 réponses HTTP 200. Le p95 de l’expansion atteint 627 ms sur 12 réponses, celui du chemin borné 325 ms sur 10 réponses et celui des employeurs communs 2 346 ms sur 11 réponses. L’essai couvre une ingestion et une projection témoins suivies d’un retrait. La préparation de candidats et l’enrichissement simultanés, les paliers combinés à 100 et 500 utilisateurs et le volume de mesures requis pour conclure restent à qualifier. Les traces, requêtes et mesures sont conservées dans `graph-combined-withdrawal-qualification.tar.gz`.

La requête des employeurs communs résout l’employeur et applique les bornes du curseur avant de résoudre ses collaborateurs. Un groupe avec moins de deux identifiants sources de collaborateur est écarté à ce stade. Le contrôle final exige toujours deux collaborateurs canoniques distincts et les preuves publiques requises.

Sur l’archive, la liste, la pagination des fonctions, le filtre par nom, la page suivante et une recherche vide donnent les mêmes lignes ordonnées et les mêmes preuves. Les deux modes masquent l’observation d’emploi `150045` dans l’essai de retrait. Deux alias de collaborateur ramenés à une seule identité donnent zéro résultat dans les deux modes. Les empreintes des 182 faits datés et des 11 retraits d’origine concordent après annulation. La liste SQL à chaud passe de 2 193 à 1 917 ms et la page de fonctions de 2 114 à 1 052 ms dans ce relevé séquentiel. Les cas de plusieurs alias d’employeur et de double rôle employeur-collaborateur ont été vérifiés à la lecture. Les traces sont conservées dans `shared-employer-early-resolution-qualification.tar.gz`.

### Réutilisation du plan de lecture de la preuve HATVP

Le profil des employeurs communs mesure 1,10 s dans la résolution des identités des collaborateurs. Le traçage imbriqué retrouve la planification répétée de la vue de preuve HATVP pour chacune des paires résolues. Le registre de publication permet maintenant à un adaptateur de fournir une lecture paramétrée d’une paire. La preuve HATVP réutilise le plan PostgreSQL et relit sa vue dans le snapshot courant. La requête des employeurs communs passe de 1,913 à 0,828 s sur le relevé isolé. Les trois lignes ordonnées, six preuves sources et trois preuves d’identité sont identiques. [Migration 332](../backend/Canonical/Migrations/332_reuse_hatvp_identity_proof_plan.sql)

Les contrôles sur 67 paires, dont toutes les 55 paires HATVP–Parlement projetées, retrouvent les 144 lignes de preuve à l’identique avec leur multiplicité. Ils couvrent les lectures complètes, indépendantes et avec la méthode HATVP ignorée. Dans les essais annulés, le retrait du XML, l’expiration de la référence et l’exclusion du rapprochement masquent chacun la preuve ciblée. Le témoin indépendant reste public et les deux preuves sont restaurées au retour arrière. Les 182 faits datés conservent leur empreinte.

Deux passages k6 de 60 s à 500 utilisateurs sur la même copie comparent les migrations 331 et 332 avec l’API seule. Le limiteur reste à 16 requêtes actives et quatre en file. Les latences du tableau portent sur les réponses réussies.

| Mesure | Migration 331 | Migration 332 |
|---|---:|---:|
| Réponses HTTP 200 | 1 286 | 1 905 |
| Réponses HTTP 429 | 4 446 | 3 822 |
| Taux de refus | 77,56 % | 66,74 % |
| p95 des employeurs communs | 4 519 ms | 2 457 ms |
| p95 de l’expansion | 1 058 ms | 756 ms |
| p95 du chemin borné | 817 ms | 467 ms |

Le CPU atteint au moins 97 % d’activité sur 62 échantillons des deux passages. Le taux de refus et le p95 d’expansion restent au-dessus de leurs cibles. Le volume de mesures par opération et la charge combinée restent à qualifier. Les 182 faits datés, les 11 retraits d’origine et les preuves publiques des mandats régionaux gardent leurs empreintes après le passage. Les plans, comparaisons et mesures sont conservés dans `hatvp-identity-proof-plan-qualification.tar.gz`.

### Réutilisation du plan de lecture des preuves de l’Assemblée

Sur la première page institutionnelle du scénario multicritère, le traçage mesure 525 ms pour treize lectures répétées de la preuve d’identité Assemblée–archives. La migration 333 branche cet adaptateur sur le même mécanisme de plan réutilisable. La première page prend 426 ms, contre 1 189 ms sur le relevé précédent. Les 21 identités et leurs 42 identifiants de position concordent, y compris l’ordre des positions dans chaque résultat. [Migration 333](../backend/Canonical/Migrations/333_reuse_assemblee_identity_proof_plan.sql)

Les contrôles retrouvent les mêmes 447 preuves d’identité en lecture complète et indépendante. Les positions concordent aussi pour le curseur de la page suivante, la recherche par nom d’un alias, les filtres par source, fonction, preuve et organisation, les carrières mixtes et les transitions, dont une transition du privé vers le public et sept résultats de cabinet vers le lobbying. Le retrait de l’observation courante ou de celle d’archives masque la preuve de la paire testée et conserve le témoin indépendant. Le retrait d’une position la masque dans la recherche. Les deux liens sont retrouvés après annulation des essais.

Deux passages de 60 s à 500 utilisateurs comparent les migrations 332 et 333 sur la même copie avec l’API seule. Le scénario et la limite de 16 requêtes actives et quatre en file restent identiques. Les percentiles portent sur les réponses réussies.

| Mesure | Migration 332 | Migration 333 |
|---|---:|---:|
| Réponses HTTP 200 | 1 804 | 2 381 |
| Réponses HTTP 429 | 3 941 | 3 351 |
| Taux de refus | 68,60 % | 58,46 % |
| p95 de la recherche multicritère | 2 133 ms | 1 098 ms |
| p95 des transitions professionnelles | 2 660 ms | 2 487 ms |
| p95 de l’expansion | 796 ms | 739 ms |

Après les dix premières secondes, le p95 de la recherche multicritère est de 980 ms sur 213 réponses réussies avec la migration 333, contre 2 037 ms sur 163 réponses avec la précédente. Le taux de refus et le p95 de la recherche multicritère restent au-dessus de leurs cibles. Le passage exploratoire conserve les empreintes des 182 faits datés, des 11 retraits d’origine et des preuves publiques des mandats régionaux. Les essais associent les mesures SQL, le détail par route et les contrôles d’archive dans `assemblee-identity-proof-plan-qualification.tar.gz`.

### Contrôle BODACC par périmètre de position

La recherche de carrière utilise la clé de la position HATVP courante pour sélectionner le périmètre BODACC. Le contrôle vérifie ensuite l’identifiant de position, l’empreinte de la demande, la projection courante et les deux annonces publiques. Sur douze recherches, dont deux mandats vérifiés et dix recherches vides, l’exécution à chaud passe de 55 à 19 ms et les accès aux buffers partagés de 3 986 à 841. Le premier appel de recherche de transitions du public vers le privé passe de 1 556 à 539 ms et retourne zéro résultat sur cette archive dans les deux cas. [Migration 334](../backend/Canonical/Migrations/334_bind_career_bodacc_proofs_to_scope.sql)

Les deux mandats, les résultats des cinq recherches de carrière, dont la transition du privé vers le public et les carrières mixtes, et leurs identifiants de preuve concordent. Un contrôle dont l’identifiant enregistré diffère de la position courante conserve sa preuve lorsque la clé et l’empreinte concordent. L’essai utilise le seul export HATVP de l’archive et fait varier l’identifiant enregistré. Le changement d’empreinte, la perte de la projection et le retrait par clé masquent le mandat ciblé. Le retrait d’une annonce commune et la restriction du SIREN masquent les deux mandats. Le retour arrière restitue les preuves.

Deux passages k6 de 60 s à 500 utilisateurs comparent les migrations 333 et 334 sur la même copie avec l’API seule. Le scénario, la cadence et la limite de 16 requêtes actives et quatre en file restent identiques. Les percentiles portent sur les réponses réussies.

| Mesure | Migration 333 | Migration 334 |
|---|---:|---:|
| Réponses HTTP 200 | 2 400 | 2 523 |
| Réponses HTTP 429 | 3 328 | 3 218 |
| Taux de refus | 58,10 % | 56,05 % |
| p95 des transitions professionnelles | 2 418 ms | 1 339 ms |
| p95 des transitions après les dix premières secondes | 1 166 ms (221 réponses) | 986 ms (238 réponses) |

Le taux de refus reste supérieur à 1 %. Les empreintes des 182 faits datés, des 11 retraits d’origine et des preuves publiques des mandats régionaux concordent après le passage. Les contrôles et les relevés sont conservés dans `career-bodacc-scope-qualification.tar.gz`.

### Réutilisation des preuves des employeurs communs

La lecture réutilise le plan qui contrôle les emplois candidats sur les seuls identifiants d’observation sélectionnés. Les champs d’employeur déjà renseignés sont utilisés directement. La fiche et les recherches conservent le contrôle du rattachement parlementaire lorsqu’un des deux champs manque. Sur le premier plan relevé, ce changement évite trois vérifications qui prenaient 145 ms au total. [Migration 337](../backend/Canonical/Migrations/337_reuse_shared_employer_candidates_plan.sql)

Sur la requête préparée à chaud, l’exécution passe de 434 à 416 ms. Sur la requête ad hoc, la préparation du plan passe de 405 à 54 ms et le total préparation et exécution de 1 237 à 765 ms. La comparaison SQL reproduit les trois positions de la première page et la même preuve d’employeur. Le filtre nominatif, les deux curseurs et la recherche vide concordent. Le retrait temporaire de la preuve de fonction de l’employeur masque les trois positions dans les deux versions. Le retour arrière les restitue.

| API seule, paliers de 60 s | Avant | Après |
|---|---:|---:|
| Réponses HTTP 200 à 100 utilisateurs | 1 135 | 1 142 |
| p95 des employeurs communs à 100 utilisateurs | 1 283 ms | 1 155 ms |
| Réponses HTTP 200 à 500 utilisateurs | 2 512 | 2 693 |
| Refus HTTP 429 à 500 utilisateurs | 3 216 | 3 051 |
| p95 des employeurs communs à 500 utilisateurs | 2 200 ms | 1 722 ms |

À 100 utilisateurs, les deux passages servent toutes les requêtes. À 500, le taux de refus passe de 56,15 % à 53,12 %. Le CPU atteint au moins 97 % d’activité sur 59 échantillons sur 68 dans chacun des deux passages à 500. Aucun fichier temporaire, interblocage ou code 503 n’a été relevé. Le palier à 500 reste au-dessus de l’objectif de refus.

Le passage à 100 utilisateurs avec ingestion et projection sert 1 142 requêtes, dont 119 recherches d’employeurs communs avec un p95 de 1 114 ms. Le lot témoin reçoit son reçu de projection en 3,02 s. Sa preuve est lisible en HTTP 200 puis renvoie 404 après le retrait, alors que le détail de la preuve régionale indépendante concorde. Sur la copie intégrale, les empreintes des 182 faits datés et des 11 retraits d’origine concordent avant et après. L’essai couvre une publication et un retrait pendant les lectures. La qualification simultanée de la préparation des candidats et de l’enrichissement, ainsi que les paliers combinés à 10 et 500 avec le nombre de mesures requis, reste ouverte. Les comparaisons et les traces sont conservées dans `shared-employer-plan-reuse-qualification.tar.gz`.

### Résumé des arêtes à partir de la sélection du parcours

La sélection conserve les libellés résolus et les champs datés des arêtes retenues. PostgreSQL formate les dates après le filtrage, la déduplication et la limite par nœud. Le parcours C# assemble le résumé à partir de ces résultats. Cette reprise élimine la seconde lecture des vues de publication et retire 69 lignes C# nettes. Le parcours détaillé encore disponible pendant cet essai chargeait les preuves après la sélection.

Vingt réponses HTTP comparées sur dix parcours ont la même empreinte et la même taille. Les témoins comprennent la recherche de chemin, les filtres de dates, un budget de nœuds épuisé, un chemin absent, l’expansion régionale, l’immatriculation, le mandat BODACC et l’emploi déclaré. Sur ce dernier, la seconde lecture prend 111 ms contre 336 ms. Le parcours de lobbying du témoin à fort degré dépassait deux fois le délai. Il le dépasse encore au premier appel et renvoie six arêtes au second en 1 786 ms.

Les treize contrôles du rejeu HTTP et PostgreSQL passent. Le chemin régional de deux sauts est trouvé avec un budget de 29 arêtes et signalé comme tronqué avec 28. Le retrait de la corroboration conserve le résumé principal et retire la preuve secondaire. Le retrait de la preuve principale masque l’arête du résumé, du voisinage détaillé et de la route de preuve. Les empreintes des faits datés et des retraits concordent après retour arrière.

| API seule, paliers de 60 s | Avant | Après |
|---|---:|---:|
| p95 de l’expansion à 100 utilisateurs | 432 ms | 164 ms |
| p95 de l’expansion à 100 utilisateurs après 10 s | 187 ms | 145 ms |
| p95 du chemin borné à 100 utilisateurs | 133 ms | 373 ms |
| p95 du chemin borné à 100 utilisateurs après 10 s | 102 ms | 82 ms |
| p95 de l’expansion à 500 utilisateurs | 589 ms | 456 ms |
| p95 de l’expansion à 500 utilisateurs après 10 s | 444 ms | 393 ms |
| p95 du chemin borné à 500 utilisateurs | 424 ms | 355 ms |
| Réponses HTTP 200 à 500 utilisateurs | 2 694 | 2 777 |
| Refus HTTP 429 à 500 utilisateurs | 3 044 | 2 963 |

À 100 utilisateurs, aucune requête n’échoue sur les deux passages. Chaque variante fournit 101 expansions après échauffement. À 500, le CPU est occupé à au moins 97 % sur 58 relevés dans les deux passages. Le p95 de l’expansion reste au-dessus de 300 ms et 51,62 % des requêtes sont refusées. Les 182 faits datés et les 11 retraits d’origine retrouvent leurs empreintes au terme de la qualification. Les mesures et contrôles sont conservés dans `graph-frontier-summary-qualification.tar.gz`.

### Retrait du format riche des parcours

Le voisinage réutilise la même sélection que les autres parcours. Les voisins communs construisent les deux listes d’arêtes à partir des liens déjà sélectionnés. Les parcours rendent le résumé directement. Le paramètre `view=summary` reste accepté. La route individuelle d’une arête sert les preuves, leurs corroborations et les notices BODACC paginées. Le retrait de l’hydratation détaillée en masse et de ses requêtes supprime 164 lignes C# nettes.

Sur la copie intégrale, les 22 réponses de référence concordent après la bascule. Les cas couvrent la page suivante, les filtres de sens et de dates, le chemin trouvé et tronqué, les voisins communs avec leur budget, les preuves régionales et les pages BODACC. Chaque parcours possédant le paramètre explicite a été vérifié avec et sans celui-ci. Les voisins communs affichent les mêmes liens avec leurs résumés.

Dans une transaction annulée, le retrait de la corroboration régionale laisse la preuve principale et son résumé visibles. Le retrait de la preuve principale masque l’arête du résumé et du détail, avec une autre preuve régionale toujours consultable. Les 182 faits datés publics et les 11 retraits d’origine gardent leurs empreintes. La compilation des projets backend et tests passe. Le relevé est conservé dans `graph-traversal-retirement-qualification.tar.gz`.

### Réutilisation du plan de preuve pour un seul voisinage

La migration 341 réutilise le plan de lecture par paire lorsque le voisinage porte sur une identité et utilise la même vue de preuve que le plan enregistré. Sur 300 identités de la copie, les appels unitaires à chaud passent de 13,81 à 1,41 s. La lecture groupée passe de 197 à 187 ms et conserve sa requête par lot. Les deux modes retournent les 311 mêmes lignes, doublons compris. Le filtre qui ignore la méthode par identifiant fournisseur conserve ses résultats.

Le retrait de chacune des deux observations du rapprochement Assemblée masque séparément le voisin. L’annulation le rétablit. Une exclusion indirecte masque le lien publié tout en laissant la paire documentaire disponible pour le parcours qui calcule l’exclusion. Les sept réponses HTTP témoins concordent avant et après, y compris le détail d’une preuve régionale. Les deux plans retrouvent les mêmes 447 paires Assemblée visibles sur le stock intégral.

Sur deux passages de 60 s à 500 utilisateurs, l’API seule passe de 2 637 à 2 670 réponses réussies. Les 429 passent de 54,03 % à 53,36 %. Après les dix premières secondes, le p95 d’expansion est de 414 puis 416 ms. Les résultats établissent le gain sur les lectures unitaires, avec une capacité globale du même ordre sur ce scénario. [Migration 341](../backend/Canonical/Migrations/341_reuse_single_identity_neighbor_proof_plan.sql)

La CLI applique la migration sur la copie intégrale. Au palier de 500 utilisateurs avec publication, un lot fictif de trois observations reçoit son reçu de projection 5 s après l’admission. Son arête et sa preuve deviennent visibles en HTTP 200 pendant le palier. Le retrait ramène la même route à 404, avec une preuve régionale indépendante identique. Ce passage sert 2 630 requêtes et en refuse 3 104 en HTTP 429, soit 54,13 %. Après échauffement, chaque parcours compte au moins 216 réponses réussies et l’expansion atteint 431 ms au p95. Le palier reste au-dessus des objectifs de refus et d’expansion. Ce scénario combiné couvre l’ingestion, la projection et le retrait du lot témoin. Les relevés sont conservés dans `graph-singleton-proof-load-qualification.tar.gz`.

### Réutilisation du plan des preuves de nomination dans les parcours professionnels

Sur la copie intégrale, le mode public-vers-privé du scénario précédent donne zéro résultat. Le scénario k6 utilise désormais le mode cabinet-vers-lobbying, où sept parcours sont attestés. Il conserve le réglage `DEMOTRACK_LOAD_CAREER` pour comparer d’autres modes.

Le profil de la recherche positive compte 112 lectures de la vue de publication des preuves de nomination, pour 15,9 s cumulées. Le tri préalable par rôle conserve les huit dossiers candidats et prend 24,3 s pour la recherche. La réutilisation du seul plan propre au lobbying prend 21,3 s. La migration 342 réutilise le plan de lecture des preuves de nomination dans le mécanisme de preuve existant. La recherche PostgreSQL passe de 23,77 à 8,31 s et restitue les mêmes sept parcours et leurs mêmes observations. Le retrait d’une observation ramène les deux versions aux mêmes six résultats.

La lecture directe et la lecture par paire concordent pour les 86 preuves de nomination du stock, doublons compris. Le retrait d’un article complémentaire du JORF masque la preuve qui en dépend, puis l’annulation de l’essai la restitue. [Migration 342](../backend/Canonical/Migrations/342_reuse_nominal_identity_proof_plan.sql)

Après application de la migration, la route HTTP renvoie les sept parcours avec au moins trois positions chacun. Le premier appel prend 11,63 s et le second 9,23 s. Les deux appels restent sous le délai SQL de 15 s configuré pour la recherche.

Le palier de 60 s à 500 utilisateurs intègre cette recherche positive. Il produit 443 réponses HTTP 200, 5 266 réponses HTTP 429 (91,89 %) et 22 réponses HTTP 500. Les 22 erreurs correspondent à des expirations SQL sur la recherche de parcours. Les 38 recherches de parcours terminées ont un p95 de 17,59 s mesuré de bout en bout. L’accès aux sept parcours est vérifié en appel isolé et le palier à 500 reste ouvert. Les résultats et les traces de preuve sont conservés dans `career-nominal-proof-plan-qualification.tar.gz`.

### Réutilisation de l’ancrage vérifié des nominations de cabinet

La migration 346 retire une seconde vérification de l’identité dans la lecture des preuves de carrière. La vue appelée vérifie déjà l’ancrage de la nomination. Elle conserve le contrôle des pièces visibles. Le contrôle des exclusions et celui de la corroboration continuent à déterminer la publication du lien. [Migration 346](../backend/Canonical/Migrations/346_reuse_cabinet_proof_anchor.sql)

Une archive de qualification indépendante, restaurée et mise à jour, contient cinq parcours de cabinet. Les 28 lignes de comparaison, dont celles des recherches datées et institutionnelles, gardent leurs identifiants de position. Les 12 liens de lobbying visibles ont la même empreinte. Un retrait ciblé dans une transaction ramène les deux versions aux mêmes 26 lignes et aux mêmes observations. Sur la copie intégrale, les 21 lignes institutionnelles et les quatre lignes mixtes gardent aussi leurs empreintes.

Sur l’archive positive, le rejeu SQL à chaud passe de 7,37 à 6,60 s pour les recherches comparées. La réponse HTTP des cinq parcours est identique. Un appel à chaud passe de 3,09 à 2,81 s, sur la même API locale. Les paliers combinés restent à mesurer après cette migration.

Sur la copie intégrale, un palier local à 100 utilisateurs avec le scénario courant sert 1 132 réponses HTTP 200 et relève zéro erreur HTTP. Le débit mesuré est de 16,64 requêtes par seconde, avec un p95 global de 1,45 s. Le p95 de la route cabinet-vers-lobbying atteint 2,38 s, celui des employeurs communs 851 ms et celui de l’expansion 344 ms. La recherche cabinet-vers-lobbying renvoie zéro parcours sur cette copie. L’archive positive ci-dessus qualifie la lecture des résultats, et ce palier mesure la charge sur l’API seule. La preuve témoin reste en HTTP 200 et les empreintes des 11 retraits et des 182 faits datés concordent avant et après.

### Charge avec cinq parcours et publication concurrente

Une deuxième copie contient cinq parcours de cabinet avec preuves HATVP et registre des représentants d’intérêts. L’API, PostgreSQL, le worker et RabbitMQ fonctionnent dans un réseau local isolé. Le scénario k6 utilise des identifiants présents dans cette archive pour la fiche personne, la fiche organisation et l’exploration du graphe. PostgreSQL analyse toutes les tables après la restauration.

| Utilisateurs | Réponses 200 | Réponses 429 | Réponses 500 | p95 des parcours de cabinet | p95 de l’expansion |
|---:|---:|---:|---:|---:|---:|
| 100 | 893 | 141 | 1 | 7,51 s | 786 ms |
| 500 | 914 | 4 818 | 0 | 7,68 s | 998 ms |

Durant chaque palier, trois observations témoins sont admises et le worker confirme leur projection. Leur nouvelle preuve répond HTTP 200, puis 404 après retrait. L’arête HATVP indépendante garde la même réponse. Les cinq parcours restent accessibles pendant le palier à 500. Le débit réussi atteint 12,97 puis 13,10 requêtes par seconde. L’unique HTTP 500 du palier à 100 correspond à une expiration SQL pendant le chargement des faits de position de la recherche multicritère. Les objectifs de latence et de refus du lot 7 restent à atteindre.

La trace situe cette expiration dans `FactKeys`, qui recherche l’identifiant d’arête public par observation. Sur 20 observations positives de la copie intégrale, PostgreSQL utilise l’index partiel existant. Le premier passage prend de 79 à 111 ms selon la session et les passages suivants prennent environ 12 à 13 ms dans la même session, hors charge. Un prototype qui réutilise la lecture indexée par identifiant de preuve réduit le premier passage d’environ 99 à 62 ms mais ralentit les rejeux à chaud à environ 17 à 20 ms. Le prototype reste écarté et le contrôle de publication reste inchangé. L’échantillon ne reproduit pas l’expiration observée sous charge.

### Cache Redis des lectures publiques

L’Output Cache d’ASP.NET Core passe avant le limiteur de concurrence des parcours SQL. Il varie par paramètres, version de l’application et snapshot courant de PostgreSQL. Un commit qui modifie le snapshot rend les anciennes clés inaccessibles aux lectures suivantes. Les deux configurations utilisent la même copie PostgreSQL avec cinq parcours de cabinet et le même scénario k6. Le worker projette les éditions témoins pendant les deux paliers. La collecte et l’enrichissement planifiés sont désactivés dans cette comparaison. [Output Cache ASP.NET Core](https://learn.microsoft.com/fr-fr/aspnet/core/performance/caching/output?view=aspnetcore-10.0) · [Snapshots PostgreSQL](https://www.postgresql.org/docs/18/functions-info.html#FUNCTIONS-PG-SNAPSHOT)

| Palier de 500 utilisateurs | Réponses 200 | Réponses 429 | Réponses 200/s | Expansion, p95 | Recherche multicritère, p95 | Parcours de cabinet, p95 |
|---|---:|---:|---:|---:|---:|---:|
| Sans cache | 1 034 | 4 694 | 14,55 | 1 021 ms | 4 286 ms | 7 420 ms |
| Avec Redis | 5 883 | 0 | 87,97 | 103 ms | 1 845 ms | 2 817 ms |

Le scénario émet dix formes de requêtes répétées. Avec Redis, 5 817 réponses portent l’en-tête `Age`. Pendant la charge, une seconde instance API relit la preuve déposée dans Redis par la première et renvoie le même JSON. La première lecture après retrait répond 404 sur les deux instances. Une preuve HATVP indépendante garde son contenu. La comparaison dure 60 secondes par palier, puis k6 termine les itérations en cours. Elle couvre la publication et le retrait concurrents. Il reste à qualifier l’ingestion et l’enrichissement simultanés sur une durée prolongée, ainsi qu’à abaisser le p95 de la recherche multicritère.

Avec Redis et le même scénario, les paliers de 10 et 100 utilisateurs servent respectivement 119 et 1 174 réponses, toutes en HTTP 200. Aux deux paliers, la preuve a été relue depuis Redis sur la seconde instance puis a répondu 404 sur les deux instances après retrait. Le palier à 10 ne fournit que 11 à 13 mesures par route. À 100, le p95 atteint 186 ms pour l’expansion et 1 574 ms pour la recherche multicritère.

La lecture distingue les valeurs de pagination. Elle passe directement par PostgreSQL quand la requête porte un en-tête d’autorisation ou contient un paramètre répété. Après arrêt de Redis, la première lecture retrouve la même preuve dans PostgreSQL et répond HTTP 200 en 275 ms.

La route des décisions nominatives applique la même politique. La prochaine échéance d’une preuve parlementaire HATVP entre dans la clé commune. En qualification isolée, la lecture qui suit cette échéance recalcule la réponse sans changement de snapshot. La suivante est servie par Redis. Les deux pages de décisions restent distinctes. Un retrait appliqué par la CLI masque sa preuve à la lecture suivante et la réponse du témoin indépendant reste identique. Quand Redis est arrêté, la même fiche répond grâce à PostgreSQL. Sur le corpus de prévisualisation, la lecture de la prochaine échéance prend 0,15 ms pour 1 574 références.

### Sélection des candidats selon le mode de recherche

Sur la page institutionnelle du scénario de charge, PostgreSQL vérifie 28 candidats pour obtenir 21 carrières, dont une pour détecter la page suivante. La sélection prend environ 365 ms à froid. Les trois requêtes d’hydratation des 40 positions demandent environ 43 ms, planification comprise. Les positions retournées sur cette page n’appellent pas la requête `FactKeys`.

La migration 349 choisit une requête de candidats selon le mode et la présence d’un nom. Les vérifications de preuve restent communes. Sur la copie intégrale, deux sessions fraîches avec le chemin précédent mesurent 364 et 366 ms. Deux autres sessions avec la migration mesurent 276 et 279 ms. Les 21 identifiants de carrière et leurs identifiants de position concordent. [Migration 349](../backend/Canonical/Migrations/349_select_career_candidates_by_search_mode.sql)

Les 14 cas comparés produisent exactement les mêmes lignes sur chacune des deux copies. Ils couvrent les six modes, une recherche nominative, les filtres de dates, de source, de fonction et de preuve, la pagination et les cinq parcours de cabinet de la deuxième copie. Dans un essai PostgreSQL annulé ensuite, le retrait d’une observation écarte la même preuve du résultat des deux versions.

Au palier comparable de 500 utilisateurs avec Redis, les 5 865 requêtes répondent HTTP 200. Le p95 de la recherche multicritère passe de 1 845 à 1 759 ms et dépasse encore la cible de 500 ms. Le p95 de la recherche cabinet-vers-lobbying passe de 2 817 à 3 372 ms sur ce palier. En appel SQL isolé, les cinq parcours gardent la même empreinte et les durées à froid se recouvrent, de 2,75 à 2,86 s avant la migration et de 2,79 à 2,86 s après. Le rejeu des écritures pendant la charge conserve la preuve témoin et rend la preuve retirée inaccessible sur les deux instances API.

Les traces k6 situent le principal pic du multicritère entre la 10ᵉ et la 15ᵉ seconde, où 43 requêtes sur 50 dépassent 500 ms avant la migration 349 et 46 sur 50 après. Les écritures témoins sont admises vers la 9ᵉ seconde. Le reçu de projection puis la vérification du retrait arrivent respectivement à 10,35 et 13,83 secondes avant la migration, puis à 11,47 et 15,10 secondes après. À ce même palier, aucune des 95 recherches multicritères démarrées entre les secondes 35 et 45 ne dépasse 500 ms après la migration. Ce rapprochement situe le ralentissement autour des changements du snapshot PostgreSQL. Il reste à mesurer la part du recalcul SQL et celle de l’attente du cache quand plusieurs requêtes demandent la même réponse.

### Premier niveau de l’annuaire DILA

Sur la copie intégrale, l’ancienne requête de l’annuaire examinait 7 911 organisations pour trouver cinq entrées de premier niveau. Elle répétait les contrôles de visibilité par organisation et par rattachement, puis renvoyait HTTP 500 quand le délai SQL de deux secondes expirait. La nouvelle requête lit les preuves publiques de l’édition en une fois. Le frontend affiche les cinq entrées et l’API de la prévisualisation a répondu en 806 ms à la première lecture, puis en 7 ms avec Redis. La pagination avec deux entrées par page restitue les mêmes cinq identifiants dans le même ordre.

La comparaison SQL sur cette copie retrouve les mêmes lignes, dans le même ordre, avant et après le curseur. Le retrait d’un rattachement fait apparaître l’ancien enfant au premier niveau, le retrait de la preuve d’une organisation masque cette organisation, et le retrait de l’édition donne une liste vide. Les deux requêtes produisent le même résultat dans les trois cas. Les retraits de qualification ont été annulés dans la transaction.

La migration 366 indexe les preuves publiques d’organisation et de rattachement par lot. Sur une copie isolée du corpus intégral, PostgreSQL utilise cet index de 600 Kio pour la sélection des 15 817 preuves DILA. La médiane de sept lectures SQL passe de 273 à 181 ms. Pour sept requêtes HTTP servies directement depuis PostgreSQL, elle passe de 236 à 145 ms. Les résultats des deux pages du premier niveau, de la liste complète et de l’annuaire des personnes concordent. Les 17 rapprochements qualifiés de l’Assemblée conservent leurs deux preuves.

Sur la copie, le retrait d’un rattachement par la commande habituelle ajoute une entrée au premier niveau à la lecture HTTP suivante. Les deux témoins SQL avec le rattachement ou le document retiré concordent avec la version de référence. La construction de l’index s’exécute dans la transaction du migrateur et bloque les écritures sur la table pendant sa durée. Les chiffres ci-dessus portent sur des lectures isolées. [Migration 366](../backend/Canonical/Migrations/366_index_public_directory_proofs.sql)

La migration est appliquée sur la base de prévisualisation. La première lecture de l’annuaire renvoie les cinq entrées en 156 ms et la suivante est servie par Redis en 1,4 ms. L’annuaire et une fiche de personne issue des auditions répondent en HTTP 200.

### Chronologie et preuves BODACC sur la copie restaurée

Un premier palier de 60 s à dix utilisateurs sur le corpus complet restauré sert 74 réponses HTTP 200 et 19 réponses HTTP 500. Les neuf demandes de chronologie et les dix recherches de transition privée vers publique dépassent leur délai. Le scénario contient une transition positive et le worker est arrêté pendant ce palier.

La migration 357 avait fait perdre la recherche indexée de l’organisation dans la vue des positions. La migration 359 borne cette lecture par l’identité de l’organisation de la position. La chronologie du témoin retrouve les mêmes douze lignes, dont une sans organisation, et la même deuxième page au curseur. L’exécution SQL prend environ 72 ms sur les deux bases. La migration 358 commence la lecture des mandats BODACC par la clé HATVP de la position courante. Sur la base source, les deux preuves sont identiques avant et après. Sur la copie, le retrait temporaire d’une annonce commune masque les deux preuves BODACC qui en dépendent. Elles reviennent après annulation. [Migration 358](../backend/Canonical/Migrations/358_lookup_career_bodacc_proofs_by_position.sql) · [Migration 359](../backend/Canonical/Migrations/359_lookup_position_organization_by_identity.sql)

Après application des migrations, l’API de la copie renvoie HTTP 200 avec douze positions de chronologie et une transition privée vers publique. Les premiers appels prennent respectivement 662 ms et 493 ms. Les requêtes suivantes reprennent la réponse Redis en 8 ms et 2 ms.

### Charge combinée sur la copie intégrale

Le scénario k6 utilise la copie restaurée et analysée de `demotrack_full_qualification` avec les migrations 001 à 359. Le poste de qualification a 16 processeurs logiques. PostgreSQL héberge une base dédiée à l’essai. L’API, le worker, RabbitMQ et Redis utilisent des instances ou connexions locales dédiées. L’API garde 16 lectures actives et quatre en attente. Le mode `private-to-public` renvoie une transition positive. [Scénario k6](qualification-lectures.k6.js)

Les trois paliers API seule durent chacun 60 s puis laissent finir les itérations en cours. Ils servent **120**, **1 190** et **5 956** réponses HTTP 200, soit 1,83, 17,92 et 89,14 réponses par seconde. Redis sert respectivement 100, 1 170 et 5 936 réponses. Le palier combiné à dix utilisateurs sert **120 réponses HTTP 200** sur les 60 premières secondes, puis 357 sur l’ensemble des 180 s. Redis sert 185 des 357 réponses. Aucun palier ne relève de refus HTTP, d’erreur HTTP ou d’expiration.

| Lecture | API seule, 10 | API seule, 100 | API seule, 500 | Combiné, 10 |
|---|---:|---:|---:|---:|
| Fiche personne | 2 / 23,5 / 31,9 | 2 / 3 / 11,5 | 1 / 2 / 3 | 2,5 / 17,2 / 18,6 |
| Fiche organisation | 2 / 16,8 / 18,6 | 2 / 3 / 12 | 1 / 2 / 3 | 3 / 16,6 / 20 |
| Recherche textuelle | 2 / 26,6 / 30,1 | 2 / 2 / 15,2 | 1 / 2 / 5 | 2 / 24,2 / 25 |
| Chronologie | 2 / 86,6 / 122,1 | 2 / 3 / 43,2 | 1 / 2 / 8,1 | 2 / 68,2 / 79,2 |
| Relations directes | 2 / 46,5 / 56,5 | 2 / 3 / 23,7 | 1 / 2 / 3 | 27 / 42,2 / 51,2 |
| Expansion | 2 / 120,3 / 170,5 | 2 / 3 / 60,2 | 1 / 2 / 4,4 | 2 / 81,2 / 89,3 |
| Multicritère | 2 / 301,6 / 340,3 | 2 / 4,7 / 200,8 | 1 / 3 / 59,7 | 91 / 249 / 264,8 |
| Chemin borné | 2 / 58,2 / 86 | 2 / 2,8 / 23,5 | 1 / 2 / 3 | 2 / 46 / 62,4 |
| Employeurs communs | 2 / 438,8 / 515,8 | 2 / 3 / 297 | 1 / 2 / 186,6 | 137,5 / 564,5 / 575,6 |
| Transition privée vers publique | 2 / 254,7 / 266,1 | 2 / 3 / 483,5 | 1 / 2 / 42,8 | 196 / 364 / 391,9 |

Chaque cellule donne p50, p95 et p99 en millisecondes, côté client. Le palier combiné fournit 35 à 36 mesures par route. Le palier API seule à 500 en fournit 589 à 604. Sur le poste, le pic CPU utilisateur et système échantillonné toutes les deux secondes passe de 12 % au palier API seule à 500 à 26 % pour le scénario combiné à dix. Les maxima RSS des processus de qualification atteignent 215 Mio pour l’API et 166 Mio pour le worker pendant la campagne.

Le collecteur admet l’édition DILA du 12 décembre 2026 avec 38 021 observations, à partir de 28 885 entrées reçues dont 1 964 rejetées. Son empreinte de JSON concorde avec celle de l’export archivé. Le worker publie le lot via RabbitMQ et rapporte le reçu `canonical_identity` 51,919 s après l’admission. L’événement produit 54 confirmations nominales et neuf confirmations d’affiliation, et supplante les décisions correspondantes de l’édition précédente. Les cinq rapprochements Assemblée–DILA de référence conservent leurs identités et une preuve visible. [Référentiel DILA](https://www.data.gouv.fr/datasets/referentiel-de-lorganisation-administrative-de-letat)

L’enrichissement d’une unité légale par l’Annuaire des entreprises démarre pendant que la projection DILA attend son reçu. Il confirme l’unité et réutilise le résultat déjà enregistré. Le collecteur JORF met en file 41 articles de l’archive quotidienne `JORF_20261212-004531.tar.gz`. Le journal comptabilise zéro tentative OpenAI. [Annuaire des entreprises](https://www.data.gouv.fr/dataservices/api-recherche-entreprises) · [Archives JORF](https://echanges.dila.gouv.fr/OPENDATA/JORF/)

Une nouvelle arête DILA répond HTTP 200 sous charge. Le retrait par la CLI rend sa preuve inaccessible en HTTP 404 alors que la même charge est encore active. La réponse de la preuve indépendante de l’Assemblée reste identique. À la fin du scénario, la file de publication compte zéro envoi en attente et zéro échec. Les 41 articles JORF restent différés pendant l’essai. Les archives officielles et le relevé des demandes sont conservés pour le rejeu. La copie de qualification a été supprimée après l’export des mesures.

#### Paliers combinés à 100 et 500 utilisateurs

Chaque palier repart d’une nouvelle restauration analysée du même corpus et fait rejouer les mêmes archives DILA et JORF, le même enrichissement d’entreprise et un retrait en cours de charge. Avant le palier à 100, la première lecture à froid de la preuve témoin a répondu 503. Le même appel a répondu 200 au contrôle suivant, puis a été servi par Redis. Les mesures de charge commencent après ce contrôle de disponibilité.

| Palier | HTTP 200 sur les 60 premières secondes | HTTP 200 sur le palier | Réponses Redis | Réponses/s | Mesures par route après 10 s |
|---|---:|---:|---:|---:|---:|
| 100 utilisateurs | 1 187 | 3 579 | 3 264 | 19,21 | 338 à 341 |
| 500 utilisateurs | 5 932 | 17 896 | 17 500 | 95,72 | 1 685 à 1 701 |

Tous les appels prévus pendant les paliers reçoivent HTTP 200. Les huit opérations avec une cible de p95 la respectent dans ce scénario. Les valeurs sont des mesures côté client en millisecondes, dans l’ordre p50, p95, p99.

| Lecture | Combiné, 100 | Combiné, 500 |
|---|---:|---:|
| Fiche personne | 2 / 13,1 / 19,6 | 1 / 2 / 18,1 |
| Fiche organisation | 2 / 14 / 18 | 1 / 2 / 16 |
| Recherche textuelle | 2 / 19 / 24,6 | 1 / 2 / 24 |
| Chronologie | 2 / 65 / 88,2 | 1 / 3 / 82 |
| Relations directes | 2 / 38 / 59,7 | 1 / 2 / 45 |
| Expansion | 2 / 64,6 / 91,3 | 1 / 3 / 89 |
| Multicritère | 2 / 211 / 278,6 | 1 / 187 / 492 |
| Chemin borné | 2 / 34,1 / 82,5 | 1 / 2 / 51,3 |
| Employeurs communs | 2 / 548,4 / 656 | 1 / 519 / 821 |
| Transition privée vers publique | 2 / 313,3 / 431,2 | 1 / 284,4 / 747,7 |

Le pic CPU utilisateur et système atteint 37 % puis 47 %. PostgreSQL compte au plus 13 puis 23 sessions, dont 6 puis 16 pour l’API et 3 pour le worker à chaque palier. L’échantillonnage observe au plus une session en attente de verrou à chaque palier et respectivement une et quatre sessions en attente d’E/S. Les deux essais enregistrent zéro interblocage et environ 8,4 Mio de données temporaires. À 500, les maxima RSS des processus atteignent 227 Mio pour l’API et 172 Mio pour le worker.

Chaque admission DILA ajoute 38 021 observations et reçoit le reçu de projection après 62,391 s puis 63,424 s. Les cinq rapprochements Assemblée–DILA conservent leurs preuves. La nouvelle arête répond 200, puis 200 depuis Redis et 404 après retrait alors que la charge continue. La preuve témoin indépendante garde exactement le même contenu. Les 41 analyses JORF restent différées, avec zéro tentative OpenAI. Le contrôle de l’unité légale aboutit dans les deux essais. La file de publication redescend à zéro attente et zéro échec. Un événement de l’édition JORF 10 sans reçu date déjà du 9 décembre dans le corpus de départ.

#### Bornes du graphe et lectures restantes

Sur un nœud à fort degré du corpus, l’expansion bornée à 2 niveaux, 30 nœuds et 50 arêtes répond 200 en 1,709 s et indique la troncature à 30 nœuds et 29 arêtes. La preuve est ensuite chargée par sa propre route en 1,343 s pour 1 143 octets. Deux pages de trois voisins suivent l’ordre des identifiants. Le sens entrant renvoie trois arêtes du bon côté et le sens sortant une liste vide pour ce nœud. Un chemin positif contient une arête et un filtre sans relation renvoie un chemin absent sans troncature. Au maximum de 4 niveaux, 256 nœuds et 1 000 arêtes, deux lectures répondent 503 après environ 2 s. Un troisième essai sur l’aperçu reproduit le 503 en 2,06 s pendant la lecture du voisinage. Les 222 arêtes entrantes ordinaires concernent 209 personnes et une même édition des conseillers régionaux. PostgreSQL lit les arêtes seules en 0,135 ms. Avec le contrôle de publication, la même lecture prend 1 565,5 ms et touche 53 063 buffers. La vérification de l’édition et de l’organisation se répète pour chaque arête. Ce cas reste à corriger et la mesure isolée à fort degré dépasse la cible de 300 ms.

#### Pagination selon les bornes restantes

Lorsqu’une expansion demande moins de nœuds que le maximum de l’API, elle borne la première page par le nombre de nœuds et d’arêtes encore disponibles. Une page pleine reste suivie de la suivante lorsqu’il faut déterminer la troncature. Une arête vers un nœud déjà rencontré peut donc encore être rendue à la limite du nombre de nœuds, tant que la limite d’arêtes le permet. L’ordre du parcours et les limites des chemins sont conservés.

Le profil de la requête complète a isolé les contrôles répétés des preuves de fonctions datées. Leur coût domine celui du prédicat de publication ordinaire pris seul. La variante SQL intégrée au voisinage a ralenti la route malgré un gain dans l’essai isolé. Le rejeu de la pagination sur la copie intégrale retrouve les mêmes 30 nœuds, 29 arêtes et la même troncature que l’aperçu. Les deux pages de voisins, leurs sens, le chemin positif, le chemin filtré absent et les deux routes de preuve renvoient le même JSON. La lecture isolée à 30 nœuds prend 1,372 s sur la copie. Les deux versions rendent les mêmes 294 arêtes pour 237 nœuds à profondeur 1. Elles rendent aussi les mêmes dix arêtes et signalent la troncature quand la limite d’arêtes passe à dix. Le parcours à profondeur 4 et 256 nœuds expire encore à 2,033 s.

#### Palier API seule à 100 utilisateurs

Le palier prolongé de 130 s sur la copie intégrale utilise le parcours avec transition privée vers publique. Il sert 2 588 réponses HTTP 200, dont 2 539 depuis Redis, à 18,94 réponses par seconde. Chaque ligne donne le nombre de lectures après les dix premières secondes et les latences p50, p95 et p99 en millisecondes.

| Lecture | Mesures | p50 / p95 / p99 |
|---|---:|---:|
| Fiche personne | 240 | 2 / 2 / 12,6 |
| Fiche organisation | 239 | 2 / 2 / 11,6 |
| Recherche textuelle | 241 | 2 / 2 / 18 |
| Chronologie | 242 | 2 / 3 / 53,2 |
| Relations directes | 237 | 2 / 2 / 28,6 |
| Expansion | 241 | 2 / 3 / 73,4 |
| Multicritère | 235 | 2 / 3 / 166,2 |
| Chemin borné | 241 | 2 / 2 / 30,6 |
| Employeurs communs | 242 | 2 / 2 / 276,1 |
| Transition privée vers publique | 240 | 2 / 2 / 192,6 |

Sur la partie échantillonnée du palier, le CPU utilisateur et système atteint 5 % au maximum. PostgreSQL compte au plus quatre sessions pour l’API et aucun interblocage. Le maximum RSS du processus API est de 176 Mio.

#### Palier prolongé API seule à 10 utilisateurs

La première tentative a commencé alors qu’un checkpoint de la restauration écrivait encore. Elle a relevé un HTTP 500 sur la chronologie et deux HTTP 503 sur l’expansion et le chemin. Les trois lectures ont expiré dans PostgreSQL tandis que l’attente d’E/S du poste atteignait 33 %. La sonde de l’expansion lancée pendant l’analyse de la copie a également répondu 503 en 2,025 s. Ces relevés restent associés à la phase de restauration.

Après la fin des écritures de restauration, l’API Release `3b5f90f` a été redémarrée, Redis vidé et la mesure de 19 minutes lancée sur la même copie analysée. Le scénario conserve les dix opérations, la transition privée vers publique et une pause de trois à sept secondes entre consultations. Il sert 120 réponses HTTP 200 dans la première minute puis 2 271 sur l’ensemble du palier, dont 1 927 depuis Redis. Le débit mesuré est de 1,99 requête par seconde, avec zéro refus, erreur ou expiration. Les huit opérations assorties d’une cible de p95 la respectent. Les latences du tableau sont mesurées côté client et excluent les dix premières secondes.

| Lecture | Mesures | p50 / p95 / p99 en ms |
|---|---:|---:|
| Fiche personne | 226 | 2 / 14 / 16 |
| Fiche organisation | 225 | 2 / 14 / 17,8 |
| Recherche textuelle | 226 | 2 / 19 / 24,5 |
| Chronologie | 223 | 2 / 58,9 / 84,2 |
| Relations directes | 227 | 2 / 34,7 / 80,1 |
| Expansion | 226 | 2 / 78,5 / 192,5 |
| Multicritère | 226 | 2 / 201,8 / 310,8 |
| Chemin borné | 224 | 2 / 36 / 81,3 |
| Employeurs communs | 224 | 2 / 407,6 / 554,5 |
| Transition privée vers publique | 225 | 2 / 263,2 / 375,4 |

Le pic de CPU utilisateur et système atteint 23 % sur le poste, l’attente d’E/S 2 % et le pic mémoire du service API environ 131 Mio. PostgreSQL compte au plus trois sessions API et relève 223 710 blocs lus, aucun octet temporaire supplémentaire et zéro interblocage. Les 813 événements et les compteurs d’attente restent stables. Aucun appel OpenAI n’est enregistré.

#### Palier combiné prolongé à 10 utilisateurs

Le même binaire Release et la même copie analysée servent 2 261 réponses HTTP 200 en 19 minutes, dont 1 276 depuis Redis. L’API a été redémarrée et Redis vidé avant le palier. Le débit mesuré est de 1,98 requête par seconde, avec 121 réponses la première minute et zéro refus, erreur ou expiration. Les 173 requêtes de la fenêtre allant du démarrage jusqu’au retrait de l’arête réussissent également. Les huit cibles de p95 sont respectées sur le palier.

| Lecture | Mesures après 10 s | p50 / p95 / p99 en ms |
|---|---:|---:|
| Fiche personne | 224 | 2 / 15 / 18 |
| Fiche organisation | 223 | 2 / 15 / 21,1 |
| Recherche textuelle | 226 | 2 / 24,8 / 31 |
| Chronologie | 223 | 2 / 74,7 / 107,5 |
| Relations directes | 226 | 2 / 39 / 68,5 |
| Expansion | 224 | 2 / 89,9 / 158,9 |
| Multicritère | 224 | 3 / 233 / 294,6 |
| Chemin borné | 223 | 2 / 44,9 / 157,9 |
| Employeurs communs | 224 | 3 / 516,8 / 601,3 |
| Transition privée vers publique | 225 | 2 / 329,8 / 440,7 |

Les connecteurs DILA, JORF et Annuaire des entreprises lisent les archives enregistrées. Les imports et l’enrichissement utilisent les commandes habituelles. RabbitMQ et le worker publient le lot DILA de 38 021 observations, à partir de 28 885 entrées et 1 964 rejets. Le reçu arrive 73,713 s après l’admission. L’enrichissement de l’unité légale aboutit et les 41 analyses JORF restent en file. Aucun appel OpenAI n’est enregistré. Les cinq rapprochements Assemblée–DILA de l’annexe 16 conservent leurs identités et leurs deux clés de preuve. La nouvelle arête répond 200, puis 200 depuis Redis et 404 après retrait, pendant le palier. La preuve témoin reste identique.

Le pic de CPU utilisateur et système atteint 29 % sur le poste, l’attente d’E/S 1 % et le pic mémoire du service API environ 132 Mio. Le RSS du worker relevé après la publication atteint environ 171 Mio. PostgreSQL compte au plus trois sessions API, trois sessions worker, une attente de verrou et une attente d’E/S. Il relève 1 111 867 blocs lus, 8,4 Mio temporaires supplémentaires et zéro interblocage. La file de publication ne conserve aucun nouvel événement en attente de reçu à la fin de l’essai.

Après le palier, l’expansion du nœud à fort degré répond séparément en 718 ms avec la borne de 30 nœuds et renvoie le même résultat de 30 nœuds et 29 arêtes avec troncature. Aux limites maximales, la lecture renvoie 503 en 2,018 s.

#### Chargement et retrait d’une preuve d’arête

Le scénario séparé à 20 utilisateurs sert 279 réponses HTTP 200, dont 276 depuis Redis. Après les dix premières secondes, les 233 mesures donnent 2 ms au p50, 2 ms au p95 et 510,4 ms au p99. La réponse de la preuve mesure 1 080 octets pour chaque lecture.

Sur un voisin de l’institution à fort degré, la preuve et sa fiche source répondent 200. La deuxième lecture de la preuve provient de Redis. Le retrait de l’observation des conseillers régionaux fait disparaître l’arête du voisinage et renvoie 404 sur les deux routes de preuve dès la lecture suivante. La preuve témoin indépendante garde exactement son contenu et les cinq rapprochements Assemblée–DILA conservent leurs preuves.

Les paliers combinés qualifient les collectes rejouées et le retrait. La mesure au débit quotidien de production reste ouverte.

#### Recherche du retrait par document

Sur la copie intégrale, PostgreSQL calcule les clés de retrait 24 700 fois pour sélectionner 256 arêtes incidentes au conseil régional d’Île-de-France. La migration 361 borne la recherche au document du lot et à sa source, dont la clé étrangère garantit la correspondance. Le nombre de calculs descend à 4 368. Deux passages mesurent 1,72–1,82 s sur la référence et 1,03–1,05 s après migration. Les pages de 31 et de 256 arêtes concordent dans le même ordre.

La lecture en masse des preuves de relations et de décisions compte 411 884 observations dans les deux versions. Elle prend 1,02 s après migration et 1,60 s sur la référence. Les compteurs de couverture et les indicateurs publics de qualité concordent. Les deux routes répondent respectivement en 8,36 et 7,55 s après migration, contre 9,44 et 8,67 s sur la référence. La commande `quality` complète a dépassé 50 s dans l’essai sur la référence. Un autre essai ajoute 69 demandes de retrait exactes ou historiques, puis compare les résultats dans les deux sens. Les 293 couples document–clé retirée et les 35 496 observations publiques concordent.

L’API rend les mêmes voisinages, la même pagination, les mêmes résultats de chemin et la même preuve témoin. L’expansion de 30 nœuds conserve ses 29 arêtes et sa troncature. L’expansion aux limites maximales renvoie encore 503. Le retrait réel d’un document régional dans la copie invalide la preuve mise en cache, sa fiche source et le voisinage dont la racine est portée par ce document. Les trois routes renvoient 404. La preuve témoin indépendante et les cinq rapprochements Assemblée–DILA restituent leurs preuves de référence après ce retrait.

#### Résolution des alias d’une personne dans le graphe

L’expansion maximale du conseil régional d’Île-de-France lit d’abord ses 294 arêtes. Les 30 requêtes suivantes reviennent vides, après avoir contrôlé les alias publics des 236 personnes. La migration 363 part des couples projetés vers la personne canonique et laisse le résolveur vérifier sa preuve publique. Lorsque des méthodes disposent d’une vue distincte pour les voisins, la requête conserve aussi leur contrôle.

La comparaison sur les 1 557 personnes qui constituent une extrémité projetée retrouve exactement les 779 appartenances de référence. Elle prend 10,3 s après migration et 23,6 s sur la référence. Avec un délai de diagnostic étendu, le parcours maximal restitue les mêmes 237 nœuds et 294 arêtes, en 3,56–3,63 s après migration et 4,23–4,79 s sur la référence. Le délai public de deux secondes entraîne encore un HTTP 503 sur ce parcours. L’expansion de 30 nœuds, la pagination, les deux sens et les chemins avec ou sans résultat concordent. Les voisinages de personnes résolues par affiliation officielle et par citation nominale concordent également.

Sur la copie intégrale, le retrait réel de l’observation qui corrobore un mandat régional retire cette preuve de la réponse servie jusque-là depuis Redis et détache l’alias du voisinage. La preuve principale, la preuve témoin indépendante et les deux preuves de chacun des cinq rapprochements Assemblée–DILA concordent après le retrait.

Un nouvel essai du parcours de lecture sur la copie intégrale compare des lots de 8, 16, 32 et 64 nœuds à développer. Les sept résultats de comparaison restituent les mêmes identifiants ordonnés et les mêmes troncatures. À la limite de 256 nœuds et de 1 000 arêtes, chaque essai du conseil régional d’Île-de-France retrouve 237 nœuds et 294 arêtes. Les temps médians de trois passages par taille passent de 3,414 s avec 8 nœuds à 2,563 s avec 64. Les grandes tailles ralentissent également la petite expansion d’une personne. Le délai public de deux secondes reste dépassé et la taille des lots demeure de huit.

Le profil des 30 lectures de second niveau compte 1,15 s dans la résolution des membres. Les 182 arêtes incidentes encore examinées sont des corroborations de mandats dont l’arête principale a déjà été lue. Un filtre SQL exploratoire écarte les racines qui ne peuvent ajouter d’arête et conserve les huit dossiers témoins qui en ajoutent. La résolution et la lecture du premier niveau, suivies de ce filtre, prennent de 1,754 à 1,940 s sur trois sessions PostgreSQL. L’intégration demande encore un contrôle des retraits réels et une mesure HTTP avec les mêmes limites. Le délai public reste de deux secondes.

#### Validation des alias après la sélection des arêtes candidates

La lecture des résumés sélectionne les arêtes par alias projeté, puis vérifie l’appartenance publique de chaque alias dont la sélection donne un résultat. Ce contrôle précède la déduplication et la pagination de la réponse. La lecture des pièces individuelles conserve la vérification des membres avant la sélection. Aux limites maximales de l’expansion, le parcours développe jusqu’à 64 nœuds du même niveau par requête et borne la première page à 128 liens par nœud dans ces grands lots. Il reprend la pagination si cette page est pleine.

Sur la copie isolée du corpus intégral, le parcours maximal du conseil régional d’Île-de-France renvoyait HTTP 503 à deux secondes. La compilation de référence dotée d’un délai de diagnostic enregistre le parcours complet en 3,41 à 3,58 s. Avec le délai public, les trois appels après modification renvoient HTTP 200 en 1,55 à 1,70 s, avec exactement les mêmes 237 nœuds, 294 arêtes, ordre et indicateur de troncature. Le voisinage, la pagination d’une personne, les voisins communs, le filtre de dates, les deux chemins témoins et les preuves individuelles concordent. Les mesures comparent des lectures isolées sans Redis.

Le retrait d’une corroboration détache l’alias concerné, conserve la preuve principale et restitue le même graphe que la référence. Dans un second dossier, le retrait de l’arête principale donne HTTP 404 sur sa preuve. L’arête d’appui redevient consultable avec sa propre preuve. Les 17 rapprochements qualifiés de l’Assemblée conservent leurs deux pièces.

Le premier appel maximal sur la prévisualisation a expiré après le premier redémarrage. Après actualisation des statistiques PostgreSQL des tables utilisées, l’API de prévisualisation restitue les 237 nœuds et 294 arêtes en 2,36 s côté client lors de la première lecture, puis en 12 et 2,4 ms depuis Redis. L’annuaire et la fiche du conseil régional répondent en HTTP 200.

#### Retraits ciblés lors de la lecture des identités

La lecture par identifiant matérialisait les retraits documentaires et nominatifs de toutes les identités à chaque appel. La migration 375 associe ces retraits au document ou au dossier nominal de l’identité recherchée. Les lectures en masse utilisent la même vue. Le rejeu SQL des 294 arêtes du conseil régional d’Île-de-France passe de 1,27 s à 0,83 s avec les mêmes résultats ordonnés. La liste des 153 074 identités candidates garde la même empreinte. Trois retraits d’essai, sur un document DILA, un article JORF et une observation régionale, masquent ensemble 19 003 identités sur la copie. La comparaison dans les deux sens ne trouve aucun écart entre les deux définitions.

Sur la copie intégrale, la médiane de trois lectures HTTP sans Redis passe de 656 à 348 ms pour 30 nœuds et 29 arêtes, et de 1,70 à 1,21 s pour 237 nœuds et 294 arêtes. Les réponses concordent avec la référence, y compris les troncatures, les voisinages filtrés, les preuves régionales et la fiche des deux nominations corroborées du JORF. Les chiffres de couverture et les indicateurs de qualité concordent lorsque la date de calcul est écartée. Le retrait du décret d’attributions par la commande standard sépare les deux identités dans le graphe. Les deux nominations et la preuve régionale témoin restent publiques.

La prévisualisation est passée à la migration 375. Dans une série de trois requêtes hors cache après démarrage des lectures, l’expansion de 30 nœuds répond en 352 à 381 ms. Cette mesure reste au-dessus de la cible de 300 ms. L’expansion maximale rend 237 nœuds et 294 arêtes en 1,37 à 1,40 s. Une lecture répétée des 30 nœuds est servie par Redis en 5 ms. L’annuaire répond HTTP 200. Les dossiers JORF vérifiés conservent leurs preuves, dont les trois pièces du rapprochement des deux nominations.

#### Palier combiné à 500 utilisateurs après l’allègement du graphe

Le binaire Release de `bb5e9a2` utilise une nouvelle copie du corpus intégral, analysée après restauration. PostgreSQL, Redis et RabbitMQ sont isolés du réseau externe. Le poste dispose de 16 processeurs logiques. Le limiteur conserve 16 lectures actives et quatre places en file. Le scénario k6 rejoue les dix parcours, dont une transition privée vers publique attestée, avec une pause de trois à sept secondes entre consultations. [Scénario k6](qualification-lectures.k6.js)

Le palier de 180 s sert **17 944 réponses HTTP 200**, dont **17 603 depuis Redis**, à 99,51 réponses par seconde. Les 60 premières secondes comptent 5 925 réponses et la période allant jusqu’au retrait en compte 5 906. Le relevé n’enregistre aucun refus ni expiration SQL. Les huit opérations assorties d’une cible de p95 la respectent pour ce scénario. Les latences du tableau sont mesurées côté client et excluent les dix premières secondes.

| Lecture | Mesures | p50 / p95 / p99 en ms |
|---|---:|---:|
| Fiche personne | 1 700 | 1 / 2 / 16 |
| Fiche organisation | 1 703 | 1 / 2 / 14 |
| Recherche textuelle | 1 699 | 1 / 2 / 18 |
| Chronologie | 1 699 | 1 / 2 / 67 |
| Relations directes | 1 702 | 1 / 2 / 35 |
| Expansion | 1 701 | 1 / 2 / 80 |
| Multicritère | 1 704 | 1 / 47,5 / 233,9 |
| Chemin borné | 1 699 | 1 / 2 / 39 |
| Employeurs communs | 1 703 | 1 / 300,7 / 578 |
| Transition privée vers publique | 1 702 | 1 / 128,8 / 349 |

L’import DILA admet 38 021 observations à partir de 28 885 entrées et 1 964 rejets. Le worker publie l’édition et enregistre le reçu en 47,4 s après l’admission. L’enrichissement d’entreprise, rendu éligible pendant l’attente du reçu, aboutit avec la réponse archivée. Le rejeu JORF met 41 analyses en file. Aucune tentative OpenAI supplémentaire n’est enregistrée. Les 52 livraisons initiales déjà munies d’un reçu sont acquittées avant le palier. Après le palier, aucune publication ne reste en attente ou en échec. L’événement JORF sans reçu du relevé initial est toujours présent.

Pendant les lectures, une nouvelle preuve DILA répond 200, puis 200 depuis Redis et 404 après retrait par la CLI. La preuve témoin reste identique. Les 17 rapprochements Assemblée–DILA gardent leurs identités, leurs deux clés et leurs fonctions attestées. Deux repères DILA passent de `/service/7027` à `/service/7028` pour le même service dans l’archive. Les deux pièces restent visibles à leurs nouveaux repères dans le graphe. Un retrait ciblé après le palier masque l’une de ces preuves précédemment servies depuis Redis. La reconstruction DILA en 35,4 s conserve ce retrait et les 16 autres rapprochements sans nouvelle tentative OpenAI.

Le CPU atteint 50 % sur les échantillons du poste et l’attente d’E/S 2 %. PostgreSQL compte au plus 15 sessions, dont 10 pour l’API et quatre pour le worker, et relève environ 8,4 Mio temporaires sans interblocage. Le relevé du RSS des processus reste à refaire. Ce palier couvre une édition DILA et un enrichissement archivé. Le débit quotidien de production et le recalcul sous des écritures plus fréquentes restent à mesurer.

#### Paliers API seule sur le corpus après reprise du JORF

La compilation Release de `6fc4758` a été exécutée sur une restauration du corpus de prévisualisation, avec le JORF en révision 10, Redis isolé et les statistiques PostgreSQL actualisées. Le scénario k6 habituel a couvert les dix parcours, dont une transition privée vers publique attestée. Les lectures de contrôle des dix routes ont répondu HTTP 200 avant les paliers. La période d’échauffement exclut les dix premières secondes. [Scénario k6](qualification-lectures.k6.js)

| Utilisateurs | Durée | Réponses 200 | Réponses Redis | Réponses par seconde | Mesures par parcours après échauffement |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 10 | 60 s | 120 | 110 | 2,02 | 9 à 10 |
| 10 | 1 120 s | 2 227 | 1 897 | 1,99 | 220 à 223 |
| 100 | 120 s | 2 389 | 2 349 | 19,91 | 216 à 224 |
| 500 | 90 s | 8 953 | 8 923 | 99,50 | 792 à 806 |

| Lecture | 10 utilisateurs p50 / p95 / p99, en ms | 100 utilisateurs p50 / p95 / p99, en ms | 500 utilisateurs p50 / p95 / p99, en ms |
| --- | ---: | ---: | ---: |
| Fiche personne | 2 / 15 / 20 | 2 / 2 / 5 | 1 / 2 / 9 |
| Fiche organisation | 2 / 15 / 38 | 2 / 2 / 15 | 1 / 2 / 6 |
| Recherche textuelle | 2 / 20 / 26 | 2 / 2 / 20 | 1 / 2 / 4 |
| Chronologie professionnelle | 2 / 58 / 127 | 2 / 2 / 46 | 1 / 2 / 3 |
| Relations directes | 2 / 33 / 57 | 2 / 3 / 32 | 1 / 2 / 3 |
| Expansion bornée | 2 / 78 / 156 | 2 / 3 / 63 | 1 / 2 / 7 |
| Recherche multicritère | 211 / 366 / 428 | 48 / 189 / 230 | 11 / 43 / 67 |
| Recherche de chemin | 2 / 35 / 106 | 2 / 3 / 33 | 1 / 2 / 9 |
| Employeurs communs | 2 / 393 / 626 | 2 / 2 / 314 | 1 / 2 / 3 |
| Transition privée vers publique | 2 / 305 / 466 | 2 / 3 / 234 | 1 / 2 / 54 |

Sur les trois paliers complets, les huit p95 restent sous leurs objectifs et chacune des dix routes dépasse 200 mesures après échauffement. Toutes les requêtes reçoivent HTTP 200. L’API atteint respectivement 205, 195 et 216 Mio de RSS échantillonné à 10, 100 et 500 utilisateurs. Les échantillons PostgreSQL comptent au plus deux, trois et cinq sessions, sans attente de verrou. PostgreSQL n’ajoute aucun octet temporaire ni interblocage. Le CPU moyen de l’hôte atteint respectivement 10,5 %, 6,4 % et 6,6 %. Le nombre de tentatives d’analyse reste à 104. La collecte, l’enrichissement et la projection simultanés relèvent des essais de charge combinée.

#### Palier combiné à 10 utilisateurs sur la révision JORF 12

Le binaire Release de `94ec754` utilise une copie intégrale restaurée et analysée, avec ses propres PostgreSQL, Redis et RabbitMQ. La minute exploratoire en API seule sert 120 réponses HTTP 200, dont 109 depuis Redis. La comparaison en API seule de 19 minutes sert 2 271 réponses HTTP 200, dont 1 913 depuis Redis, à 1,99 requête par seconde. Le palier combiné de même durée sert 2 256 réponses HTTP 200, dont 988 depuis Redis, à 1,98 requête par seconde. Les latences côté client excluent les dix premières secondes. Chaque route fournit de 223 à 227 mesures en API seule.

| Lecture | API seule p50 / p95 / p99, en ms | Charge combinée p50 / p95 / p99, en ms | Mesures combinées |
| --- | ---: | ---: | ---: |
| Fiche personne | 2 / 17 / 19 | 5 / 17 / 22 | 224 |
| Fiche organisation | 2 / 15 / 25 | 5 / 17 / 25 | 223 |
| Recherche textuelle | 2 / 23 / 47 | 17 / 28 / 35 | 225 |
| Chronologie professionnelle | 2 / 56 / 71 | 46 / 78 / 135 | 223 |
| Relations directes | 2 / 33 / 65 | 14 / 39 / 72 | 224 |
| Expansion bornée | 2 / 90 / 188 | 62 / 100 / 180 | 223 |
| Recherche multicritère | 2 / 190 / 310 | 129 / 218 / 269 | 223 |
| Recherche de chemin | 2 / 39 / 106 | 30 / 50 / 125 | 223 |
| Employeurs communs | 2 / 459 / 581 | 297 / 598 / 794 | 224 |
| Transition privée vers publique | 2 / 358 / 502 | 128 / 349 / 436 | 225 |

En API seule, les huit p95 respectent leurs objectifs. Le journal de cette instance ne relève aucune expiration SQL ni tentative d’analyse supplémentaire. L’API atteint 189 Mio de RSS. La capture JORF et les tests de prévisualisation ont aussi sollicité le poste pendant ce palier en utilisant des fichiers ou des bases distinctes. Le CPU moyen de l’hôte atteint 12,3 % et le pic d’attente d’E/S 15 %.

L’import DILA admet 38 021 observations à partir de 28 885 entrées et reçoit son reçu en 78,653 s. L’enrichissement d’entreprise aboutit avec la réponse HTTP archivée pendant une préparation de candidats nominatifs. Le worker démarre 153 résolutions nominatives pendant les lectures. Le quotidien JORF laisse 41 analyses en file. Le journal conserve ses 149 tentatives OpenAI et aucun lot distant n’est créé.

La nouvelle arête répond 200, puis 200 depuis Redis et 404 après le retrait par la CLI, pendant les lectures. La preuve indépendante reste identique. Le palier se termine avec zéro publication en attente, en échec ou sans reçu. Une requête de préparation des candidats est interrompue au signal d’arrêt du worker, après le relevé de fin. Les huit p95 respectent leurs objectifs. Les mesures atteignent 205 Mio de RSS pour l’API et 236 Mio pour le worker. Le CPU moyen du poste atteint 13,7 %, le pic d’attente d’E/S 10 %. PostgreSQL ajoute 8,4 Mio temporaires sans interblocage ni attente de verrou dans les échantillons. Ce palier couvre une édition DILA, un quotidien JORF, un enrichissement archivé et le traitement de la file nominale existante. La cadence quotidienne reste à qualifier.

#### Palier à 100 utilisateurs sur la révision JORF 12

La restauration remet le même corpus de référence en place avant de relancer le binaire `94ec754`. Le palier API seule de 120 s sert 2 393 réponses HTTP 200, dont 2 353 depuis Redis. Le palier combiné de 180 s sert 3 582 réponses HTTP 200 à 19,90 requêtes par seconde, dont 3 326 depuis Redis. Les huit objectifs de p95 sont respectés dans les deux configurations. La comparaison exclut les dix premières secondes pour chaque route.

| Lecture | API seule p50 / p95 / p99, en ms | Charge combinée p50 / p95 / p99, en ms | Mesures combinées |
| --- | ---: | ---: | ---: |
| Fiche personne | 2 / 2 / 16 | 2 / 14 / 19 | 340 |
| Fiche organisation | 2 / 2 / 13 | 2 / 13 / 18 | 341 |
| Recherche textuelle | 2 / 2 / 21 | 2 / 21 / 27 | 339 |
| Chronologie professionnelle | 2 / 3 / 54 | 2 / 52 / 69 | 338 |
| Relations directes | 2 / 2 / 30 | 2 / 32 / 63 | 340 |
| Expansion bornée | 2 / 3 / 69 | 2 / 68 / 111 | 339 |
| Recherche multicritère | 2 / 2 / 153 | 2 / 170 / 289 | 340 |
| Recherche de chemin | 2 / 2 / 37 | 2 / 32 / 46 | 339 |
| Employeurs communs | 2 / 2 / 505 | 2 / 500 / 693 | 340 |
| Transition privée vers publique | 2 / 14 / 332 | 2 / 276 / 352 | 337 |

Le lot DILA reçoit son reçu en 76,303 s. La preuve de la nouvelle arête répond 200 puis 200 depuis Redis. Elle répond 404 après retrait, pendant le palier. La preuve témoin garde son contenu. L’enrichissement d’entreprise utilise la réponse archivée et 41 analyses du quotidien JORF restent en file. Le journal reste à 149 tentatives OpenAI et la file de publication rejoint son état initial. Les traces recensent la préparation des candidats dans le worker. La seule annulation SQL enregistrée intervient au signal d’arrêt après le relevé de fin.

L’API atteint 205 Mio de RSS et le worker 203 Mio. Le CPU moyen du poste atteint 16,7 % et le pic d’attente d’E/S 2 %. PostgreSQL ajoute 8,4 Mio temporaires sans interblocage. Les 217 à 225 mesures par route en API seule et les 337 à 341 en charge combinée dépassent le minimum prévu.

#### Palier à 500 utilisateurs sur la révision JORF 12

Sur la même copie de référence, l’API seule sert 8 950 réponses HTTP 200 en 90 s, dont 8 920 depuis Redis. Le palier combiné sert 17 939 réponses HTTP 200 en 180 s à 99,66 requêtes par seconde, dont 17 609 depuis Redis. Les huit objectifs de p95 sont respectés dans les deux configurations. Après dix secondes d’échauffement, chaque route fournit de 791 à 805 mesures en API seule et de 1 696 à 1 702 en charge combinée. Une lecture d’archive indépendante a occupé le poste au début du palier API seule. Elle a été suspendue avant le palier combiné.

| Lecture | API seule p50 / p95 / p99, en ms | Charge combinée p50 / p95 / p99, en ms |
| --- | ---: | ---: |
| Fiche personne | 2 / 3 / 4 | 1 / 2 / 18 |
| Fiche organisation | 1 / 3 / 3 | 1 / 2 / 19 |
| Recherche textuelle | 2 / 3 / 4 | 1 / 2 / 29 |
| Chronologie professionnelle | 2 / 3 / 10 | 1 / 2 / 88 |
| Relations directes | 2 / 3 / 8 | 1 / 2 / 51 |
| Expansion bornée | 2 / 3 / 3 | 1 / 2 / 101 |
| Recherche multicritère | 2 / 3 / 228 | 1 / 60 / 302 |
| Recherche de chemin | 1 / 3 / 5 | 1 / 2 / 58 |
| Employeurs communs | 1 / 3 / 427 | 1 / 435 / 788 |
| Transition privée vers publique | 1 / 3 / 300 | 1 / 154 / 410 |

Pendant les lectures, le lot DILA admet 38 021 observations et reçoit son reçu en 79,109 s. La preuve de la nouvelle arête répond 200, puis 200 depuis Redis et 404 après retrait. Le contenu de la preuve indépendante concorde avant et après. L’enrichissement d’entreprise aboutit à partir de la réponse archivée et 41 analyses du quotidien JORF restent en file. Le journal conserve ses 149 tentatives OpenAI et aucun lot distant n’est créé. La publication revient à zéro événement en attente, en échec ou sans reçu. Une requête du worker est annulée après son signal d’arrêt et la fin des mesures.

L’API atteint 213 Mio de RSS et le worker 184 Mio en charge combinée. Le CPU moyen du poste atteint 16,8 % et le pic d’attente d’E/S 3 %. PostgreSQL ajoute 8,4 Mio temporaires sans interblocage ni attente de verrou échantillonnée.

#### Rejeu avec la révision JORF 17 et la migration 375

Le commit `6e1b23f` est rejoué sur une copie intégrale de la prévisualisation, avec la révision JORF 17, les 41 588 décisions publiques et la migration 375. L’instance PostgreSQL 18 et Redis sont dédiés au rejeu. Le scénario k6 garde ses dix lectures et son intervalle de 3 à 7 s. Les percentiles excluent les dix premières secondes. L’API dispose d’un pool de 32 connexions, de 16 lectures actives et de quatre places en attente.

| Utilisateurs | Durée | HTTP 200 | Servies par Redis | Mesures par lecture après échauffement | Débit servi |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 10 | 60 s | 121 | 110 | 9–11 | 2,02/s |
| 100 | 120 s | 2 385 | 2 350 | 216–224 | 19,88/s |
| 500 | 90 s | 8 953 | 8 923 | 792–805 | 99,48/s |

| Lecture | 100 utilisateurs p50 / p95 / p99, en ms | 500 utilisateurs p50 / p95 / p99, en ms |
| --- | ---: | ---: |
| Fiche personne | 2 / 3 / 24 | 2 / 3 / 10 |
| Fiche organisation | 2 / 4 / 16 | 2 / 3 / 8 |
| Recherche textuelle | 2 / 3 / 18 | 2 / 3 / 37 |
| Chronologie professionnelle | 2 / 3 / 55 | 2 / 3 / 4 |
| Relations directes | 2 / 3 / 31 | 2 / 3 / 9 |
| Expansion bornée | 2 / 3 / 51 | 2 / 3 / 4 |
| Recherche multicritère | 49 / 177 / 230 | 13 / 47 / 78 |
| Recherche de chemin | 2 / 3 / 26 | 2 / 3 / 10 |
| Employeurs communs | 2 / 3 / 462 | 2 / 3 / 246 |
| Transition privée vers publique | 2 / 3 / 205 | 2 / 3 / 293 |

Les paliers API seule à 100 et 500 utilisateurs respectent les huit objectifs de p95 et le minimum de 200 mesures par lecture. Les trois paliers ne déclenchent aucun appel OpenAI ni interblocage. Le CPU moyen de l’hôte est de 6,3 %, 6,0 % et 8,0 % et le pic d’attente d’E/S de 1 %, 0 % et 1 %. Le RSS maximal échantillonné de l’API atteint 156, 183 et 203 Mio. PostgreSQL compte au plus deux, trois et sept connexions API, sans attente de verrou échantillonnée.

Le palier prolongé à dix utilisateurs sert 2 273 réponses HTTP 200 en 19 minutes, dont 1 922 depuis Redis. Chaque lecture cumule de 224 à 226 mesures après échauffement. Les huit p95 respectent leurs seuils. L’expansion bornée atteint 65 ms, la recherche de chemin 30 ms, les relations directes 33 ms et la recherche multicritère 149 ms. Le p95 des employeurs communs atteint 315 ms. Le CPU moyen de l’hôte est de 7,2 %, le pic d’attente d’E/S de 3 % et le RSS maximal de l’API de 203 Mio. PostgreSQL compte au plus trois connexions API et le nombre de tentatives OpenAI reste stable.

La sonde distincte de l’établissement `ff407e1a-3723-82d7-8037-5e8d85cfa320` aux limites maximales de quatre niveaux, 256 nœuds et 1 000 arêtes renvoie HTTP 503 en environ deux secondes. L’expansion bornée à 30 nœuds passe dans le scénario chronométré.

#### Charge combinée à 500 utilisateurs sur la révision JORF 17

Pendant 240 s de trafic programmé, k6 obtient 23 949 réponses HTTP 200, dont 23 511 depuis Redis, à 99,79 requêtes par seconde. Chaque lecture cumule de 2 290 à 2 309 mesures après échauffement. Les huit seuils sont respectés.

| Lecture | p50 / p95 / p99, en ms |
| --- | ---: |
| Fiche personne | 2 / 3 / 18 |
| Fiche organisation | 2 / 3 / 18 |
| Recherche textuelle | 2 / 3 / 26 |
| Chronologie professionnelle | 2 / 3 / 73 |
| Relations directes | 2 / 3 / 42 |
| Expansion bornée | 2 / 3 / 82 |
| Recherche multicritère | 2 / 9 / 238 |
| Recherche de chemin | 2 / 3 / 48 |
| Employeurs communs | 2 / 327 / 686 |
| Transition privée vers publique | 2 / 158 / 403 |

L’archive DILA ajoute une édition de 38 021 observations et son reçu arrive en 81,168 s. La preuve de la nouvelle arête répond 200, puis 200 depuis Redis et 404 après retrait, pendant le palier. Le témoin indépendant rend le même contenu. Le worker prépare les candidats et termine la projection. La file de publication rejoint son état initial, sans événement en échec ni reçu manquant. L’enrichissement d’entreprise utilise la réponse archivée et reporte sa prochaine échéance. Le quotidien JORF conserve 41 nouvelles analyses en file. Le journal des tentatives OpenAI et des lots distants reste identique.

Le CPU moyen de l’hôte est de 16,2 % et le pic d’attente d’E/S de 5 %. Les RSS maximaux échantillonnés atteignent 216 Mio pour l’API et 208 Mio pour le worker. Le pool API utilise jusqu’à 14 connexions, dont sept actives. PostgreSQL ajoute 8,4 Mio temporaires sans interblocage ni attente de verrou échantillonnée. Une préparation de candidats est annulée à l’arrêt du worker, huit secondes après la fenêtre de trafic. Un bail d’enrichissement d’entreprise est expiré au contrôle après arrêt.

Sur les 549 lignes protégées, 54 rapprochements nominaux pointent vers l’affectation correspondante dans la nouvelle édition DILA. Les titulaires, fonctions, organismes et références concordent. Les 54 localisateurs du nouveau fichier conduisent aux affectations attendues, dont six à une autre position dans le JSON. Les 44 lignes gouvernementales gardent leurs faits et leurs liens. Les onze preuves visibles référencent désormais le fichier DILA de la nouvelle édition. Les 41 588 décisions JORF et les trois pièces du rapprochement des nominations concordent. Dans une transaction annulée, le retrait par la clé DILA historique masque un rapprochement réassocié et garde le lien JORF témoin.

Les archives sont injectées au début de la fenêtre pour exercer un pic reproductible d’écritures. Le rapprochement avec une cadence quotidienne observée reste à mesurer.

#### Charge combinée à 100 utilisateurs sur la révision JORF 17

Le rejeu de 240 s reçoit 4 788 réponses HTTP 200, dont 4 453 depuis Redis, à 19,95 réponses par seconde. Chaque lecture cumule de 451 à 466 mesures après les dix premières secondes. Les huit p95 satisfont leurs seuils.

| Lecture | p50 / p95 / p99, en ms |
| --- | ---: |
| Fiche personne | 2 / 7 / 20 |
| Fiche organisation | 2 / 6 / 21 |
| Recherche textuelle | 2 / 20 / 30 |
| Chronologie professionnelle | 2 / 56 / 74 |
| Relations directes | 2 / 15 / 45 |
| Expansion bornée | 2 / 59 / 87 |
| Recherche multicritère | 2 / 138 / 229 |
| Recherche de chemin | 2 / 29 / 44 |
| Employeurs communs | 2 / 369 / 644 |
| Transition privée vers publique | 2 / 243 / 381 |

La révision DILA 2 reçoit son reçu après 86,056 s. Le retrait lancé pendant les lectures passe après une attente de verrou échantillonnée et rend la preuve inaccessible en 35,72 s après lancement de la commande. Avant le retrait, la preuve répond 200 avec et sans cache. La preuve indépendante reste identique après le 404 de l’arête retirée. Les 54 preuves nominales réassociées retrouvent les mêmes affectations dans la nouvelle archive. Les 44 lignes gouvernementales et les 41 588 décisions JORF concordent avec les contrôles du palier à 500.

Le CPU de l’hôte atteint 21,7 % en moyenne et l’attente d’E/S 9 % au maximum. L’API utilise au plus cinq connexions PostgreSQL et 206 Mio de RSS. Le worker atteint quatre connexions et 203 Mio. L’outbox revient à zéro publication en attente, en échec ou sans reçu. Les 41 analyses du quotidien JORF restent différées et le nombre d’appels OpenAI est stable. Une requête de préparation des candidats est annulée à l’arrêt du worker, après le relevé de fin.

#### Charge combinée prolongée à 10 utilisateurs sur la révision JORF 17

Le rejeu de 19 minutes sert 2 258 réponses HTTP 200, dont 939 depuis Redis, à 1,98 réponse par seconde. Chaque lecture cumule de 223 à 226 mesures après les dix premières secondes. Les huit p95 satisfont leurs seuils.

| Lecture | p50 / p95 / p99, en ms |
| --- | ---: |
| Fiche personne | 5 / 19 / 50 |
| Fiche organisation | 4 / 19 / 22 |
| Recherche textuelle | 18 / 32 / 37 |
| Chronologie professionnelle | 49 / 86 / 112 |
| Relations directes | 14 / 41 / 73 |
| Expansion bornée | 55 / 89 / 183 |
| Recherche multicritère | 117 / 195 / 285 |
| Recherche de chemin | 27 / 50 / 173 |
| Employeurs communs | 271 / 543 / 632 |
| Transition privée vers publique | 132 / 353 / 422 |

La révision DILA 2 reçoit son reçu après 82,114 s. Une nouvelle preuve répond 200, puis 200 depuis Redis. Le retrait la rend inaccessible en 32,07 s après lancement de la commande pendant les lectures. La preuve indépendante reste identique. Les contrôles retrouvent les 54 affectations réassociées dans les preuves nominales, les 44 lignes gouvernementales et les 41 588 décisions JORF.

L’API atteint 209 Mio de RSS et quatre connexions PostgreSQL. Le worker atteint 256 Mio et deux connexions. Le CPU moyen de l’hôte est de 14,1 % et le pic d’attente d’E/S de 37 %. L’outbox retrouve un état sans envoi en attente, en échec ou sans reçu. Les 41 analyses du quotidien JORF restent différées et le nombre d’appels OpenAI est stable. La trace d’annulation SQL correspond à l’arrêt du worker après le relevé de fin.

#### Lecture maximale du graphe après migration 376

Le profil du graphe de l’établissement `ff407e1a-3723-82d7-8037-5e8d85cfa320` localise l’essentiel du coût au dernier niveau. Les trois premières lectures SQL prennent 363 ms. La lecture suivante développe 44 nœuds, renvoie 312 arêtes candidates et prend 2,31 s. Deux essais limitant la lecture anticipée à huit et seize nœuds retrouvent exactement le même graphe, avec des durées proches de la référence. Le profil de huit nœuds de ce niveau montre notamment le coût des recherches d’emplois parlementaires déclarés et des recherches de partenaires d’exclusion dans les preuves gouvernementales.

La migration 376 vérifie d’abord qu’une arête peut correspondre à un emploi parlementaire projeté avant de contrôler sa publication. Le contrôle gouvernemental cherche les partenaires uniquement en présence d’une exclusion active. Sur le corpus de référence, les 12 arêtes sans candidat et les 24 arêtes avec emploi parlementaire public gardent les mêmes décisions de visibilité. Sur PostgreSQL isolé, les résultats concordent avant et après la migration lorsque l’exclusion touche un membre, lorsqu’elle touche le lien compagnon, après restauration de chaque exclusion et après retrait de l’ancre.

Sur la prévisualisation, l’expansion maximale de l’établissement renvoyait HTTP 503 en 2,04 s. Après migration, trois requêtes hors cache répondent HTTP 200 en 554, 576 et 633 ms, avec exactement les mêmes 256 nœuds, 263 arêtes, ordre et indicateur de troncature que le rejeu de diagnostic. Les deux lectures du conseil régional retrouvent leurs 237 nœuds et 294 arêtes en 1,39 et 1,53 s. L’annuaire répond HTTP 200. Les 549 lignes témoins, les 44 lignes de preuve gouvernementales, les 41 588 décisions JORF et les trois pièces du rapprochement des nominations concordent.

Ces mesures HTTP portent sur une prévisualisation sans exclusion active. Le test des exclusions vérifie les décisions de publication. Les paliers en charge déjà lancés restent sur le binaire et la migration 375 fixés pour leur comparaison.

### Chiffres de couverture

Sur la base de qualification intégrale, `/api/canonical/statistics` dépassait le délai SQL de dix secondes. Une mesure isolée de la lecture des fonctions montre que la jointure tardive aux éditions actives écarte 77,5 millions de paires. La requête sélectionne désormais les éditions en amont et réutilise un ensemble de preuves limité aux observations référencées. PostgreSQL applique les mêmes règles de visibilité et de retrait à cette lecture et aux recherches unitaires.

La comparaison retrouve exactement les mêmes 204 404 observations publiques sur les deux lectures de preuve, par différence dans les deux sens. La sélection des alias retrouve les mêmes 779 identités à compter une seule fois. Avec les trois éditions de publication gouvernementale alignées dans une transaction annulée, les 19 preuves de nomination concordent avant et après le changement de plan. Le retrait d’une affectation DILA en masque deux. Un article retiré par le fournisseur JORF et une observation d’une année de stock retirée disparaissent chacun avec les deux versions de la vue.

L’API de prévisualisation renvoie 63 960 organisations, 85 281 personnes, 154 717 fonctions et 7 907 liens hiérarchiques. La première lecture des chiffres renvoie HTTP 200 en 9,40 s, puis la réponse Redis en 5 ms. Pour `/api/canonical/quality`, les lectures correspondantes prennent 8,34 s et 2 ms. Le cache ASP.NET Core associe les réponses au snapshot PostgreSQL courant. Les mesures HTTP portent sur des appels isolés. Le rejeu SQL avec un retrait fournisseur JORF prend 10,86 s et masque une personne. La commande SQL dispose de 15 s et le chargement de ces chiffres de 17 s, pendant que l’accueil affiche les accès aux données.

Chrome affiche les cinq indicateurs sur l’accueil local. Après un changement de snapshot témoin sans modification des données, l’API recalcule les mêmes chiffres en 8,78 s et la requête suivante reçoit la réponse Redis en 3 ms.

Les quatre erreurs HTTP 500 relevées dans le journal du frontend correspondent aux annulations de l’ancienne requête du premier niveau de l’annuaire dans PostgreSQL. Cette requête répétait les contrôles de visibilité par entrée et dépassait le délai de deux secondes. Le correctif `c902ebf` regroupe ces contrôles sur l’édition DILA active. La prévisualisation utilise le corpus `demotrack_full_qualification` et le cache ASP.NET Core dans Redis. Elle affiche cinq organisations de premier niveau, 24 entrées dans chacune des deux premières pages de la liste complète et 24 personnes dans chacune des deux premières pages, en HTTP 200. Une lecture du premier niveau a pris 342 ms à froid puis 2 ms depuis Redis. Le journal de l’API confirme le service depuis le cache.

Le 13 décembre, les checkpoints de restauration d’une autre base sur la même instance PostgreSQL ont coïncidé avec l’expiration de la deuxième page des personnes. Le frontend de développement a ensuite cessé de répondre après un `EPIPE` dans sa sortie de journal. Après suppression de la copie temporaire et relance du frontend sous systemd avec journalisation, les cinq entrées de premier niveau et les deux premières pages des organisations et des personnes s’affichent à nouveau. Les deuxièmes pages contiennent chacune 24 fiches distinctes de celles de la première page et répondent en 335 et 372 ms. Le journal confirme le service du premier niveau depuis Redis, mesuré entre 1 et 2 ms. Une base de benchmark sur une autre instance PostgreSQL évite de partager les checkpoints avec la prévisualisation.

### Biographies du ministère de la Transition écologique

L’essai rejoue le connecteur sur les octets HTML des sept notices de l’index officiel. Les sept empreintes diffèrent de celles des éditions stockées dans la copie intégrale. Le corpus comprend 66 éléments professionnels. Deux éléments ont été écartés avant l’appel, dont un qui contient aussi des mandats parlementaires à qualifier. Les 64 autres éléments ont été transmis avec leur numéro, l’URL source et la date éditoriale. Les mentions légales autorisent la transmission de ces contenus sous licence ouverte Etalab 2.0, sous réserve des droits de tiers. [Index des notices](https://www.ecologie.gouv.fr/ministres) · [Mentions légales](https://www.ecologie.gouv.fr/mentions-legales)

Le relevé établi avant les réponses compte 57 fonctions. Le connecteur actuel produit 31 lignes et Sol avec raisonnement élevé en produit 56. Les 56 extraits sont présents à l’identique dans l’élément annoncé. La revue indépendante retrouve les 31 lignes historiques au sens métier, au même élément et aux mêmes dates, et compte 50 correspondances individuelles parmi les 57 fonctions de référence. Elle relève notamment l’omission d’une réélection et d’une fonction ministérielle explicitement rattachée. Les sept réponses ont été conservées dans le journal PostgreSQL de qualification pour 0,143162 USD imputés au budget commun.

La comparaison avec les 31 preuves de fonction publiques de la dernière édition stockée retrouve 19 fois le titre, le libellé d’organisme, les dates et le numéro d’élément, après normalisation de la casse et des apostrophes. Entre autres, la réponse reformule deux fonctions médiatiques au lieu de reprendre le libellé utilisé pour leurs clés. Le gain de couverture et les citations exactes justifient de poursuivre l’essai sur la conservation des identifiants. Le connecteur reste le producteur actif jusqu’à la vérification des preuves, des rapprochements et des retraits sur une édition admise.

Le deuxième essai envoie les références ordinales des 31 fonctions publiques avec leurs libellés, périodes et numéros d’élément. Sol indique pour chacune si le passage de la nouvelle édition l’établit encore. Les sept réponses coûtent 0,137904 USD dans le journal commun. Elles citent de nouveau les 31 fonctions et proposent 25 fonctions supplémentaires, dont une réélection et un rattachement ministériel omis au premier essai. Tous les extraits correspondent aux éléments indiqués. Avec le passage de deux fonctions historiques volontairement absent de l’entrée, Sol laisse les deux références sans preuve et les classe comme non établies. Cet appel coûte 0,023766 USD.

Une copie isolée du corpus intégral reçoit les sept notices en une seule admission via `SnapshotStore`. La projection passe de 31 à 56 arêtes publiques. Les 31 arêtes de référence conservent leurs identifiants, extrémités, titres, périodes, URL et localisateurs. Le retrait d’une fonction par sa clé historique retire une arête. Le retrait d’une autre notice par son URL en retire sept. Le rejeu et la reconstruction laissent les 48 autres visibles. La comparaison porte sur les arêtes de fonction projetées par cette collection. La copie ne fournit pas de preuve intersource supplémentaire liée aux entités examinées pour vérifier un rapprochement juridique indépendant.

Le connecteur expose la capture des notices avec leur empreinte HTML, leur date éditoriale et les éléments professionnels numérotés. Un rejeu qui combine cette capture, les fonctions historiques chargées depuis PostgreSQL et les réponses enregistrées retrouve les mêmes 48 clés publiques, avec les deux retraits toujours appliqués. Il reprend le titre de section tel qu’il est publié, y compris une graphie différente qui affectait cinq nouveaux localisateurs dans le premier rejeu. Le transport vers OpenAI et le montage de cette photographie ont été exécutés en qualification.

La collecte peut mettre les notices autorisées en file avec `Canonical:EcologieReading:Authorizations`. Chaque entrée associe l’empreinte `ApprovedSha256`, la référence `TransferAuthorization` et les numéros `Items` à transférer. PostgreSQL conserve ces éléments avec leur numérotation d’origine, les tentatives par notice et la liste des réponses attendues pour la collection. La file s’appuie sur le budget commun. Une collecte plus récente peut rendre une réponse en attente inéligible, même lorsque la nouvelle capture ne peut pas être envoyée. L’admission vérifie la révision et la destination du transfert. Elle conserve les preuves publiques existantes et publie la collection dans une seule transaction. Un retour implicite au parseur ne remplace pas une collection admise par Responses.

Les appels synchrones portant sur l’ensemble des sept notices ont expiré après 75 secondes, au niveau de raisonnement élevé comme intermédiaire. Les deux tentatives restent d’issue inconnue, avec une réservation totale de 0,34755 USD et sans nouvel envoi planifié. [Paramètres de raisonnement de l’API Responses](https://developers.openai.com/api/docs/guides/reasoning?api-mode=responses&site_locale=en)

L’essai réel par notice a obtenu sept réponses en 10,35 à 30,81 secondes par appel pour 0,142410 USD. Les 31 arêtes de départ restent visibles pendant les six premières réponses. La dernière déclenche la projection de 56 fonctions. Les 31 arêtes historiques conservent leurs clés, titres, périodes, localisateurs et documents de preuve. La recollecte à l’identique réutilise l’édition admise. La réélection signalée dans une notice demeure absente de ce résultat et deux entrées en institution y sont interprétées comme des fonctions de membre. Ce palier qualifie la collection autorisée et son admission.

Au rejeu hors réseau, un budget épuisé laisse une notice en file sans appel. La remise à disposition du budget permet de traiter les sept réponses et de publier la collection. Un changement de destination bloque l’envoi avant l’appel. La recollecte à l’identique conserve les sept générations admises. Après la mise en file d’une nouvelle sélection, le retour à l’édition publiée rend les nouvelles demandes inéligibles. Un nouvel import par le parseur laisse la collection enrichie en place. Le retrait d’une fonction puis d’une autre notice retire leurs arêtes et efface seulement les deux corps fournisseur concernés. La reconstruction conserve les retraits. Le contrôle avec réutilisation d’une tentative retrouve aussi le retrait depuis son rattachement admis et efface les captures qui partageaient le même corps.

Le rejeu suivant reprend les sept notices archivées et simule un HTTP 410 sur l’une de leurs URL officielles. La capture associe cette réponse à son URL. Le worker publie ensemble les six notices restées en ligne après réception de leurs six réponses. Les 23 fonctions historiques de ces notices conservent leurs identifiants, extrémités, titres, périodes et localisateurs. Les huit fonctions de la notice retirée quittent la projection, qui compte 43 fonctions après la bascule. Après le retrait manuel d’une fonction et d’une autre notice, la reconstruction retrouve 35 fonctions et seuls les deux corps associés à ces retraits sont effacés.

Le retrait d’une fonction pendant l’absence de sa notice bloque le transfert de cette notice à son retour, y compris quand la révision active ne contient plus la clé de la fonction. Un scénario distinct confirme que la dernière notice en ligne peut rester publiée avec l’identité attestée lorsque le 410 retire toutes les fonctions de la collection.

La collecte manuelle et la collecte planifiée utilisent désormais la capture documentaire et la file Responses. Le lecteur sémantique historique a été supprimé. Tant que les passages de l’édition courante attendent leur autorisation de transfert, la dernière édition reste publiée. Le worker traite les demandes acquises même lorsque la collecte planifiée est désactivée. Dans le rejeu hors réseau, un changement de projet pendant la réservation du budget fait annuler la tentative avant l’envoi et restitue la réserve.

Sur une copie intégrale du corpus, les sept réponses archivées publient 56 fonctions et conservent les 31 clés historiques avec leurs preuves, ainsi que les cinq rapprochements Assemblée–DILA de l’annexe 16. Un HTTP 404 laisse l’édition en place. Six HTTP 410 avec une ancienne notice absente de l’index laissent également l’édition en place, faute de preuve pour cette notice. Sept HTTP 410 concordants publient une édition vide par le chemin d’acceptation, sans clé ni appel OpenAI. La transaction invalide les sept demandes en attente. Un bail invalide annule la publication et l’invalidation. Un relevé identique réutilise le lot, la reconstruction laisse la collection vide et un retrait manuel par clé historique bloque toujours le transfert au retour de la notice. Les cinq rapprochements témoins et leurs preuves restent identiques après ces opérations.

Sur la base de prévisualisation, la révision 9 publie 56 fonctions, dont 25 nouvelles. Les six premières réponses laissent les 31 fonctions historiques visibles. La septième déclenche l’admission, puis la projection émet son reçu. Les 31 clés, identifiants, titres, dates et localisateurs concordent. Les empreintes des preuves correspondent aux HTML de la nouvelle édition. Le contrôle des requêtes repose sur les corps reconstruits à partir des entrées conservées et des paramètres des réponses archivées. La vérification octet par octet des corps envoyés lors de l’essai d’origine reste ouverte.

La fiche de Catherine Chabaud répond en HTTP 200. La deuxième lecture d’une de ses preuves est servie depuis Redis. L’élection à l’Académie de marine en 2024 est confirmée par décret. La fiche de l’Académie atteste aussi l’appartenance à l’Institut français de la mer. [Décret du 11 juillet 2024](https://www.legifrance.gouv.fr/jorf/id/JORFTEXT000049950792) · [Fiche de l’Académie de marine](https://www.academiedemarine.fr/academicians/chabau-catherine/)

Après chaque publication sur la prévisualisation, les 17 rapprochements de l’Assemblée, les 182 faits datés et les 789 entrées du registre public des liens concordent avant et après. Sur une copie séparée, le retrait par clé historique masque une seule fonction Écologie. La reconstruction conserve ce retrait et les 55 autres fonctions. La suppression d’une nomination Bercy par son permalien conserve les huit autres preuves après rejeu.

Le journal de prévisualisation enregistre 0,105884 USD pour les réponses Bercy rejouées et 0,142410 USD pour Écologie. Le journal des appels réels du jour reste à 121 tentatives et 2,489374 USD réglés, avec zéro réservation sur le budget de 10 USD.

### Professions du Sénat

L’archive ouverte de référence d’empreinte `ddff019d0a606884dc8664660d3e0970f1c98caae2c4892b53538c5f3a37fdbe` contient 2 015 fiches dans `export_sens.sql`. La colonne `sen.sendespro` renseigne 1 931 libellés de profession et laisse 84 fiches sans libellé. Chaque valeur est portée par la même ligne que le matricule `senmat`. Cette source structurée permet d’utiliser le contrat de profession déclarée déjà employé pour l’Assemblée. [Export du Sénat](https://data.senat.fr/les-senateurs/) · [Licence de l’export](https://data.senat.fr/licence/)

Le connecteur publie chaque profession comme déclaration du titulaire, avec le matricule et le localisateur de la colonne dans la ligne COPY. Les dates, l’employeur et l’organisme sont inconnus. Le lecteur réutilise le contrat canonique de l’Assemblée. L’import complet exige la colonne et accepte ses valeurs vides. Le parcours AGAS lit le même export pour ses mandats et matricules. L’ancien prototype HTML avait déjà été retiré.

La génération `mandates-v3` ajoute 1 931 observations à l’édition de référence. Une lecture séparée de l’archive retrouve les 1 931 libellés, matricules et localisateurs à l’identique. Le stock précédent de 29 091 observations et les huit pièces du rapprochement biographique gardent leurs empreintes. Le seuil de couverture utilise les 26 310 mandats publics. Le même export retrouve le lot déjà admis. La reconstruction à partir de ce lot restitue les mêmes empreintes.

Les 738 références AGAS archivées pointaient toutes vers un premier mapping du même export. La migration 362 contrôle les octets de l’archive et les trois preuves dans la révision active projetée. Les 737 dossiers internes actifs gardent la même empreinte dans le rejeu de v2 vers v3. La vérification à partir de la génération d’origine retrouve également 737 dossiers. Le retrait déjà enregistré conserve son effet. Une empreinte d’export différente suspend la réutilisation des références. Le retrait du document par la clé historique `senat:<sha256>:mandates-v2` masque les professions, le lien biographique et les dossiers AGAS. Une profession dont le libellé est « Mandat de sénateur » reste une déclaration et laisse le rapprochement biographique visible.

La chronologie publique affiche la profession et la seconde lecture provient de Redis. La commande de retrait de la profession rend la réponse mise en cache inaccessible et conserve les autres éléments de la chronologie. Un deuxième retrait, avec la clé historique d’un mandat, révoque le rapprochement biographique. Le rejeu et la reconstruction après ces retraits donnent 1 930 professions, zéro lien biographique et 737 dossiers AGAS actifs.

Lors de la bascule, arrêter les collecteurs utilisant `mandates-v2` avant d’activer `mandates-v3`. Chaque édition a ainsi un seul producteur actif. Le rejeu par l’application sur une instance isolée n’effectue aucun appel OpenAI.

La prévisualisation a reçu la projection de la révision 3 en 63,27 s, avec le reçu `8b3a9e2f-249e-8c87-a2f9-033e45217b7e`. Les 1 931 libellés, matricules et localisateurs concordent avec l’archive. Les 29 091 observations historiques conservent leurs clés et leurs données sources, dont les 26 310 mandats. La nouvelle édition renseigne les deux composantes normalisées du nom pour les 2 015 fiches. Leur concaténation donne le nom complet normalisé déjà enregistré. Les 737 dossiers AGAS, les 549 éléments témoins de rapprochement, les 44 lignes de preuve gouvernementales et les 41 588 décisions JORF gardent leurs empreintes. Le nombre de rapprochements biographiques du Sénat reste à zéro sur cette base. Le rapprochement à huit pièces et ses retraits ont été vérifiés sur la copie isolée décrite ci-dessus. La chronologie du témoin affiche sa profession et la seconde lecture API est servie par Redis. Le rejeu utilise l’archive locale et ne déclenche aucun appel OpenAI.

### Texte libre des déclarations HATVP

L’export XML du 2 décembre 2026 contient 4 606 entrées DI et 1 576 DIA. Son empreinte SHA-256 est `81da8a3bf57bb7ef6df3d368f9bbc124bc579e2287180d991735d1e518b96f15`. L’inventaire local relève, dans les quatre rubriques professionnelles décodées par le connecteur, 67 lignes avec un intitulé sans employeur utilisable, 93 avec un employeur utilisable et un intitulé de plus de 180 caractères, et cinq mandats dont la description dépasse cette longueur. Le connecteur et le mapping actuels rejouent les octets de l’export et produisent 6 180 déclarations et 69 918 observations de fonction. [Export et licence HATVP](https://www.hatvp.fr/open-data/)

L’annotation indépendante précède l’appel. Dix lignes sont retenues parmi les douze annotées, avec les seuls champs professionnels nécessaires et des identifiants d’essai. L’échantillon cible les intitulés longs et les champs employeur manquants. Il comprend 13 fonctions attestées et cinq lignes à laisser vides.

| Critère sur les dix lignes | Lecteur actuel | Sol |
| --- | ---: | ---: |
| Fonctions individuelles exactes avec leur contexte | 0 sur 13 | 13 sur 13 |
| Lignes sans fonction correctement laissées vides | 2 sur 5 | 5 sur 5 |

Le lecteur actuel produit trois fonctions dirigeantes génériques à partir de descriptions d’organismes, remplace un intitulé professionnel par une formule générique et omet deux fonctions dont l’employeur est absent. Il tronque les deux listes de mandats. Le premier mandat de l’une des listes reste lisible dans le titre tronqué. Sol restitue les 13 citations littérales, l’employeur explicite et deux dates de début présentes dans les intitulés. Il garde les affiliations et les mandats distincts d’une relation d’emploi.

L’appel Responses prend 20,66 s et règle 0,018322 USD après une réservation de 0,116625 USD. Le journal commun conserve la réponse brute dans la tentative `3e590dc2-de7b-4d2b-b2a6-d8b74e0b2d64`. Le rejeu sans clé restitue les mêmes octets avec une seule tentative facturée. Le budget parisien compte 4,4490317 USD réglés à l’issue du test et zéro réservation en cours.

Les six observations issues du lecteur actuel existent sur l’édition HATVP de prévisualisation et gardent leurs preuves publiques. Quatre ont une arête projetée. Ce sous-ensemble ne fonde aucun des rapprochements nominatifs, gouvernementaux, de carrière documentée ou de mandat daté contrôlés. Les sorties de Sol restent dans le journal de qualification. Une liste de mandats contient une date de début littérale en juillet 2017, alors que le champ XML porte juillet 2021 pour l’ensemble de la ligne. Le rejeu de bascule doit préserver la portée d’origine des dates et des cases de conservation, les clés historiques et les retraits avant toute publication.

#### Admission des lectures approuvées sur la copie intégrale

Le mapping accepte des lectures approuvées pour une empreinte d’export et des localisateurs XML uniques. Les fonctions tirées d’une même ligne conservent le repère du dépôt et les clés de retrait historiques. Une date ou une case de conservation attachée à toute la ligne reste à cette portée quand elle décrit plusieurs fonctions. Les dates individuelles proviennent des passages qui les établissent. Les sept tests ciblés couvrent notamment les citations multiples, la stabilité au rejeu, les collisions de clés et le refus d’un autre export.

La copie intégrale a rejoué l’export dans le chemin d’acceptation applicatif depuis `declarations.xml:v2`. Les 13 fonctions issues des dix lectures sont enregistrées dans la révision 2 et les deux dates des fonctions issues d’une ligne multi-mandats ont la précision du mois. La projection directe a écrit le reçu `c7d3b46b-a15d-85da-84c6-ae1677296f52`. Le rejeu identique réutilise le lot. La migration 378 reconnaît la version avec empreinte. PostgreSQL refuse le collecteur v4 après l’admission de v5. [Migration 378](../backend/Canonical/Migrations/378_version_hatvp_declaration_readings.sql)

Le premier retrait par la clé d’une nouvelle fonction laisse les cinq autres fonctions du mandat publiques. Le retrait par la clé de la ligne historique masque ensuite les six fonctions qui en proviennent, tandis que les quatre fonctions de l’autre mandat restent publiques. La reconstruction conserve cet état. Les 44 preuves gouvernementales gardent les mêmes observations stables, documents, dates et localisateurs. Les 549 éléments témoins et les 41 588 décisions JORF concordent après reconstruction. Le nombre de tentatives fournisseur reste à 840.

La collecte manuelle et la collecte planifiée utilisent la file Responses pour les lignes explicitement autorisées sous `Canonical:HatvpDeclarationReading:Authorizations`. Chaque autorisation associe l’empreinte de l’export, la référence du transfert et les localisateurs des lignes. `IncludeOrganization` autorise l’envoi du champ organisme. `AllowEmpty` permet de remplacer la lecture historique d’une ligne lorsque les passages retenus n’établissent aucune fonction. À empreinte identique, la nouvelle sélection doit conserver les localisateurs publiés et les champs organisme déjà autorisés. En attente d’une autorisation pour un nouvel export, le collecteur conserve l’édition enrichie active. Les retraits explicites continuent de prendre effet.

La migration 379 applique le retrait à la capture, au corps de la demande et au corps de la réponse. Elle conserve le coût et les observations dont les preuves restent publiques. Les essais PostgreSQL couvrent les clés historiques et les nouvelles clés de fonction ou d’organisme, les retraits par groupe, les tentatives partagées et les réponses qui arrivent après le retrait. Le retrait et l’acceptation utilisent le même verrou source. [Migration 379](../backend/Canonical/Migrations/379_bind_hatvp_declaration_analysis.sql)

Sur une copie intégrale, `import hatvp` met les dix lignes autorisées dans une même demande. Le budget épuisé laisse la demande en file. Après remise à disposition du budget, `enrich hatvp` reprend la demande. Le transport de rejeu mesure zéro envoi pendant l’attente et compare ensuite le corps de la requête aux champs approuvés. La réponse de l’essai précédent, adaptée au format de la capture, admet la révision 2. RabbitMQ transmet l’événement au worker, qui enregistre le reçu `c0cb2a55-5caf-8d22-9539-ab3a26a79169`. La recollecte retrouve la révision admise. Aucun appel réel à OpenAI n’a été effectué pendant ce rejeu.

Les dix lignes produisent 13 fonctions. Le retrait individuel masque une fonction, efface le corps de la réponse et conserve son coût. Le retrait par clé historique masque ensuite les cinq autres fonctions du même mandat. Les quatre fonctions du mandat témoin restent publiques après reconstruction. Les 549 éléments témoins de rapprochement, les 44 preuves gouvernementales comparées sur leurs identifiants documentaires, dates et localisateurs, et les 41 588 décisions JORF concordent encore.

#### Bascule de la prévisualisation

L’export actif en prévisualisation correspond aux octets qualifiés. Une archive de la base a été vérifiée avant le rejeu hors réseau. Le transport local renvoie la réponse archivée et la commande d’enrichissement admet la révision 2. RabbitMQ transmet l’événement au worker, qui enregistre le reçu `9265c3c7-0e59-8eb6-b341-c2e50b80f1ce`. Les 13 fonctions sont publiques et dix d’entre elles ont une arête de graphe. Deux fiches affichent les fonctions ajoutées et l’API rattache leurs preuves à la version et au localisateur XML exacts. Sur l’une des preuves, la première lecture a pris 80 ms et la seconde 3 ms, avec un accès Redis supplémentaire.

Les 549 éléments témoins, les 44 preuves gouvernementales normalisées sur leurs références documentaires et les 41 588 décisions JORF concordent avant et après. Les empreintes des retraits individuels et par groupe concordent aussi. Les scénarios de retrait et de reconstruction ont été exécutés sur la copie séparée.

L’ancien adaptateur HATVP de la collecte générique a été supprimé. La commande et le planning quotidien passent par le même collecteur documentaire. Sur la prévisualisation, la recollecte de l’export identique conserve la révision 2 et le même nombre de tentatives. Le mapping structuré reste utilisé pour les champs et les lignes hors des lectures approuvées.
