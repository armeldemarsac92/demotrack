# Organismes sans numéro commun · contrôle du 22 décembre 2026

Sur la base de [#301](https://github.com/armeldemarsac92/demotrack/pull/301),
les deux fiches de Chambres d’agriculture France restaient distinctes.
Le même annuaire et le même répertoire sont maintenant consultables depuis
une fiche commune, avec les deux documents et les 28 relations d’origine.
Expertise France reste une piste sans transmission de relations.

## Ce qui permet la décision

Les adaptateurs fournissent la portée de l’organisme, les hôtes publics,
l’adresse physique lorsqu’elle est complète et publiable, et l’autorité
d’origine. Pour l’adresse, la nouvelle table conserve seulement une empreinte
de comparaison. Elle ne figure pas dans les réponses publiques. Une adresse
qui ne peut être publiée ne participe pas à la comparaison. L’hôte d’un site
de service signale une concurrence, même quand son URL ne qualifie pas
l’organisme entier. Une déclaration ambiguë ou dont le repère ne justifie
pas le site ne peut fournir la confirmation.

`OrganizationPresenceResolution` examine les organismes entiers de même
nom normalisé qui partagent un hôte. Il faut une seule paire identifiable,
au moins un organisme sans numéro, deux autorités indépendantes et deux
pièces distinctes. La confirmation exige un site dédié, la même page
d’accueil, la même adresse et une orientation compatible avec les
enregistrements existants. Un SIRET désignant un établissement ne suffit
pas pour attribuer ses fonctions à toute la personne morale. La décision
reste révisable en cas de concurrence, correction, exclusion ou retrait.
Les candidats ne se transmettent aucun fait.

## Contrôle des pièces et des décisions

| Fichier accepté via le connecteur | SHA-256 du document de preuve | Reçues | Rejetées | Identités projetées, tous types |
| --- | --- | ---: | ---: | ---: |
| DILA, fichier JSON de l’annuaire dans le ZIP, règles 3 | `3c027bc66637ebaa9099ebffb088e44c9eb1dad59755d4cb980a616fd9ee96b1` | 28 892 | 1 959 | 19 023 |
| Répertoire des représentants d’intérêts, lecture 7 | `363a6c70cf1caa535bade96e362a5f9927c30140e155d41afd7a4d6348e00734` | 184 514 | 0 | 23 073 |

Les 8 531 références de sites de l’annuaire et les 3 100 du répertoire
produisent 82 paires sur 16 hôtes. Sept ont le même nom normalisé, dont
cinq associent une fiche d’établissement avec SIRET à un organisme.
Trois des 82 paires rapprochent deux organismes entiers. Voici les
vérifications externes des cas positifs étudiés.

| Contrôle | Constat sur les données | Décision |
| --- | --- | --- |
| [Chambres d’agriculture France](https://lannuaire.service-public.gouv.fr/gouvernement/2feb6b7a-3bb3-4800-9752-82518e29ea74), [SIREN 180070047](https://annuaire-entreprises.data.gouv.fr/entreprise/180070047) | Nom, page d’accueil et adresse concordants | Confirmée |
| [Expertise France](https://www.expertisefrance.fr/fr/mentions-legales-et-conditions-generales-dutilisation), SIREN 808734792 | Les hôtes de la page d’accueil diffèrent par le préfixe `www.`, malgré la même adresse | Ambiguë |
| [CMA France](https://lannuaire.service-public.gouv.fr/gouvernement/aa8adf4a-e0eb-4830-8941-80fc5d1d657e), [SIRET 18750004600011](https://www.chiffres-cles.artisanat.fr/mentions-legales/) | Intitulé développé différent, adresse non corroborée | Aucune piste |

Les trois témoins étaient connus pendant la mise au point. Parmi eux,
une confirmation exacte sur une, un positif retrouvé sur trois contre
zéro sur trois auparavant, une abstention explicite et un cas manqué.
La direction des relations régionales de [Business France](https://lannuaire.service-public.gouv.fr/gouvernement/fd042969-0b84-45da-a98e-1cc930210fec),
la direction de la communication du [CNES](https://cnes.fr/sites/default/files/2024-09/rapport-activite-cnes-2023.pdf#page=2)
et la [direction de la recherche fondamentale du CEA](https://www.cea.fr/drf/Pages/La-DRF/Organisation.aspx)
restent séparées de leur organisme. Le contrôle HTTP vérifie les huit
fiches de ces trois paires négatives et de CMA France. Ces cas ciblés ne
donnent aucune estimation de précision ou de rappel sur l’ensemble des
paires. Il reste à qualifier un corpus indépendant. Aucun appel IA.

## Reproduction et limites

1. Sur PostgreSQL neuf, lancer `canonical import dila` puis
   `canonical import lobbying`. Attendre chaque reçu du worker avant
   l’import suivant. Le premier essai du répertoire a expiré sans lot
   accepté. La relance explicite a abouti. Sur le schéma historique V,
   rejouer les mêmes octets par les lecteurs, répertoire en premier,
   attendre son reçu puis injecter l’annuaire. Un second essai a inversé
   les admissions sans inverser les reçus. Vérifier les deux horodatages.
2. Sur les deux parcours, comparer les identifiants par la recherche,
   `entities`, l’annuaire canonique paginé, les profils d’identité, la fiche,
   le lobbying et le graphe. Les 23 lectures de contrôle donnent les mêmes
   pièces, références et décisions. Les deux accès au graphe renvoient
   4 fonctions, 1 rattachement, 3 directions et 20 représentations, avec
   28 contrôles du document, de son URL, de son empreinte et de son repère.
   Le navigateur ouvre chaque preuve de la paire confirmée et de la piste
   à 390 et 1 280 pixels, sans débordement horizontal.
3. Rejouer aussi sur une base peuplée par les versions précédentes.
   Les quatre anciens permaliens restent utilisables pour les pièces et
   observations inchangées. Le retrait d’une observation rend son ancien
   et son nouveau lien inaccessibles. Le premier essai de projection a
   épuisé ses reprises sur la lecture de 17 869 demandes de registre et
   nécessité une remise en file manuelle sur la copie. Après lecture par
   lots, une autre copie a traité les quatre événements en génération
   initiale, sans échec ni remise en file manuelle.
4. Reconstruire le répertoire sur base neuve et l’annuaire sur V.
   Les contrôles retrouvent les mêmes références et relations.
   Sur deux copies jetables, retirer alternativement chaque observation
   après avoir réchauffé le cache de sortie Redis. Chaque contrôle donne
   quatre 404 attendues et neuf réponses 200. Il reste 23 relations après
   retrait de l’annuaire et 5 dans l’autre sens. La piste indépendante
   reste distincte.
5. Les 49 tests concernés passent sur le schéma V restauré. Sur base
   neuve, deux lectures sur 49 tests ont dépassé le délai pendant les
   opérations concurrentes. Les deux tests passent isolément sans
   augmentation du délai. Sous charge, une requête de graphe a répondu
   503 et un profil 500 après reconstruction. Les contrôles complets
   suivants ont réussi. Les mesures de latence et la reprise autonome
   d’un échec terminal restent ouvertes. Un troisième format, les sites
   concurrents et les interdictions de publication sont testés sur des
   exemples fictifs.
6. Sur une copie complète de V, deux passages de migration ont donné
   600 → 602 → 602. Les trois profils déjà rapprochés et leurs six preuves
   restent accessibles. Les deux premières pages de 100 personnes donnent
   200 identifiants distincts. Sur le stock distinct de 8 579 personnes
   avec 6 442 observations de naissance et 802 décisions, les lectures de
   personnes par pages bornées retrouvent les 200 premiers identifiants,
   noms et états de la requête intégrale, dont 12 corroborés. Les sept
   contrôles HTTP passent, dont la page par défaut en 2,63 s à froid.
   Les obligations de charge et de parité restent ouvertes.

## Plusieurs sites et inscriptions concurrentes

La [revue de #302](https://github.com/armeldemarsac92/demotrack/pull/302#issuecomment-7953843956)
a signalé un cas où chaque hôte désignait une paire unique. Un organisme
numéroté A publiait deux sites. Deux inscriptions B et C d’un même
annuaire correspondaient chacune à l’un des sites. Les fonctions de B
et C apparaissaient alors sur A sans preuve de leur équivalence.

La stratégie Organisation compare tous les rapprochements proposés pour
une même identité. Une inscription reste rattachée à sa propre autorité
et à sa référence originale. Seuls les liens établis indépendamment des
sites peuvent réunir les détenteurs de ces inscriptions avant le contrôle.
Une seconde direction possible pour B laisse la concurrence B/C entière.
Les alias issus d’autorités compatibles restent admissibles.

Sur les hôtes où un nom complet est commun, vérifier toutes les présences
pour détecter les portails partagés. Pour les sites annexes, lire seulement
les observations des membres concernés. À la mise à niveau, le moteur C#
réexamine les décisions actives par site et leurs dépendances.

### Contrôles sur cas construits

- Reproduire sur la version précédente les deux confirmations, dans
  les ordres B-C-A et B-A-C. La mise à niveau des copies neuve et
  restaurée (230 → 231 et 606 → 607) ajoute dans chaque cas deux
  transitions de confirmation à ambiguïté. Un deuxième passage ne
  modifie ni les décisions ni leur historique.
- Avec `LegalUnitTests.MultipleSites`, vérifier les trois fiches, la
  recherche avec et sans filtre, les quatre sens de consultation des
  deux paires, les pièces et la fonction propre à chaque organisme.
  Après retrait de C, A et B se rejoignent. Le lien tient après
  reconstruction. Une troisième autorité indépendante peut alors
  corroborer la même identité sur le second site.
- Dans `OrganizationPresenceResolutionTests`, vérifier aussi les familles
  déjà établies indépendamment et le conflit de directions sur un
  troisième site.

### Contrôles sur les documents réels

Les deux stocks DILA et HATVP utilisent les mêmes documents dans des
ordres différents. Parmi les 2 992 observations d’organismes entiers,
trois ont deux hôtes. Aucune ne reproduit le conflit entre deux
inscriptions sur des sites différents.

Après migration et `canonical identity reconcile` sur les copies neuve
et restaurée, les deux producteurs donnent les mêmes décisions qu’avant
la correction. Les 23 requêtes par copie retrouvent les mêmes pièces,
références et graphes. Chambres d’agriculture France réunit toujours
28 relations, dont cinq issues de la DILA et 23 de la HATVP. Les
28 pièces ont été vérifiées par leur URL, leur empreinte et leur
localisation. Expertise France reste ambiguë. Les deux parcours ont
aussi été ouverts à 390 et 1 280 pixels avec leurs justificatifs.

La migration de la copie complète de V donne 606 → 607 → 607, avec les
mêmes empreintes pour les décisions, demandes de suivi, contributions
au registre, relations de clientèle et numéros associés. Aucune nouvelle
collecte externe dans ce contrôle.

Deux lectures ont renvoyé HTTP 500 pendant les tests simultanés. La lecture
des preuves d’inscription a encore échoué isolément. L’analyse sur trois
organismes a mesuré 465 ms de planification et 1 586 ms d’exécution.
En limitant le réordonnancement des jointures pour cette requête, le test
des deux ordres passe sans relever le délai de deux secondes. L’autre
cas passe isolément. La tenue en charge reste à qualifier.
