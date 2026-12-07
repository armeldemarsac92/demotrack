# Collaborations à l’Assemblée nationale

L’import `assemblee` relève les collaborateurs publiés avec les mandats de député de la XVIIe législature. Il rattache chaque ligne au député `PA…`, au mandat `PM…` et au chemin JSON dans l’archive AMO20. La comparaison de l’archive du 6 décembre 2026 avec le CSV officiel donne les mêmes 2 101 lignes sur 573 députés, en comparant l’identifiant du député, le prénom et le nom du collaborateur. [Archive AMO20](https://data.assemblee-nationale.fr/acteurs/deputes-senateurs-ministres-de-la-legislature) · [CSV de l’Assemblée nationale](https://data.assemblee-nationale.fr/acteurs/deputes-en-exercice) · [Licence ouverte](https://data.assemblee-nationale.fr/licence-ouverte-open-licence)

`GET /api/persons/assemblee:person:PA…/collaborations?page=1&pageSize=24` renvoie les observations de la photographie projetée. Chaque ligne donne son identifiant, les références du député et du mandat, le prénom et le nom publiés, la date d’observation et la provenance. `observedAt` correspond à la collecte de l’archive. `startDate` et `endDate` restent à `null` lorsqu'AMO20 ne les renseigne pas, comme pour les 2 101 lignes vérifiées. Une disparition de la photographie suivante n’établit aucune date de fin de contrat.

La recherche des collaborations accepte le nom publié du collaborateur ou celui du député. Les résultats renvoient à la fiche du député et à la preuve de la mention. Les exports CSV et JSON conservent les identifiants, les dates et les localisateurs. Ils couvrent les 100 premières mentions et signalent si la recherche en contient davantage.

L’identifiant désigne une ligne dans une version de l’archive. AMO20 ne fournit pas d’identifiant individuel de collaborateur. Une répétition du même nom ne crée ni fiche de personne, ni rattachement à une carrière. Les intitulés de civilité et les coordonnées sont exclus des observations.

Le format de projection `mandates-v4` déclenche le retraitement de la photographie AMO20 lors de la prochaine synchronisation, y compris si l’archive est inchangée. Les observations sont visibles après confirmation de la projection. Le changement de version entraîne la réévaluation habituelle des scrutins et amendements qui référencent la photographie des députés. Une rubrique `collaborateurs` explicitement vide est valable. Si elle manque dans un mandat de député, l’import est rejeté et la photographie précédente reste consultable.

Les commandes `withdraw <id-observation> <motif>` et `purge-withdrawn <id-observation>` utilisent l’identifiant renvoyé par l’API. Après un premier retrait, seuls les autres noms déjà attestés dans la photographie de référence restent publiables chez ce député. Chaque nouveau retrait réduit cette liste. Un nom nouveau ou corrigé reste en attente d’une vérification documentaire, même si sa ligne avait déjà été préparée avant la demande. Les listes des autres députés restent consultables selon les mêmes règles. La purge supprime les mentions retirées et les lignes préparées non autorisées. Elle conserve les marqueurs nécessaires aux imports suivants.

Lorsqu’un retrait vise une édition antérieure, la liste tient aussi compte des graphies attestées dans cette édition. La purge remonte à la plus ancienne édition visée par les retraits du député.

La publication en production publique est soumise à la vérification juridique du traitement.

## Qualification locale

Sur Neo4j 5.26 et RabbitMQ 4.4.1, le passage de `mandates-v3` à `mandates-v4` avec la même archive officielle conserve les 657 acteurs et 19 396 mandats. La projection rend visibles les 2 101 observations et leurs localisateurs. La fiche de consultation testée restitue les cinq observations du PA840773 et leur provenance. Un second import de la même archive conserve le même événement et le même nombre de lignes.

Les variantes de test de l’archive officielle vérifient qu’une rubrique manquante préserve la version active. Une ligne renommée et déplacée, préparée avant le retrait, reste masquée après projection et disparaît du graphe après purge. Un import suivant, le rejeu et la reconstruction conservent le retrait. Chez le même député, une ligne omise disparaît de la consultation et une date de début attestée pour une autre observation est restituée. Un homonyme chez un autre député reste visible.

Un scénario à deux éditions vérifie un retrait dans l’édition récente suivi du retrait d’une autre mention sous sa graphie ancienne. La purge supprime les deux mentions retirées et la graphie corrigée. Seule la mention indépendante attestée dans les deux éditions subsiste.

La recherche du député PA840773 restitue ses cinq mentions dans les deux exports. Chrome affiche 24 résultats pour une recherche large, avec les liens vers les députés et les preuves. Depuis les liens de cette page, le frontal Next.js télécharge les deux fichiers avec le nom attendu, sans mise en cache. Une mention de test retirée a disparu des deux exports.
