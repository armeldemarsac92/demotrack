# Personnes, carrières et homonymes

## Origine des attestations d’état civil

La [revue de #297](https://github.com/armeldemarsac92/demotrack/pull/297#issuecomment-7926478843) a signalé un défaut reproduit sur deux fiches sans filiation. Il suffisait de changer le nom de l’éditeur de la seconde fiche pour passer de l’abstention à la confirmation. Le contrôle des quatre registres ci-dessous n’a révélé aucune décision erronée imputable à ce défaut.

### Ce que doit fournir un adaptateur

- Renseigner [l’origine de l’attestation](../backend/Canonical/AttestationOrigin.cs) sur le fait concerné. L’autorité et la référence désignent l’inscription originelle. Une transcription conserve la référence de l’original et indique qu’elle le reproduit. Laisser l’origine inconnue si la pièce ne permet pas de la vérifier. L’identifiant principal d’une personne ne garantit pas l’origine de chacun de ses attributs.
- Pour les deux exports de l’Assemblée, conserver la même autorité et le numéro d’acteur du registre. Pour le Sénat, rattacher le champ à la ligne du sénateur. Dans le RNE, rattacher la valeur à la ligne de l’édition, y compris le numéro d’occurrence en cas de répétition. La clé de cette ligne ne sert jamais d’identifiant permanent de personne.
- Le stockage de la date, de sa précision, de son repère et de son origine suit la même observation privée et le même retrait. Les documents, les références des observations et les repères publics des fiches restent consultables. Aucun détail de naissance n’est ajouté au graphe, au journal des décisions, aux clés ni aux réponses publiques.

### Règle et contrôle de la reprise

[La stratégie Personne](../backend/Canonical/Knowledge/PersonRecordResolution.cs) exige des attestations directes d’autorités différentes. Elle écarte aussi deux supports de même URL ou de même empreinte. Changer de format, de support ou d’éditeur ne crée aucun appui. Une inscription officielle concurrente garde son pouvoir de blocage même si l’origine de sa date est inconnue. Les copies, les inscriptions et les épisodes restent des objets distincts.

La migration 524za demande à chaque adaptateur concerné de reconnaître les pièces anciennes à partir de leurs métadonnées et repères. Elle réévalue les décisions dans la transaction. Un ancien rapprochement sans appui suffisant reste au journal avec un état de remplacement. Le retrait d’un original empêche sa republication de prendre le relais lors de la reconstruction.

1. Partir d’une sauvegarde avant migration et comparer chaque décision, observation citée, lien public et transition après deux passages. Compter les dates et leurs origines en interne. Contrôler aussi les décisions présentes d’un seul côté.
2. Sur un autre schéma, livrer les mêmes éditions dans l’ordre inverse, vérifier leur empreinte et l’ordre des reçus, puis comparer les couples orientés et les références des preuves après réexamen. Les numéros techniques des observations peuvent différer.
3. Vérifier la concurrence avec une session qui détient le verrou de résolution avant de lire les dates, puis avec une session qui verrouille la table en écriture avant de demander la résolution. Laisser la migration entrer en attente entre ces deux opérations. Contrôler l’achèvement des deux transactions.

**Résultats du 21 décembre 2026.** Les quatre éditions enrichies totalisent 8 579 fiches et 6 442 dates. La comparaison avant et après reprise conserve les 802 décisions dont sept remplacées, les 809 transitions, les 795 liens visibles et les 339 justificatifs de rapprochement. L’autre ordre aboutit aux mêmes 456 liens par inscription et 339 par corroboration avec les mêmes pièces. Aucun échec de projection enregistré. La sauvegarde antérieure à l’extension des fonctions ministérielles conserve ses 6 343 dates et ses 744 liens.

Le parcours réel vérifié dans Chrome à 390 et 1 280 pixels regroupe trois fiches, donne accès aux trois pièces des deux rapprochements et présente deux fonctions simultanées pendant 838 jours. Deux homonymes témoins gardent chacun leur entrée. Les 16 lectures API contrôlées répondent en HTTP 200 sans valeur de naissance détectée. Ces contrôles de stabilité ne mesurent pas la précision ni le rappel de l’ensemble du stock. Les contrôles indépendants et leurs limites sont détaillés plus bas.

### Concurrence pendant les mises à niveau du 22 décembre 2026

Le [signalement sur #305](https://github.com/armeldemarsac92/demotrack/pull/305#issuecomment-7957914846) est reproductible sur PostgreSQL 18. Le binaire intégré a terminé la migration, mais PostgreSQL a annulé la transaction concurrente avec `40P01`. Le même ordre échoue avec la table des dépôts. Attendre la seule création de l’index multisite pour prendre la résolution échoue également si une vue de réconciliation a déjà été renommée dans la transaction.

Le migrateur lit le journal sous le verrou des migrations. Avant le premier changement, il prend la résolution et, si nécessaire, les tables existantes que les retraits ou corrections peuvent avoir réservées en premier. Dans ce cas un point de sauvegarde permet de libérer les tables avant d’attendre la résolution, puis de relâcher la résolution avant une nouvelle tentative conjointe. Toute nouvelle modification exclusive d’une telle table doit être examinée à ce même endroit. Les migrations appliquées et les délais restent inchangés.

**Contrôle reproductible sur copies isolées.** Dans une première transaction, prendre le verrou de résolution avec `SELECT pg_advisory_xact_lock(501794120947239668)`. Lancer `canonical migrate` dans une autre session. Après constat de l’attente dans `pg_locks`, lire la relation indiquée et valider la première transaction. Sur une copie neuve, inverser le scénario pour chaque table en commençant par `DELETE FROM <table> WHERE false`, puis demander la résolution une fois la migration en attente. Exiger les deux validations et rejouer la migration.

| Départ | Relation et ordre | Résultat après reprise et rejeu |
|---|---|---|
| 211 migrations, sauvegarde de #298 | `ingestion.person_birth_date`, les deux ordres | 231 migrations, empreintes inchangées des 8 579 fiches, 6 442 dates et localisateurs, 802 décisions, 795 liens et 809 transitions |
| 211 migrations, retrait local effectué avec #298 | Reprise après retrait d’une observation corroborante | 6 441 dates, 794 liens, 802 décisions, 810 transitions et deux marqueurs de retrait identiques au témoin retiré |
| 224 migrations, copie de #301 | `ingestion.filing_edition`, les deux ordres, puis `knowledge.registration_review_key` sous résolution sur une troisième copie | 231 migrations, trois éditions publiques, quatre reçus et trois transitions pour chaque copie |
| 230 migrations, scénario multisite fictif de #304 | Retenir la résolution, attendre successivement la reconstruction `canonical rebuild recueil` de #304 et la migration, puis libérer le verrou | Les deux commandes aboutissent. Les deux confirmations passent chacune une fois en ambiguïté. Aucun doublon après rejeu |

Ces contrôles de concurrence portent sur le vrai migrateur et des entrelacements provoqués en laboratoire. Ils ne mesurent ni la charge de production ni la qualité des rapprochements.

## Résolution des carrières après la revue de #295

La [nouvelle consigne](https://github.com/armeldemarsac92/demotrack/pull/295#issuecomment-7923222055) remplace le repli visuel expérimenté en #293. L’annuaire affiche une entrée par personne résolue. Deux homonymes distincts gardent chacun leur ligne. Les observations, les exercices et les pièces restent consultables après un rapprochement.

### Pourquoi les carrières étaient séparées

À la fusion de #295, le moteur pouvait confirmer deux mentions d’un même numéro de registre. Avec des numéros relevant de deux autorités, le même nom conduisait à une piste, même si deux fiches officielles indépendantes attestaient des données d’état civil concordantes. En outre, les adaptateurs de l’[Assemblée](https://data.assemblee-nationale.fr/) et du [Sénat](https://data.senat.fr/les-senateurs/) ne restituaient pas leurs nominations ministérielles structurées.

[PersonRecordResolution](../backend/Canonical/Knowledge/PersonRecordResolution.cs) réexamine les preuves à la publication, au renouvellement, au retrait, à la correction et pendant la reprise du stock. Les deux fiches doivent attester les mêmes prénom et nom dans deux champs distincts et la même date de naissance au jour près. Chacune doit donner accès à sa pièce officielle. Deux copies d’une même pièce, une source sans preuve accessible, des références concurrentes ou une date incompatible portée par une fiche déjà liée interdisent de conclure. Chaque registre doit documenter une origine indépendante, y compris chez des éditeurs différents. Les comparaisons portent sur les preuves directes. Le nom seul, même rare, laisse une piste. La date n’apparaît ni dans la décision publique ni dans les identifiants.

Une fonction peut précéder, suivre ou chevaucher une autre fonction. Une relation d’emploi et ses dates ne prouvent pas à elles seules l’identité. Le lecteur AMO30 conserve le ministère de la nomination quand il est identifié. Le lecteur `minind` conserve le titre et la précision des dates. Il laisse l’organisme inconnu si le registre ne fournit pas sa clé.

### Mesure sur les mêmes observations

Exécuter les [requêtes en lecture seule](qualification-carrieres.sql) sur deux copies de chaque stock, avant et après le réexamen `canonical identity reconcile` ou l’achèvement du passage autonome. Utiliser uniquement le premier bloc pour les quatre registres. Le second contrôle l’archive V. Aucun nom ni valeur de naissance ne sort des requêtes. Exécuter les migrations avant la reprise. Conserver les mêmes lots et suspendre les nouveaux imports pendant la comparaison.

| Mesure | Quatre registres de #295 | Quatre registres avec les fonctions ministérielles |
| --- | ---: | ---: |
| Personnes d’origine | 8 447 | 8 579 |
| Dates internes au jour | 6 343 | 6 442 |
| Paires de même nom normalisé et de même jour | 818 | 873 |
| Paires déjà rattachées sur identifiant | 448 | 456 |
| Paires physiques restantes avant réexamen | 370 | 417 |
| Paires de représentants distincts avant réexamen | 304 | 348 |
| Noms concernés | 288 | 330 |
| Nouveaux rattachements persistés | 296 | 339 |
| Paires du même nom et même jour encore séparées | 0 | 0 |
| Paires incompatibles restées séparées | 9 sur 9 | 9 sur 9 |
| Paires privées d’au moins un jour complet restées séparées | 110 sur 110 | 112 sur 112 |

Une même personne peut avoir trois mentions et produire trois paires. Pour le premier stock, 280 groupes à deux représentants et huit groupes à trois expliquent les 304 paires et les 296 rattachements. Les confirmations antérieures sont restées disponibles. Parmi les 304 paires, 302 ont des postes des deux côtés. Les bornes nécessaires à une succession certaine existent pour 60, dont 53 avec plus de 365 jours d’écart. Pour 52 autres, des bornes manquent malgré des dates connues apparemment successives. Huit paires présentent des exercices datés simultanés dans des organismes distincts.

Avec les nouveaux lecteurs, on retrouve 767 fonctions ministérielles issues d’AMO30 et 396 issues du Sénat. Le passage autonome sur ce stock et l’import des quatre sources dans l’ordre inverse sur base neuve donnent les mêmes 795 liens orientés et les mêmes UUID. Les 339 nouveaux liens concernent 330 représentants. Parmi les liens directs, 48 ont une fonction ministérielle aux deux extrémités, dont 18 avec deux intitulés différents séparés de plus de 365 jours.

Sur deux bases neuves, les fichiers du répertoire des élus, du Sénat, de l’Assemblée et de ses archives arrivent dans cet ordre puis dans l’ordre inverse. Les empreintes agrégées des pièces de chaque méthode, des repères, des références et des couples d’UUID concordent. Les 795 alias publiés sont distincts. Dans le premier ordre, le journal indique aussi sept rattachements ensuite remplacés. Aucune de ces anciennes orientations ne reste active. La comparaison porte sur les décisions qui font foi, une fois les quatre lots projetés.

### Contrôle par une autre référence

Les propriétés [P4123](https://www.wikidata.org/wiki/Property:P4123) et [P1808](https://www.wikidata.org/wiki/Property:P1808) de Wikidata donnent les deux numéros parlementaires pour une même personne. La [requête publique](https://query.wikidata.org/) ne transmet aucune donnée issue des registres. Le moteur ne consulte pas ces couples pour décider.

```sparql
SELECT DISTINCT ?person ?an ?senator WHERE {
  ?person wdt:P4123 ?an ; wdt:P1808 ?senator .
}
```

Le 21 décembre 2026, 144 tuples pour 141 personnes. Rattacher localement le numéro de l’Assemblée préfixé par `pa` et les six caractères finaux du matricule du Sénat, en minuscules, aux numéros de `ingestion.person_registration` dans leur autorité respective. Aucun numéro de chaque registre ne désigne deux entités de référence. Ramener les observations d’un même numéro à leurs représentants directs dans `read_model.current_person_link`. Garder les personnes présentes dans les deux collections, exiger un seul représentant de chaque côté et comparer toutes les paires entre les deux collections. Un vrai positif exige le même représentant pour le même élément Wikidata. Un faux positif relie deux éléments distincts.

| Contrôle indépendant | Contrats de #295 | Avec les fonctions ministérielles |
| --- | ---: | ---: |
| Personnes vérifiables des deux côtés | 91 | 103 |
| Réunies avant ce traitement | 0 | 0 |
| Réunies après | 89 | 101 |
| Abstentions | 2 | 2 |
| Rappel | 97,8 % | 98,1 % |
| Paires négatives confondues | 0 sur 8 190 | 0 sur 10 506 |
| Précision observée sur ce panel | 100 % | 100 % |

Cette référence externe peut contenir des erreurs. Les deux panels se recoupent, les résultats ne se cumulent pas. La mesure ne s’étend ni aux personnes absentes de Wikidata, ni aux autres producteurs. Les deux abstentions portent sur des graphies divergentes. Pour les 55 rapprochements entre le Sénat et le répertoire régional, le code de région est retrouvé dans 45 mandats actuels et huit mandats passés du fichier sénatorial (`mandat_local`, `reg.regcodint`). Deux situations n’offrent pas de code comparable. Ce contrôle de cohérence géographique ne valide pas individuellement ces identités.

### Vérifications sur pièces et limites

- **Nominations éloignées.** Une nomination issue du Sénat et une autre des archives de l’Assemblée présentent un écart de trente millésimes entre la fin de la première et le début de la seconde. La carrière réunit quinze observations. Les deux nominations et leurs pièces restent distinctes. Les liens depuis les deux fiches mènent à la même identité. La recherche, y compris filtrée sur l’un ou l’autre registre, renvoie cette identité. Les deux nœuds d’origine ouvrent les mêmes sept arêtes du graphe. Les fonctions sans organisme attesté restent dans la chronologie.
- **Fonctions simultanées.** Pour une autre personne, deux fonctions d’intitulés différents dans des organismes distincts se chevauchent sur 838 jours entre les bornes attestées. Les trois fiches d’origine donnent une personne. La chronologie contient 25 éléments et les deux fonctions gardent leur propre preuve. Les deux origines examinées ouvrent les mêmes 22 arêtes et la recherche renvoie la personne commune.
- **Homonyme.** Deux personnes du même registre sénatorial ont exactement le même nom normalisé. Les deux matricules sont distincts et les années de naissance diffèrent d’au moins dix ans. La recherche et l’annuaire renvoient chacun les deux identités. Chrome affiche deux lignes pour cette paire et une seule pour les nominations éloignées, à chacune des deux largeurs contrôlées. Cette paire figure parmi les neuf divergences du tableau.
- **Révision.** Sur une copie isolée avec deux API et un cache Redis partagé, l’exclusion du premier couple fait passer la recherche d’une à deux identités, puis sa restauration rend la carrière commune. Un réexamen inchangé ne crée aucune transition. Le retrait de la personne de l’archive fait passer le graphe de sept à cinq arêtes. La pièce et la fiche retirées renvoient 404, y compris après reconstruction. Les tests contrôlés exercent aussi la correction d’une date et le maintien d’un appui indépendant. Le contrôle dans Chrome couvre 390 et 1 280 pixels, les deux fiches d’origine, les deux pièces et la chronologie.
- **Archive V sans état civil structuré.** Les 85 713 fiches publiques présentent 43 917 noms normalisés, dont 14 887 répétés et 9 803 répétés chez un seul producteur. Parmi 12 165 nominations publiques, 2 604 noms reviennent dans plusieurs actes. Les dates d’effet couvrent au moins un an pour 692 noms, dont 34 avec au moins deux observations portant un titre extrait. Un renvoi à un acte collectif ne précise pas toujours la personne visée. Il manque alors une référence individuelle, une attestation indépendante de continuité ou une autre preuve discriminante. Rien ne permet d’assimiler les 189 904 paires possibles à autant de doublons. Les pistes de la qualification de #293 restent exploitables sans publier de fusion par simple ressemblance.

### Vérifier les répétitions dans les nominations de V

Le 22 décembre 2026, sur la copie de V à 609 migrations, la sélection retrouve 12 257 observations de nomination dans les éditions projetées. Parmi leurs personnes, 92 identifiants sont déjà rattachés à une autre racine publique. Il reste 12 165 entrées par identifiant et graphie. Elles se répartissent notamment entre 2 604 graphies présentes dans plusieurs textes, dont 692 avec au moins 365 jours entre deux dates d’effet et 34 avec au moins deux titres renseignés dans ce sous-ensemble.

Cette mesure cible les nominations du Journal officiel. Elle complète le tri alphabétique de l’annuaire entier. Une graphie peut désigner des homonymes, un titre peut se répéter et deux fonctions peuvent être simultanées. Ces comptes servent à retrouver des dossiers à examiner. Aucune fusion n’en découle. La liste des candidats limite les lectures du graphe, seule la résolution publique permet de soustraire un membre déjà rattaché.

```sql
WITH aliases AS MATERIALIZED (
    SELECT DISTINCT alias_id FROM knowledge.public_link_candidate
), nominations AS MATERIALIZED (
    SELECT p.entity_id, p.normalized_name, d.text_id, d.effective_on, d.extracted_role_title
    FROM read_model.projected_identity p
    JOIN read_model.directory_current_revision edition USING (source, revision)
    JOIN ingestion.person_observation i ON i.observation_id = p.observation_id
    JOIN ingestion.nominal_decision_observation d ON d.batch_id = i.batch_id
        AND d.person_key = i.source_entity_id AND d.decision_kind = 'nomination'
    WHERE p.kind = 'person' AND p.source = 'jorf'
), remapped AS MATERIALIZED (
    SELECT DISTINCT n.entity_id
    FROM nominations n JOIN aliases a ON a.alias_id = n.entity_id
    CROSS JOIN LATERAL read_model.resolve_public_graph_node(n.entity_id) node
    WHERE node.entity_id <> n.entity_id
), names AS (
    SELECT normalized_name, count(DISTINCT entity_id) AS persons,
           count(DISTINCT text_id) AS acts, count(extracted_role_title) AS titles,
           max(effective_on) - min(effective_on) AS span
    FROM nominations
    WHERE NOT EXISTS (SELECT FROM remapped r WHERE r.entity_id = nominations.entity_id)
    GROUP BY normalized_name
)
SELECT (SELECT count(*) FROM nominations) AS observations,
       (SELECT count(*) FROM remapped) AS aliases, sum(persons) AS entries,
       count(*) FILTER (WHERE acts >= 2) AS separate_acts,
       count(*) FILTER (WHERE acts >= 2 AND span >= 365) AS at_least_one_year,
       count(*) FILTER (WHERE acts >= 2 AND span >= 365 AND titles >= 2) AS with_titles
FROM names;
```

## Résultats historiques de #293

L’essai de regroupement visuel décrit ci-dessous est archivé. Le comportement actif est celui de la [résolution des carrières](#résolution-des-carrières-après-la-revue-de-295).

Contrôle du 21 décembre 2026 sur la branche issue de #292. La [demande du propriétaire](https://github.com/armeldemarsac92/demotrack/pull/288#issuecomment-7910556873) porte sur les pistes à partir du seul nom. La [règle d’indépendance des producteurs](https://github.com/armeldemarsac92/demotrack/pull/288#issuecomment-7912403280) s’applique aussi aux décisions et aux retraits.

### Ce qui se répète

Sur l’archive V, tri par `normalized_name COLLATE "C", entity_id` dans `read_model.projected_identity`, puis même tri avec le prédicat de l’annuaire, y compris les droits et les identités déjà regroupées.

| Ensemble | Fiches | UUID distincts | Noms normalisés distincts | Noms partagés |
| --- | ---: | ---: | ---: | ---: |
| Personnes projetées | 88 410 | 88 410 | 44 832 | 15 541 |
| Annuaire public | 85 713 | 85 713 | 43 917 | 14 887 |

Aucun UUID affiché deux fois. Les 14 887 noms partagés concernent 56 683 fiches et produisent 189 904 paires possibles. On trouve 9 803 groupes chez un producteur unique, dont 8 546 à graphie identique, et 5 084 chez plusieurs producteurs. Un même nom peut correspondre à des mentions distinctes dans plusieurs actes, à une identité insuffisamment étayée ou à des homonymes. Le nom seul ne donne donc aucun décompte fiable des personnes physiques.

L’ancien audit par égalité écartait les graphies différentes avant toute comparaison. Sur les seules graphies publiques consécutives du tri, 64 voisines distinctes passent les nouveaux critères, dont 51 avec une lettre modifiée ou intervertie, 10 avec un élément intermédiaire et 3 avec une séparation différente. Les candidats de l’audit complet ne sont pas limités aux voisins. Les liens déjà validés sur plusieurs pièces privilégient les noms identiques et seraient un mauvais échantillon de test.

| Cas anonymisé | Avant | Avec la nouvelle lecture |
| --- | --- | --- |
| Premier nom du tri public, même producteur | Deux lignes identiques | Un résumé dépliable et deux liens distincts |
| 16ᵉ nom, deux graphies et deux producteurs | Trois lignes | Un résumé, trois fiches et leurs libellés originaux à l’ouverture |
| 467ᵉ et 468ᵉ noms distincts, même producteur | Hors sélection par égalité | Une variation d’une lettre détectée, sans partage de parcours |
| Deux mentions de même nom et dates incompatibles chez le même producteur | Le nom permet la comparaison | Les dates connues écartent la piste. Chaque fiche et ses preuves restent distinctes |

Le découpage SQL en 3 572 pages de 24 fiches conserve les 85 713 liens. Il donne 30 265 lignes seules et 15 361 résumés, soit **45 626 lignes visibles avant ouverture** et 40 087 de moins (46,77 %). Il s’agit du calcul sur les résultats de l’annuaire, avec le même ordre et les mêmes frontières de page. Le navigateur a vérifié la première page et un parcours avec curseur. 1 675 noms s’étendent sur plusieurs pages, jusqu’à quatre. Le compteur annonce le nombre de fiches sur la page en cours.

### Règle et coût

Le [ministère britannique de la Justice](https://www.gov.uk/algorithmic-transparency-records/moj-data-first-splink) décrit le couplage probabiliste avec Splink. L’[Insee](https://www.insee.fr/fr/information/5398689?sommaire=5398695) et l’[ONS](https://www.ons.gov.uk/methodology/methodologicalpublications/generalmethodology/onsworkingpaperseries/developingstandardtoolsfordatalinkagefebruary2021) exposent la sélection et la comparaison de paires. [Splink](https://moj-analytical-services.github.io/splink/topic_guides/comparisons/term-frequency.html) permet d’ajuster le poids des accords fréquents. Ici, les mentions répétées d’une même personne faussent les fréquences et les éléments du nom ne sont pas indépendants. On mesure la fréquence du nom complet sur un autre fichier. On n’en déduit aucune probabilité de correspondance.

1. Le libellé original reste attaché à l’observation. La normalisation commune fait abstraction de la casse, des accents et des séparateurs. Un libellé vide ne donne aucune piste. Aucune analyse linguistique des patronymes.
2. L’index GIN de `knowledge.person_name_blocks` cherche des débuts ou fins de nom compact de deux longueurs voisines, les deux extrémités du nom et les éléments triés. Il ne consulte ni producteur, ni employeur, ni date, ni rôle. Un élément isolé ne peut donner qu’une égalité.
3. [PersonNameComparison](../backend/Canonical/Knowledge/PersonNameComparison.cs) explique l’accord par l’égalité normalisée, la séparation, l’inversion des éléments, l’ajout de termes intermédiaires à extrémités et ordre conservés, ou une coquille dans un seul élément. L’interversion de deux lettres adjacentes est admise. Pour une autre édition élémentaire, le plus court des deux mots modifiés doit comporter au moins huit caractères. Au moins un mot reste intact.
4. [IdentityCandidateAudit](../backend/Canonical/Knowledge/IdentityCandidateAudit.cs) exclut les paires déjà unifiées et les dates incompatibles à la précision commune. Une date manquante permet la comparaison. L’accord sur une date ne confirme rien. Une piste ne transmet aucun emploi, vote, intérêt ou autre attribut. Aucune composition transitive.
5. Le travail planifié `identity-candidates` peut tourner à collecte désactivée. Le journal des entrées relance le balayage, y compris après correction ou retrait. La commande `canonical identity audit` reprend au curseur, jusqu’à `HasMore=false`. L’annuaire et `GET /api/canonical/entities/{id}/name-matches` revérifient les deux observations et les exclusions au moment de la lecture. Une piste publique doit mener directement à la fiche comparée. Au-delà de 20 candidats visibles, on signale l’ambiguïté sans classer un échantillon incomplet. Une perte de preuve pendant ce dépassement impose un réexamen avant toute liste partielle.

Essai PostgreSQL local sur 88 410 graphies avec répétitions, 650 noms distincts choisis par ordre de hachage. Les paires sorties de l’index précèdent le filtre en C#. Les durées dépendent des plans et du cache.

| Présélection | Construction | Index | Lecture | Graphies candidates cumulées |
| --- | ---: | ---: | ---: | ---: |
| Trigrammes à 0,3 | 0,28 s | 3 Mio | 2 548 ms | 111 847 |
| Trigrammes à 0,5 | idem | idem | 1 197 ms | 4 531 |
| Trigrammes à 0,65 | idem | idem | 630 ms | 742 |
| Extrémités de quatre caractères, premier et dernier mots, mots triés | 1,78 s | 8 Mio | 186 ms | 350 097 |
| Moitiés de deux longueurs, extrémités et mots triés | 3,01 s | 12 Mio | 73 ms | 75 583 |
| Suppressions symétriques | 16,95 s | 61 Mio | 123 ms | 714 |

Les seuils de similarité ne garantissent pas la couverture des inversions ou des prénoms supplémentaires. Les moitiés limitent le travail avant la comparaison exacte, avec un coût de construction et un volume plus faibles que les suppressions symétriques. Aucune requête au modèle pour ces opérations structurées.

### Contrôle indépendant du nom

Les appariements ont été établis hors du moteur, sans consulter les noms, puis la fonction C# a été appliquée aux deux graphies normalisées. La [méthode d’évaluation britannique](https://www.gov.uk/government/publications/joined-up-data-in-government-the-future-of-data-linking-methods/quality-assessment-in-data-linkage) motive la distinction entre liens manqués et liens indus. Ici, l’objet évalué est la **proposition de vérifier deux fiches**. Une piste n’a aucun pouvoir de fusion.

Les exports de l’[Assemblée nationale](https://data.assemblee-nationale.fr/) et du [Sénat](https://data.senat.fr/), comparés aux fichiers du Répertoire national des élus pour les [députés](https://www.data.gouv.fr/api/1/datasets/r/1ac42ff4-1336-44f8-a221-832039dbc142) et les [sénateurs](https://www.data.gouv.fr/api/1/datasets/r/b78f8945-509f-4609-a4a7-3048b8370479), donnent 886 paires de référence.

- Assemblée, 551 paires sur 574. Même naissance, même département et même circonscription.
- Sénat, 335 paires sur 348. Même naissance et même date de début de mandat. Les codes internes du Sénat ne servent pas à comparer les départements.
- Unicité de la clé de contrôle de chaque côté, département renseigné et mandat courant. Les 36 entrées sans alignement unique sont écartées de l’évaluation. Les 414 904 autres paires de ces cohortes, au sein de chaque chambre et avec des dates de naissance différentes, servent de témoins négatifs. Ces clés sont propres au protocole de mesure et n’entrent pas dans l’application.

| Comparaison par le nom seul | Pistes sur 886 | Manquées | Rappel | Faux positifs sur 414 904 | Précision sur ce panel |
| --- | ---: | ---: | ---: | ---: | ---: |
| Égalité normalisée | 872 | 14 | 98,42 % | 0 | 100 % |
| Règle retenue | 877 | 9 | 98,98 % | 0 | 100 % |

Quatre termes intermédiaires et une séparation expliquent les cinq gains. Le même contrôle sur 18 couples de graphies d’usage d’un même matricule sénatorial retrouve 9 égalités et 1 terme intermédiaire. Huit variantes restent sans piste. Les changements de nom ne sont pas déductibles d’une simple coquille.

Les 64 001 lignes du [fichier intercommunal](https://www.data.gouv.fr/api/1/datasets/r/41d95d7d-b172-4636-ac44-32656367cdc7) avec date donnent un indicateur externe de fréquence. On prend le maximum, entre les deux graphies, du nombre de dates distinctes par nom complet. Sur 661 paires sans occurrence, le résultat passe de 651 à 654. Sur 218 avec une seule date observée, il passe de 214 à 216. Les 7 paires dont une graphie possède plusieurs dates sont déjà exactes. Cet effectif est trop faible pour généraliser aux noms courants.

#### Épreuve sur les homonymes et les coquilles

Sur 34 845 lignes de [maires](https://www.data.gouv.fr/api/1/datasets/r/2876a346-d50c-4911-934e-19ee07b0e503) avec date, les noms complets et dates distinctes fournissent le jeu de réglage. Parmi 2 261 paires proches de dates différentes, une édition sans contrainte proposait 1 174 fausses pistes de coquille. Les interversions seules en donnent 8 et retrouvent 8 408 des 33 976 altérations artificielles. L’ajout des mots longs porte ces chiffres à 83 et 14 321. Ces altérations mesurent la sensibilité de la règle, sans simuler une fréquence réelle des fautes.

Jeu réservé après réglage, sans aucun nom normalisé du fichier des maires. Il reste 33 006 couples distincts de nom et de date dans le fichier intercommunal, soit 32 780 noms. Les témoins difficiles ont des dates différentes. Pour les graphies voisines, on rassemble les paires ayant les mêmes éléments triés, les mêmes extrémités, ou une forme compacte commune après suppression d’au plus un caractère de chaque côté.

| Témoins réservés | Paires | Fausses pistes par égalité | Fausses pistes avec variantes | Abstentions de la règle retenue |
| --- | ---: | ---: | ---: | ---: |
| Homonymes exacts | 248 | 248 | 248 | 0 |
| Noms distincts mais proches | 772 | 0 | 112 | 660 |

Les 112 fausses pistes comportent 57 coquilles, 50 ajouts et 5 inversions. En réunissant volontairement ces deux groupes difficiles avec les 886 paires positives, la précision des propositions passe de 77,86 % à **70,90 %** (877 sur 1 237), pour cinq liens potentiels retrouvés. Ce mélange artificiel ne mesure pas la précision en production. Sur 32 505 altérations de ces noms réservés (graine 5288, suppression, transposition adjacente, insertion ou substitution), 13 988 sont reconnues, soit 43,03 %. Les 18 517 autres restent sans piste. Le test explique le choix de garder l’avertissement d’homonymie et d’exiger des preuves indépendantes. Les dates ont servi à construire les témoins, leur réutilisation comme filtre dans cette mesure serait circulaire.

Préfixes SHA-256 des fichiers contrôlés, dans l’ordre Sénat, Assemblée courante, archives de l’Assemblée, RNE sénateurs, députés, maires et intercommunalités. `748fc16b83d464`, `04e95127fe54aa`, `e1b2b373f0583d`, `661e373548d25b`, `121e85f54abea2`, `5e58fa18f80b82` et `64293fc437fdd1`.

### Ce que les imports et les lectures ont vérifié

La date structurée est liée à une observation de personne dans `ingestion.person_birth_date`, avec sa précision (année, mois ou jour) et le repère du champ. L’observation donne le document et sa révision. Une absence n’invente aucune valeur. La date reste en interne, en dehors du JSON générique des observations, des identifiants, des pistes et des preuves publiques. Une pièce historique réadmise retrouve la date de l’observation d’origine. Un retrait supprime la valeur correspondante. Ces limites tiennent compte des [recommandations de la CNIL aux réutilisateurs](https://www.cnil.fr/sites/default/files/2024-06/recommandations_reutilisateurs_donnees_publiees_sur_internet.pdf#page=33).

**Quatre imports réels, hors archive V.** Sur 8 447 observations de personnes, 6 343 ont une naissance au jour avec un repère distinct dans chaque fichier. Elles se répartissent entre l’Assemblée courante (658 sur 2 762), ses archives (1 921), le Sénat (2 015) et les conseillers régionaux (1 749). Les 2 104 mentions de collaborateurs ne fournissent aucune date. Les deux ordres d’intégration donnent les mêmes 8 447 résultats après exclusion des numéros techniques d’observation. On compte 830 dossiers avec pistes, 7 617 en attente et 448 liens déjà justifiés par inscription au registre. Après reprise du schéma et nouvel audit de 17 pages, les mêmes résultats sont conservés.

- Sur les 818 paires de même nom et même jour, 448 ont cette preuve de registre et 370 restent des pistes. Les 110 paires privées d’au moins une date restent comparables. Les 9 incompatibilités, dont 2 internes à un producteur, ne donnent aucune piste.
- Un contrôle par adaptateur sur la fiche, les pistes, l’identité, le graphe, la recherche, l’annuaire et la pièce donne 28 lectures HTTP 200 sans champ de naissance ni valeur de la date recherchée. Une pièce source publique peut elle-même mentionner la date.
- Retrait réel sur une copie de contrôle, avec deux instances et Redis chaud. Les dates passent de 6 343 à 6 342. Une variante entre une archive parlementaire et le répertoire régional disparaît de la fiche et de l’annuaire en moins de 4 s, la preuve passe à 404, puis ces résultats persistent après reconstruction. Aucun appel IA.
- Lors du premier chargement, deux projections ont échoué pendant une saturation du stockage temporaire et ont nécessité une reprise ciblée. Le second ordre a abouti en première passe avec une limite de fichiers temporaires de 160 Mio. La cause précise du volume intermédiaire reste à reproduire aux lots 18.08-62 et 19.

**Stock historique V.** Aucune date rétroattribuée à une édition sans le champ enregistré. Le balayage par le worker a couvert les 90 527 identités en 535,9 s. Il retrouve 54 094 dossiers avec pistes, dont 669 sans aucune égalité, 28 579 en attente, 3 996 inactifs et 3 858 au-dessus du seuil. Le précédent contrôle d’égalité donnait 53 425 dossiers avec pistes. Les 1 974 décisions, 1 140 paires confirmées, 1 143 premières preuves, 2 688 transitions et 24 retraits gardent leurs empreintes. **Aucune fusion issue du nom seul.**

Dix paires ont été contrôlées dans les deux sens, une par famille de ressemblance chez le même producteur et une entre producteurs. Les 120 lectures HTTP 200 vérifient les pistes réciproques, les fiches, les liens d’identité, la recherche, les racines distinctes du graphe et les empreintes, URL et repères des 20 pièces. Chrome à 390 et 1 280 pixels montre 17 lignes dont 5 groupes et 24 liens, puis le suivi d’une piste de coquille vers les deux fiches et la pièce. Sur une copie de travail, le retrait d’une observation régionale réduit de deux à une les pistes d’une autre fiche. La pièce devient inaccessible sur les deux instances avant l’expiration de Redis et reste inaccessible après reconstruction.

Sur V, lectures de 24 et 100 fiches en 1,62 s et 1,16 s, puis 121 et 9 ms avec `Age: 0` sur l’autre instance et contenu identique. Le maximum des 120 lectures du contrôle est de 11,59 s. Un essai sur base neuve a rendu 500 sur une pièce avec annulation SQL, puis le même scénario a réussi sans modification. Ce point reste à qualifier en charge au §19.

**Scénarios contrôlés.** Les tests font passer les mêmes propriétés dans des adaptateurs de test CSV et JSON, y compris un troisième flux après retrait, avec une autre clé locale et la même graphie altérée. Ils vérifient le maintien des cinq catégories de pistes, le changement de justificatif, la correction d’une date, le réexamen des observations conservées, les exclusions, la non-transitivité, le retrait et la reconstruction. L’essai des nouvelles dénominations de producteurs complète les imports réels.
