# Suivi de Demotrack V2

La [matrice de parité](parite-fonctionnelle.md) couvre l’union des références N, P et V. Les résultats détaillés sont dans le [journal de qualification](qualification-demotrack-v2.md). Une capacité reste ouverte tant que le parcours, ses preuves et les restrictions correspondantes ne sont pas vérifiés sur le code intégré. Aucune suppression fonctionnelle n’est décidée.

## Reprise du 20 décembre 2026

La base de reprise est [la fusion de #240](https://github.com/armeldemarsac92/demotrack/commit/542da95af01d507018040f5d45daa01bf93d479b). Les deux flux gouvernementaux qualifiés sur cette révision proviennent de la DILA. Les contrôles de producteurs fictifs démontrent la possibilité de les brancher au moteur. Une preuve de croisement réel demande deux producteurs distincts et les justificatifs de chaque côté.

| Parcours | Résultat et limite |
|---|---|
| 18.08-26 et 27, commune et entreprise | Sur la copie de qualification du 16 décembre, deux mandats municipaux mènent à la même unité légale. Les deux accès renvoient les mêmes 20 marchés DECP et la même preuve du registre. Un mandat déclaré est relié à deux avis BODACC et à l’unité légale. Ce sont des données restaurées. La collecte actuelle reste à vérifier. |
| 18.08-33, nominations | Le [retrait signalé après #240](https://github.com/armeldemarsac92/demotrack/pull/240#issuecomment-7875480448) est corrigé sur [main après #241](https://github.com/armeldemarsac92/demotrack/commit/cc2e755ef55c4a7d9d12fdc31fc9dd4f5c09a955). Les deux ordres et le rejeu sont vérifiés sur réponses simulées. |
| 18.08-33-03-02, dates | Sur copie de V, 529 nominations disposent d’une attestation historique d’absence de prise d’effet explicite. Depuis [#242](https://github.com/armeldemarsac92/demotrack/pull/242), le registre historique et l’édition sont consultables sur la fiche. Les deux lectures des nouvelles attestations ont été vérifiées sur réponses simulées. Mesurer séparément la qualité sur corpus indépendant, le titre et les deux dates manquants à froid. |
| 18.08-33-03-03, identité et mandats | Reprendre les 19 liens gouvernementaux de huit identités historiques qui manquent à la projection publique commune. Contrôler chaque appui, la signature, les ambiguïtés et les retraits. Poursuivre les déports, les avis de mobilité, les collectivités et les notices. |
| 18.08-34 et 35, déports | 106 mesures réelles, chacune avec deux preuves, 95 dates d’effet. Les deux contrats et la navigation vers les pièces sont vérifiés. V conserve 64 périmètres et transferts sur 108 mesures. Sur les nouveaux textes, il reste à établir le périmètre et le transfert par lectures autorisées. |
| 18.08-34 et 35, revue horaire de #243 | Persistance mixte et décisions de rapprochement vérifiées. Deux ordres avec un troisième registre simulé. [La fusion de #244](https://github.com/armeldemarsac92/demotrack/commit/f72f99de14c51ad2e0f205ad2cf42827b1b2880d) conserve les 106 mesures à deux preuves de la collecte et les 108 mesures de V dont 64 paires. |
| 18.08-36, catalogue des avis | 855 références réelles dont les 842 références de V à l’identique. Deux contrats de pagination, lien officiel et fiche de l’édition contrôlés dans Chrome. |
| 18.08-37, mobilité | 827 demandes éligibles, aucune soumission externe. Les autorisations, les nominations, le retrait sélectif et le rejeu de citations sont testés sur pièces contrôlées. Restent le corpus indépendant, les croisements réels et leur restitution sur la copie mise à niveau. |
| 18.08-36, pièces partagées | V restaurée, 842 avis et 108 déports sur les deux API. Fiche du catalogue et référence publique ouvertes aux deux largeurs. Retrait du fichier testé en transaction, sans effet sur les déports. |
| 18.08-44 à 66, 18.09 et 19 | Les sources documentaires, la recherche, les exports, la continuité d’exploitation, la bascule intégrale et les six campagnes de charge restent à qualifier. Les parcours existants de lobbying, de votes et d’amendements restent dans le périmètre de la vérification finale. Une lecture de preuve BODACC a dépassé le délai de deux secondes à froid sur la copie. |

## Conditions obligatoires de chaque étape du GOAL

Ces conditions s’appliquent à chaque tranche de parité, y compris les correctifs de revue. Les [directives de reprise sur #242](https://github.com/armeldemarsac92/demotrack/pull/242#issuecomment-7879417241) complètent celles de #235 et #239.

- Isoler transport et particularités du producteur dans ses adaptateurs. Chaque adaptateur rejoint le pipeline commun par un contrat canonique typé et des politiques composables. Le rapprochement porte sur le type d’entité, jamais sur un couple de sources. Quand le type existe déjà, vérifier l’extension par un autre producteur sans modifier le cœur.
- Maintenir un historique cumulatif et révisable. Distinguer dates de validité et précision, instant d’observation, édition, preuves indépendantes et droits de traitement ou de publication. Conserver les appuis du rapprochement, de la contestation et de sa révision. Contrôler le rejeu sous les restrictions courantes.
- Séparer les adaptateurs de transport, l’orchestration, les services métier et les dépôts. Localiser les requêtes SQL. Garder les hôtes et les points d’entrée légers, les responsabilités repérables en C# et la logique de décision testable. Isoler les pannes par tâche et permettre la reprise idempotente.
- Avant chaque PR, revoir l’architecture et le parcours de la collecte à la restitution. Vérifier la capacité ajoutée, sa réutilisation, la traçabilité, la reconstruction, la lisibilité et les retraits. Corriger les écarts avérés au fil de l’eau, sans attendre 18.09. Consigner et différer les améliorations locales non bloquantes.
- Après chaque mise à jour et avant fusion, relire la synthèse automatique, les commentaires de conversation et les fils de code de toutes les révisions. Vérifier les retours du passage horaire, y compris sur les PR déjà intégrées.
- Suivre la [revue de #243](https://github.com/armeldemarsac92/demotrack/pull/243#issuecomment-7880154936). Dans un lot hétérogène, persister tous les détails typés et leurs pièces après l’admission commune. Tester la visibilité, les retraits isolés et la reconstruction. Une seule stratégie par type décide les équivalences et les conflits. La projection et les alias de retrait partagent leurs justificatifs. La pagination lit ces décisions sans relancer le rapprochement.

## Points de contrôle fonctionnels

- L’adaptateur fournit les identifiants, les composants typés et leurs citations. Chaque stratégie de comparaison cible un type d’entité. Toute autorité d’identifiants locale doit être explicite.
- Suivre la [revue de #235](https://github.com/armeldemarsac92/demotrack/pull/235#issuecomment-7828207986) pour les titres, les accords, les tutelles et les attributions. Luna interprète et corrobore indépendamment. Le moteur vérifie les citations, la portée, les identifiants, la chronologie et les droits. Les réponses compatibles restent réutilisables dans leur périmètre autorisé.
- Une omission conserve les appuis licites. Une révocation doit identifier son objet dans son édition. Vérifier la clé et la pièce qui survivent dans les deux ordres d’arrivée et après reconstruction.
- Selon la [priorité de #239](https://github.com/armeldemarsac92/demotrack/pull/239#issuecomment-7835599375), chaque lot indique la capacité récupérée, les croisements réellement observés et les écarts restants. Vérifier les avis, les fils de code et les commentaires de conversation, y compris les retours horaires après fusion.
