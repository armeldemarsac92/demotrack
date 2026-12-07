# Qualification du backlog de preuves parlementaires

Le 7 décembre 2026, sur Neo4j 5.26.34 avec les acteurs de l’Assemblée et l’export HATVP déjà projetés, l’index de la Haute Autorité contenait 1 574 références. Une vérification éligible exige un parlementaire identifiable dans la source active et un export HATVP courant. La sélection conserve les dates individuelles et tient compte des preuves qui ont changé ou perdu leur document. [Index et fichiers XML HATVP](https://www.hatvp.fr/open-data/)

| Mesure | Révision `d994e735` | Passage avec deux lots de taille deux |
|---|---:|---:|
| Vérifications tentées dans un passage | 2 | 4 |
| Preuves XML lues | 2 | 4 |
| Délai persisté avant le passage suivant | 12 982 s, échéance quotidienne | 3 600 s, reprise du reliquat |

Le passage avec la nouvelle cadence a pris 7,64 s, démarrage du CLI, lecture de l’index et réconciliation compris. Il restait 1 157 références prêtes, dont la plus ancienne attendait depuis 909 s. Avec le budget par défaut de 192 vérifications par passage, cela représente sept passages supplémentaires si chaque passage consomme son budget et si le périmètre et la disponibilité du fournisseur restent stables. Cette projection de débit reste à vérifier sous charge et sur l’ensemble des deux chambres.

Sur la même base de test, une échéance de reprise fournisseur placée dans le futur a empêché une commande forcée de prendre le bail. Après déplacement de cette échéance et de l’échéance de passage dans le passé sur la base de qualification, le service a pris le bail sans demande `sync`, lu quatre autres XML et enregistré la reprise suivante à 3 600 s. Le reliquat était alors de 1 153 références. Le test a utilisé un délai fournisseur simulé en base et le service HATVP réel pour les lectures réussies.

Un serveur HTTP local a aussi renvoyé un index valide, puis un HTTP 429 avec `Retry-After: 720` sur la première demande XML. Neo4j a conservé le délai de 720 s après libération du bail. La commande `sync` suivante a laissé l’heure de tentative inchangée et le serveur local n’a reçu aucun appel supplémentaire. Après expiration simulée du délai, le retrait de l’index de test a conduit à une échéance ordinaire, avec zéro échec consécutif et aucun nouvel appel XML. Un passage avec la source HATVP officielle a ensuite lu quatre XML en deux lots.
