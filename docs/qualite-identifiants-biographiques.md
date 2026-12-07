# Qualification des identifiants des expériences biographiques

La notice Ecologie peut présenter plusieurs périodes sous un même intitulé. Demotrack conserve un identifiant par période attestée et reconnaît les références historiques qui désignent cette période. La correspondance tient compte des bornes calendaires permises par la précision source. Une mention sans date perd son pouvoir de rapprochement quand des périodes documentées permettent de distinguer deux mandats.

La qualification a utilisé Neo4j 5.26 sur un environnement isolé. Les notices synthétiques permettent de vérifier les corrections dans le temps. Une partie des données de départ a été importée avec `d994e735` pour vérifier la migration. Les lectures de parcours, les reçus de reconstruction et les retraits ont été contrôlés sur ces données.

| Cas | Résultat observé |
|---|---|
| Ajout puis disparition d’une seconde période | L’expérience restante conserve son identifiant et sa référence. |
| Deux mandats successifs dans la même année | Les deux expériences conservent leurs identifiants distincts. |
| Précision des dates et correction d’une période en cours | Le même mandat conserve son identifiant. Un mandat commencé après une fin attestée obtient un autre identifiant. |
| Observation initiale sans date puis deux périodes disjointes | La mention sans date ne relie pas les deux mandats. |
| Ancien identifiant réutilisé dans deux notices successives | Les références restent rattachées à leurs périodes respectives pendant les imports successifs. |
| Purge antérieure à la migration | Une ancienne référence reconnue continue de masquer le mandat après correction, y compris si ses dates changent à nouveau. |
| Retrait adressé à une ancienne référence partagée après migration | Les deux mandats couverts ont disparu des lectures publiques et ont été purgés. Un réimport inchangé puis une correction ultérieure les ont laissés masqués. Un retrait ciblé par alias conserve sa portée individuelle. |

Une correction entièrement disjointe des observations précédentes peut demander une pièce supplémentaire pour établir sa continuité. Lorsqu’une référence purgée reste impossible à attribuer, la réconciliation conserve uniquement les expériences déjà actives et individuellement identifiables pour le périmètre concerné.
