# Qualification Demotrack V2

## Lot 1 — Avis HATVP 2024-A-184

La référence est la PR #84 au commit `8dcd189`. L’avis du 16 mai 2024 comporte quatre pages de texte. Le catalogue courant le classe en « Reconversion professionnelle (agent) ». L’empreinte du PDF collecté est `bc94f1c00ffbfe9abc6ba9db04b7e2e31ab0f52b4bb7c0adf46fe7cbc9b6ebf2`. Le premier paragraphe de la page 1 fournit les deux constats attendus pour le titulaire Maxime Cermack. Le titre de l’avis donne son identité dans la plage UTF-8 `[37, 103)` du texte de la page 1. [Avis officiel HATVP, droits de reproduction réservés et strictement limités](https://www.hatvp.fr/wordpress/wp-content/uploads/2024/07/2024-A-184-Maxime-Cermack.pdf#page=1) · [Mentions légales](https://www.hatvp.fr/mentions-legales/)

| Assertion attendue | Repère | Période et visibilité en qualification |
| --- | --- | --- |
| Fonction exercée de conseiller parlementaire dans le cabinet d’Aurore Bergé, alors ministre des solidarités et des familles | Page 1 § 1, proposition qui commence par « qui occupait » | Du 28 juillet 2023 au 9 janvier 2024, précision jour. Fonction terminée, preuve publique. |
| Projet de rejoindre Télévision Française 1 en qualité de responsable des affaires publiques | Page 1 § 1, phrase qui commence par « L’intéressé souhaite » | Date inconnue. Projet et preuves de projet à diffusion restreinte. |

Le contrôle local des quatre pages a relevé des mentions professionnelles publiques, la saisine, l’analyse déontologique et les réserves. Cette pièce est destinée à la qualification non commerciale. Les conditions HATVP imposent de garder l’intégrité des passages, la source et la mention de droits. La sélection du projet API et la vérification de ses contrôles de rétention précèdent l’envoi à Responses. [Contrôles des données OpenAI](https://developers.openai.com/api/docs/guides/your-data)

### Paramètres de la tranche

Activer le traitement sur une base isolée dont le nom commence par `demotrack_qualification`. Le groupe de paramètres `Canonical__MobilityReadingPilot__` reçoit `Database`, `RequestKey`, `ApprovedSha256`, `TransferAuthorization` et `HolderName` pour le titulaire annoté. Les plages publiques du manifeste sont `Page=1, StartUtf8Offset=37, EndUtf8Offset=103` pour l’identité et `Page=1, StartUtf8Offset=747, EndUtf8Offset=951` pour la fonction exercée. Les bornes se configurent sous `PublicPassages` avec les indices `0` et `1`. Le projet a son propre passage `[953, 1092)` et reste hors des plages publiques. La clé de demande du catalogue courant est `ethics:2024-A-184:f24a905ab0f954e1ad8efd4a5d6fa23e86b3763d8d424f1f56e9db4a98ba05af`. Associer `TransferAuthorization` à la référence de l’autorisation effective et à son périmètre. Une empreinte différente remet le transfert en attente. L’accès se configure avec `OPENAI_API_KEY` dans l’environnement du worker. Renseigner `ProjectId` avec le projet approuvé. `Region=Europe` sélectionne le domaine européen et le tarif régional. `Region=Global` sélectionne le domaine mondial. Vérifier la concordance avec le projet avant le transfert.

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

L’appel réel à Responses et son relevé d’usage restent à établir. Le corpus comparatif, la réconciliation intersources, les critères de bascule et la qualification en charge restent ouverts.

### Taille du chemin pendant la comparaison

Le relevé au commit `86bd79b` inclut les déplacements de l’hôte et le chemin complet du pilote. Par rapport à `8dcd189`, le diff backend compte 1 693 lignes C# ajoutées et 396 supprimées, soit un solde de +1 297. La migration ajoute 66 lignes SQL, trois tables, cinq index de contrainte ou d’unicité et deux colonnes dans la file existante. Les tests ajoutent 353 lignes. Le pilote réutilise le contrat `IEnrichmentProvider`, les baux, l’outbox et le reçu. Il comporte une consigne versionnée et un schéma strict dérivé des types. Les six fichiers du lecteur HATVP et de son mapping de référence comptaient 1 833 lignes C# à la base. Ils coexistent avec le pilote pour la comparaison. Le solde après retrait se mesure à la bascule qualifiée.

## Lot 3 — Préparation des candidats sur corpus complet

Le journal et la trace d’origine attestent une expiration dans la résolution nominale lors du rejeu du stock JORF. Une copie isolée sur couche d’écriture en mémoire a confirmé une révision 9 publiée et la présence des lots 9 et 10. Les files de réexamen observées dans cet état étaient vides. Les 7 457 réexamens du journal historique demandent donc une reproduction spécifique.

L’essai `EXPLAIN (ANALYZE, BUFFERS)` sur la branche de recherche par citation avec 64 identités a atteint la limite mémoire de 2 Gio du conteneur avant de produire un plan. Les écritures dans la couche de copie empêchent d’attribuer cette consommation au nœud SQL. Le coût dominant et la correction PostgreSQL restent à établir.

Une seconde copie a confirmé les 1 887 836 observations, les 813 lots et un reçu pour JORF 9. JORF 10 est présent sans reçu. Sur cette copie, arrêtée à la migration 264, l’union des candidats de citation et de date retrouve 7 457 identités. La file introduite par la migration 278 n’y existe pas.

Après actualisation des statistiques, la préparation sur quatre identités ayant une référence JORF a pris 5,54 s. Le plan faisait passer 40 413 décisions par identité avant de résoudre la citation et examinait environ 155 000 positions avant de restreindre le périmètre. La variante applique les clés de citation et de position avant les vérifications de visibilité. Elle a pris 76,8 ms. `EXCEPT ALL` dans les deux sens donne trois lignes de citation de chaque côté et zéro différence. Les lectures partagées ont baissé de 66 415 à 165 blocs et la variante a évité les 16 743 blocs temporaires du plan initial. Sur quatre autres identités, la branche datée de référence a produit sept candidats en 2,53 s.

La migration 308 applique cette correction à la fonction active. Les 306 scripts de migration ont été appliqués sur une base PostgreSQL 18.7 vide. Sur la copie du corpus, l’appel complet de la fonction sur les quatre identités de l’échantillon citation est passé de 15,24 s à 0,64 s. Les comparaisons `EXCEPT ALL` dans les deux sens n’ont relevé aucune différence sur les groupes citation, date et cessation. Avec un budget de 1, les quatre débordements et les cinq observations bloquées sont identiques. Dans ce dernier essai les deux appels partagent la transaction, qui conserve les premières inscriptions. Le retrait d’un article JORF et le retrait d’une observation ont écarté les mêmes décisions avant et après.

La projection complète du stock, son reçu et le traitement des 7 457 réexamens restent à qualifier. Les requêtes et les plans sont conservés dans `nominal-sample-plans.tar.gz`. Les comparaisons de la fonction et des retraits sont conservées dans `nominal-308-verification.tar.gz`. [Migration 308](../backend/Canonical/Migrations/308_bound_nominal_candidate_visibility_lookups.sql)
