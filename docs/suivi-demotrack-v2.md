# Suivi de Demotrack V2

**Parité ouverte.** Demotrack doit permettre aux citoyens et aux journalistes de découvrir des relations documentées, d’en comprendre la portée et de retrouver leurs preuves. La [matrice](parite-fonctionnelle.md) fixe le périmètre et les [qualifications](qualification-demotrack-v2.md) conservent les essais par révision. Actualiser ici les travaux ponctuels et les résultats des parcours après vérification sur `main`.

## Invariants permanents

Connecteurs → extraction → normalisation → observations canoniques typées → réconciliation → connaissances et preuves → API et interface.

- Un adaptateur assure l’acquisition, le décodage, les repères et la conversion typée. Pour un type déjà couvert, l’adaptateur, son mapping et sa configuration suffisent. Chaque apport recherche les connaissances compatibles. Une stratégie cible le type et la question métier. Aucun branchement par couple de producteurs ni découverte prédéfinie.
- Une **identité** peut avoir plusieurs **épisodes**, dont deux exercices disjoints de la même fonction. Une **observation** décrit ce qu’atteste une édition. Une **preuve** la relie à une pièce versionnée avec autorité, provenance, citations, repères et droits. Une **correction** explicite relie une cible attestée à son remplacement ou à sa révocation. Le seul numéro d’un passage ne désigne pas un exercice entre éditions.
- À chaque édition, rechercher les épisodes historiques compatibles par type. Pour le texte libre, Luna distingue répétition, nouvel exercice, rectification et contradiction sur pièces autorisées avec citations. Appliquer automatiquement une rectification après vérification indépendante de la cible, des dates, des appuis et des droits. Conserver les deux versions, les preuves et la décision révisable. Une omission, un repère réutilisé ou une date modifiée ne suffisent pas. L’incertitude reste circonscrite aux faits dépendants. Les clés de correction manuelles sont réservées aux exceptions.
- Établir la concurrence entre titulaires après regroupement des seules identités déjà liées par des preuves indépendantes du jugement en cours. Conserver chaque appui admissible. En présence de plusieurs générations de preuves, vérifier la concurrence à partir des pièces indépendantes puis appliquer la décision finale d’affichage. Distinguer une nouvelle pièce, un homonyme et un nouvel exercice. Un nom seul ne suffit jamais à fusionner.
- Préserver les données structurées et les identifiants fiables. Pour le texte libre, confier à GPT-6 Luna l’extraction citée, la normalisation séparée, la vérification sémantique indépendante et les équivalences nécessaires. Contrôler citations, contexte, versions et droits par fait. Persister et réutiliser les résultats compatibles sous le budget partagé. Mesurer précision, rappel et abstentions sur pièces indépendantes.
- À connaissances et droits identiques, retrouver les mêmes faits, décisions et preuves après livraison immédiate, tardive, inversée, répétée ou reconstruction. L’historique suit les éditions acceptées. Conserver les valeurs brutes, les périodes et leurs précisions. Une omission ne date aucune fin. Réexaminer seulement les dépendances touchées, même entre producteurs et lors de la première preuve. Propager restrictions et retraits jusqu’au cache et aux exports sans résurrection.
- Préserver transactions, outbox, reçus, reprise idempotente et isolation des pannes. Vérifier la progression des autres sources. Instrumenter avec OpenTelemetry et des journaux structurés. Maintenir les hôtes et endpoints légers, les décisions métier en C#, les requêtes SQL localisées et les responsabilités faciles à retrouver. Une seule voie publie une conclusion.

### Contrôle des changements

Pour chaque anomalie, reproduire le cas, identifier la règle commune et rechercher les autres chemins exposés, SQL compris. Partager la politique et les scénarios de régression quand les besoins coïncident. Vérifier les deux ordres, l’appui concurrent, la correction ciblée, le retrait d’un appui puis du dernier et les preuves restituées. Distinguer les cas acceptés, écartés et ambigus.

Avant chaque PR, vérifier l’apport à la parité, les frontières du pipeline, la réutilisation, la reconstruction et la maintenabilité. Relire synthèse du bot, avis, conversation et fils de toutes les révisions après changement et avant fusion. Pendant le travail, contrôler les PR intégrées à la reprise, au moins une fois par heure et avant clôture. Rattacher chaque conclusion au signalement. Vérifier l’intégration avant la livraison suivante.

## Roadmap

| Étapes | Résultat requis |
|---|---|
| 00 à 18.07 | Conserver les preuves acquises, leurs périmètres et les critères de remplacement. Une expérience refusée laisse entière l’obligation fonctionnelle. |
| 18.08-01 à 66 | Rétablir l’union N, P et V avec les garanties de M. Livrer de la collecte à l’action utilisateur et à la pièce. Traiter les régressions et prérequis, puis les écarts de parité. Reporter les améliorations facultatives isolées. |
| 18.09 | Vérifier les 382 contrôles sur le code intégré avec PostgreSQL seul. Inclure les variantes de toutes les références, les outils privés et les parcours indirects. Vérifier base neuve, stock protégé, restauration et restrictions. Aucune suppression fonctionnelle sans accord explicite. |
| 19 | Après parité, retrait effectif des dépendances Neo4j et requalification des chemins modifiés, produire le bilan des sept lots à périmètre équivalent et les [six campagnes de charge](qualification-demotrack-v2.md#19--qualification-finale-du-lot-7-et-bilan-des-sept-lots). Vérifier le code après fusion du rapport. |

## Travaux ponctuels

**Reprise du 20 décembre 2026.** Poursuivre les employeurs, leurs publications et la recherche d’affiliations, avec vérification distincte du site, de l’éditeur et des preuves de fonction. La [demande de #255](https://github.com/armeldemarsac92/demotrack/pull/255#issuecomment-7885551142) est qualifiée sur trois notices fictives avec réponses Luna réelles. La mesure sur corpus indépendant reste ouverte.

| Parcours | Preuve disponible et limite |
|---|---|
| 18.08-26 et 27, commune et entreprise | Sur archive, deux mandats mènent aux mêmes 20 marchés DECP et un mandat à deux avis BODACC avec justificatif du registre. Vérifier la collecte actuelle et les lectures à froid en charge. |
| 18.08-28, registre des entreprises | L’essai réel positif INPI Connect sous licence acceptée reste requis pour 19. La qualification locale permet de poursuivre les lots. |
| 18.08-33, nominations et dates | Le [retrait de #240](https://github.com/armeldemarsac92/demotrack/pull/240#issuecomment-7875480448) est corrigé par #241. Sur V, 529 nominations avec constat historique d’absence de date d’effet explicite. La double lecture nouvelle est vérifiée en simulation. Mesurer sa qualité indépendante. |
| 18.08-33-03-03, identité et mandats | V, 19 liens réadmis sur huit titulaires et onze dossiers. Le retrait d’une fiche ramène le total à seize. La nomination, l’affectation, le mandat et le dépôt restent consultables. Découverte nouvelle sur données réelles encore à établir. |
| 18.08-33-03-03, nominations successives | [Revue de #262](https://github.com/armeldemarsac92/demotrack/pull/262#issuecomment-7888973024). Deux dossiers pour trois identités, deux liens et huit pièces en simulation. Un retrait conserve l’autre dossier. Sur V, une concurrence inscrite dans l’index ne fait plus récursivement appel à sa propre décision. |
| Lecture des preuves d’identité | Sur V, cinq réponses HTTP 200 sur neuf avant correction, neuf sur neuf après. Les retraits contrôlés d’une preuve d’emploi et d’un titulaire conservent leurs effets. Les campagnes globales restent à réaliser. |
| 18.08-34 et 35, déports | 106 mesures collectées, chacune avec deux preuves, 95 dates d’effet. Sur V, 108 mesures dont 64 paires. Établir les périmètres et transferts des nouveaux textes. |
| 18.08-36 et 37, avis et mobilité | 855 références réelles dont les 842 de V. Sur V, une citation retrouve ses deux pièces et les dix preuves du parcours de cabinet. Les 827 demandes éligibles recensées n’ont donné lieu à aucun envoi lors de cet essai. Reste à qualifier les admissions nouvelles. |
| 18.08-38 à 40, mandats | Collecte neuve et V, 182 rapprochements datés sur 199 couples rapprochables, 17 décalages maintenus distincts. Comité, 146 fonctions dont 79 terminées. Corrections, omissions et retards de livraison contrôlés sur scénarios PostgreSQL. |
| 18.08-41 à 43, notices | Cinq notices, treize fonctions, une identité avec trois mandats du Sénat et huit références. Sur V, 56 fonctions Écologie et neuf Bercy. Les 116 communiqués Bercy collectés restent en attente de périmètre de transfert vérifié. Compléter S52 à S55. |
| 18.08-41 à 43, historique des fonctions | Deux exercices distincts au même repère, correction et retrait sélectifs vérifiés sur scénarios PostgreSQL. Vérifier ce cas sur pièces réelles si disponible. |
| 18.08-41 à 43, preuves de mandat | Un titulaire peut conserver plusieurs synthèses et plusieurs producteurs vérifiés. Deux ordres et retraits sur PostgreSQL. Huit références accessibles sur le rapprochement réel du Sénat. Multiplicité contrôlée sur scénarios. |
| 18.08-41 à 43, abstentions | Une correction en attente laisse passer les fonctions indépendantes des deux notices. Rejeu hors ligne et retraits vérifiés sur scénarios. |
| 18.08-41 à 43, Luna et notices | Sept notices réelles et 21 réponses. La reprise passe d’une fonction à 21 sur quatre profils, sans nouvelle dépense. Les 21 pièces et 21 arêtes sont lisibles. Vérifier la nouvelle question et mesurer la qualité sur corpus indépendant. |
| 18.08-41 à 43, rectification autonome | Luna sur trois notices fictives, 12 réponses, 2010–2013 et 2020–2022 avec leurs pièces. Rejeu sans paiement. Deux ordres, deux titulaires, 21 exercices historiques, perte de droits et reprise, SIREN et retraits vérifiés sur scénarios. Rechercher un rectificatif dans un corpus réel indépendant. |
| 18.08-41 à 43, rôles réciproques | Une direction, deux appuis malgré l’inversion des rôles et abstention face à un tiers sur scénarios. Reprise des décisions antérieures. Les huit références du rapprochement réel du Sénat restent accessibles. |
| 18.08-41 à 43, couverture des rectifications | Sur 21 exercices simulés, une comparaison interrompue ou interdite suspend le remplacement. Après reprise, abstention entre deux cibles ou correction de la seule cible étayée. Retrait et reconstruction vérifiés. |
| 18.08-44 à 47, auditions | Collecte partielle, 27 rapports de l’Assemblée et 30 du Sénat. Sur copie de V, 17 rapprochements DILA et Assemblée, 61 pièces. Reconstruction d’une fonction et de ses participants. Le retrait d’une ligne laisse 16 liens, celui du rapport en laisse 12. Scission, formats alternatifs et reprise des recherches sur scénarios. |
| 18.08-23 et 44 à 47, lectures de carrière | Quinze liens avec les pièces du Sénat en qualification, treize hors de ce périmètre. Sur la copie de qualification, 46 lectures d’identité et 79 pièces après le regroupement des contrôles. Le débit reste à vérifier en 19. |
| 18.08-44 à 47, listes collectives | Sur copie, les trois réponses conservées d’une annexe réelle de l’Assemblée donnent cinq fonctions vérifiées et une abstention. Cinq fiches et leurs pièces ouvertes aux deux largeurs. Quatre fonctions après retrait individuel, aucune après retrait du rapport. |
| 18.08-48 à 66, 18.09 et 19 | Employeurs, pièces privées, identités, carrières, recherche, exports, graphe, exploitation, bascule et charge. Les mandats, votes, amendements, collaborations, intérêts, marchés et activités de lobbying restent dans le bilan global. |

Distinguer contrôles simulés, archives réelles restaurées, accès au fournisseur, code intégré, déploiement et exploitation. Mesurer les parcours utilisables et les croisements de producteurs distincts. Deux flux du même producteur ne démontrent pas ce dernier point.

## Historique des consignes

Le [suivi figé à la fusion de #253](https://github.com/armeldemarsac92/demotrack/blob/ca26bd6c1d67228ade835ce9c168ab475f00c1ff/docs/suivi-demotrack-v2.md) conserve les consignes et les liens de revue de #235, #239, #242, #243, #245, #247, #248, #250 et #251. Le journal conserve les reproductions, les corrections et leurs limites. Les anciennes indications de reprise situent la révision testée. Les critères de qualification et les cas de non-régression restent applicables.
