# AGENTS.md · Demotrack

Ce fichier remplace l'ancien GOAL, `docs/suivi-demotrack-v2.md` et la matrice de parité. En cas de conflit avec un autre document du dépôt, c'est lui qui s'applique.

## But

Un citoyen ou un journaliste retrouve qui a exercé quelle fonction publique, où et quand, avec quels employeurs privés, et ouvre la pièce qui l'atteste.

Parcours à servir, par priorité :

1. Chercher une personne et lire toute sa carrière sur une seule fiche.
2. Chercher un organisme et voir qui y a exercé, et quand.
3. Lister les passages entre public et privé, et entre cabinet et lobbying.
4. Ouvrir la pièce d'un fait, à l'endroit cité.
5. Voir les intérêts déclarés, les votes, les amendements, les questions et la présence d'un élu, ses candidatures, ses comptes de campagne et le patrimoine que la loi rend public.
6. Voir les marchés, les subventions, les activités de lobbying, les comptes, les actionnaires et les contrôles d'un organisme.
7. Voir les employeurs communs à plusieurs personnes.
8. Trouver le chemin entre deux fiches, et ce qu'elles ont en commun, à travers toutes les données lues.
9. Voir qui a rencontré ou entendu qui, et sur quel sujet.

Un travail qui ne fait progresser aucun de ces parcours ne se fait pas.

## Organiser le travail

Tout le travail passe par le projet GitHub « Demotrack ». Aucun plan, journal ou suivi dans un fichier du dépôt. Ce qui n'a ni ticket ni issue ne se fait pas.

| Objet | Rôle |
| --- | --- |
| #310 | Le plan. La partie « Où on en est » est tenue par la surveillance : ne pas la modifier. |
| Jalon | Une étape. |
| Epic | Un résultat et ses critères. Elle regroupe des tickets. |
| Ticket | Un travail prévu. Un ticket, une branche, une PR. |
| Issue `dérive` | Un écart avec ce fichier ou avec un ticket, relevé par la surveillance. |
| Issue `bug` | Un problème réel constaté hors du ticket en cours. |

La surveillance est une tâche planifiée qui contrôle le travail plusieurs fois par jour.

**Choisir.** Une issue `dérive`, puis une issue `bug`, puis le premier ticket non bloqué de l'étape, dans l'ordre des codes. Ignorer ce qu'une PR ouverte cite déjà, sauf si elle dort depuis 24 heures : la reprendre.

**Faire.** Ouvrir tout de suite une PR brouillon avec `Closes #<numéro>`. Elle réserve le ticket et met le tableau à jour. Faire ce que le ticket demande, rien de plus.

**Prouver.** Dans la PR, une preuve par case de « Terminé quand » : commande et sortie, test ou capture. Cocher ensuite les cases dans le ticket.

**Signaler.**

- Problème réel hors du ticket : une issue `bug` avec sa preuve, rattachée à l'epic et au jalon. Ne pas le corriger dans la PR en cours.
- Ticket faux, trop gros ou ambigu, ou trois essais sans progrès : l'expliquer en commentaire, ajouter `question`, passer au suivant. La surveillance le corrige, le découpe ou tranche. Elle ne transmet à Armel que ce qui l'engage : but, seuil, nouvelle source envoyée au LLM, cadre juridique, mise en ligne, compte ou clé.
- Ticket `pour: Armel` : ne pas le traiter. Il ne retarde que les tickets qui en dépendent.
- Ticket `à valider` : ne pas le développer.

**Fermer.** Une PR fusionnée ferme son ticket. La surveillance ferme les epics et les jalons, après contrôle.

## Architecture

Un programme .NET, PostgreSQL, un site Next.js. Tout est recalculé chaque nuit, puis publié d'un bloc.

| Étape | Ce qu'elle fait |
| --- | --- |
| Collecter | Télécharge chaque source, garde le fichier, sa date et son empreinte. Contenu inchangé : rien à relire. |
| Lire | Transforme le fichier en mentions de personnes, mentions d'organismes et faits datés, chacun avec son repère. |
| Rapprocher | Fonction pure en C#. Reçoit toutes les mentions, rend pour chacune une fiche, un score et des raisons. |
| Construire | Écrit fiches, épisodes, preuves, liens et index de recherche dans un schéma neuf. |
| Publier | Contrôle les mesures, puis renomme le schéma dans une transaction. En cas d'échec, la version de la veille reste en ligne. |

- Commandes : `fetch [source]`, `build`, `withdraw <source> <clé> <motif>`, `override <réunir|séparer> <mention> <mention> <motif>`, `serve`. `serve` héberge l'API et le minuteur nocturne.
- Un verrou consultatif PostgreSQL interdit deux calculs simultanés.
- Une source en échec garde ses données de la veille et n'arrête pas les autres.
- Quand un lecteur change, augmenter sa version : ses lignes sont effacées et ses fichiers conservés sont relus.
- Recherche : PostgreSQL. Chemin entre deux fiches : parcours en largeur sur `edge`, quatre niveaux au plus. `edge` relie aussi deux fiches qui partagent une activité. Une source nouvelle est parcourue sans changer le moteur.
- Le nouveau cœur vit dans `backend/Core`. Il ne référence ni `backend/Canonical` ni `backend/Graph` : ce qui est réutilisé y est copié.

### Tables

Conservées d'un calcul à l'autre :

- `document` : source, URL, empreinte, licence, dates.
- `person_mention`, `org_mention`, `claim` : ce que dit une pièce. Clé `(source, record_key, content_hash)`, avec `first_seen` et `last_seen`. Un `claim` est une fonction exercée, une relation entre organismes ou un changement de nom.
- `activity` : un objet public daté. Scrutin, dossier, amendement, question, réunion, audition, rendez-vous, marché, action de lobbying, avis, décret de déport. Colonnes communes (type, titre, dates, état, montant, activité parente), détails en JSON.
- `participation` : qui y prend part, personne ou organisme, avec un rôle (votant, auteur, cosignataire, présent, entendu, acheteur, titulaire, client) et une valeur.
- `llm_answer` : clé `(input_sha256, prompt_version, model)`, réponse, coût, état du lot.
- `override` : fusion imposée ou interdite, auteur, motif, date.
- `withdrawal` : source, clé, motif, date.
- `build` : une ligne par calcul, avec ses mesures.

Reconstruites à chaque calcul : `person`, `person_member`, `person_redirect`, `org`, `org_member`, `org_redirect`, `episode`, `episode_evidence`, `edge`, `role_held`, `passage`, `search_entry`.

Ajouter une source, c'est ajouter un connecteur et des types. Jamais une table.

Une fiche garde l'identifiant de la fiche de la veille avec laquelle elle partage le plus de mentions (à égalité, le plus petit). Les autres identifiants vont dans `person_redirect` ou `org_redirect`.

Un épisode réunit les faits d'une fiche qui ont le même organisme et la même fonction normalisée, sauf si leurs dates se contredisent. Dans le doute, écrire deux épisodes.

## Règles permanentes

1. Chaque fait publié renvoie à une pièce : URL, empreinte, repère, extrait.
2. Aucune date inventée. Garder la valeur brute et sa précision.
3. Une ligne absente d'une nouvelle édition ne termine pas le fait. Seule une fin attestée le termine. Exception : une déclaration de patrimoine ou une sanction que sa source retire disparaît du site au calcul suivant.
4. Un rapprochement est publié avec son niveau et ses raisons. Il n'attend pas une seconde preuve indépendante. À partir de 0,90, un rapprochement probable est publié : le site le marque « Probable » et dit pourquoi (choix d'Armel du 24 décembre 2026, #340).
5. Le rapprochement ne connaît pas le nom des sources. Il reçoit des attributs et des identifiants avec leur autorité.
6. La date de naissance sert au calcul et n'est jamais publiée. Coordonnées privées et proches sont hors périmètre. Le patrimoine n'est lu que pour le président, les membres du Gouvernement et les candidats à la présidentielle, parce que la loi le rend public.
7. Un retrait supprime tout de suite en ligne les preuves de la clé, puis les épisodes et liens restés sans preuve. Les calculs suivants écartent cette clé.
8. Seules les données sous licence ouverte sont lues (Licence ouverte, CC0 ou CC BY), sans clé d'accès, sans compte et sans accord à demander. La licence est citée avec la source. L'envoi d'une source au LLM demande en plus l'accord daté d'Armel.
9. Pas de mise en ligne publique avant la validation juridique prévue dans `docs/exploitation.md`.
10. Mêmes entrées, mêmes sorties. Deux calculs de suite donnent le même résultat.

## Rapprocher les personnes

Exemple exécutable, sur population fictive : `docs/prototype-rapprochement.mjs`.

1. **Normaliser** : casse, accents, tirets, particules, nom d'usage. Lire aussi le format « M. Giraud (Pierre, Laurent) ».
2. **Liens certains** : même identifiant de personne pour une même autorité. Même nom dans le texte officiel que cite l'annuaire DILA (`texte_reference`). Lien `uri_hatvp` de l'Assemblée. Même nom, même fonction d'au moins trois mots et même jour d'effet dans deux pièces différentes, sauf si l'une cite deux personnes de ce nom (accord d'Armel du 29 décembre 2026, #782). Même nom dans un décret qui forme le Gouvernement, signé le jour où l'Assemblée fait commencer la fonction : cette date est juste dans 37 cas sur 39 depuis 2017, et ce lien réunit 98,5 % des ministres et de leur décret, contre 59 % sans lui. Même nom complet que le signataire d'un amendement au Parlement européen : aucun des 1 281 eurodéputés élus depuis 2019, tous pays compris, ne porte le nom d'un autre.
3. **Fusions interdites** : dates de naissance incompatibles, deux identifiants de personne différents pour une même autorité, `override`. Sans lien certain, aussi plus de 60 ans entre deux faits. Un numéro d'article, de ligne ou de déclaration n'est pas un identifiant de personne.
4. **Comparer** les mentions de même patronyme et même premier prénom. Ajouter ensuite les noms composés, les particules et une coquille.
5. **Score d'une paire** = `-ln(N × f)` + indices.
   - `N` = nombre de noms distincts dans la base × 1,03.
   - `f` = fréquence du nom complet, comptée en personnes distinctes (nom et naissance) dans le Répertoire national des élus. Pour un nom absent, multiplier la fréquence du prénom par celle du patronyme.

| Indice | Accord | Désaccord |
| --- | --- | --- |
| Corps ou grade | +2,4 | −1,6 |
| Ministère (préfixe du NOR) ou tutelle | +2,4 | −0,7 |
| Même organisme | +3 | 0 |
| Mot commun aux fonctions ou aux organismes | `ln(0,05 / part des mentions qui portent le mot le plus rare)`, de 0 à +4, moins le poids déjà donné par le corps et l'organisme | 0 |
| Nom composé qui partage un composant, au lieu du même nom | −2,0 | |
| Une lettre d'écart, au lieu du même nom | −7,4 | |
| Prénoms secondaires | +4 | −3 |
| Fonction précédente citée, égale à la fonction d'un autre acte | +6 | 0 |
| Civilité | 0 | −4 |
| Date de naissance | +9 | fusion interdite |

Une valeur absente vaut 0. Corps, ministère et date de naissance sont calculés sur les données réelles du 25 décembre 2026 (#365). Le mot commun est mesuré sur 151 034 paires d'une même personne et 25 209 paires d'homonymes du Journal officiel (#651). Les autres poids restent ceux de départ, faute de paires suffisantes ou d'effet favorable. Les recalculer sur les paires déjà liées par identifiant : `ln(m/u)`, où `m` est la fréquence d'accord chez une même personne et `u` chez deux personnes différentes. Un nouvel indice doit améliorer une mesure.

Exception faite une fois, dans #525, pour le corps, le ministère et la date de naissance : les paires liées par identifiant portaient trop peu de ministères (33 paires), et leur corps venait souvent du même acte. `m` a été compté sur les paires dont le nom, à lui seul, donne plus de 99,9 % de certitude, sans regarder les autres indices ni le regroupement. Ne pas l'étendre à un autre poids : le programme confirmerait ses propres choix.

Les deux poids des noms proches (#583, recomptés dans #611) viennent d'une autre mesure, car les identifiants relient trop peu de noms différents. `m` est compté entre deux sources (élus, Assemblée, HATVP) sur les paires de même prénom et de même date de naissance : 5 211 au même nom, 143 au nom composé, 4 à une lettre d'écart. `u` est compté dans le Répertoire national des élus, entre personnes de même prénom et de naissances différentes : 0,194 paire au nom composé et 1,26 à une lettre d'écart pour une paire au même nom. D'où `ln(143 / 5 211 / 0,194)` = −2,0 et `ln(4 / 5 211 / 1,26)` = −7,4. La date de naissance choisit ces paires, jamais la décision du programme.

6. **Regrouper** par lien moyen. Fusionner tant que le score moyen dépasse 2,2 (probabilité de 0,90) et qu'aucune fusion interdite n'est violée.
7. **Niveau** : `p = 1 / (1 + e^-score)`. Établi à partir de 0,99 ou avec un lien certain. Probable en dessous. Dans une fiche, le plus grand groupe relié par des liens certains sert de référence, à défaut la mention la plus ancienne. Toute autre mention porte le niveau de son score moyen avec le reste de la fiche.
8. **Homonyme possible** : entre 0,50 et 0,90, deux fiches et un renvoi de l'une à l'autre.

Ne jamais écrire une règle pour un scénario particulier. Un cas mal traité se corrige par un attribut mieux extrait, un poids ou un `override`.

## Rapprocher les organismes

- Rattacher chaque libellé à un référentiel : annuaire DILA pour l'État, SIRENE pour les personnes morales.
- Deux services qui partagent un SIREN restent deux fiches, rattachées à la même personne morale.
- Sans identifiant : candidats par similarité de nom, type et commune. Si plusieurs restent possibles, aucun n'est choisi : le nom reste « non identifié ». Le LLM ne sert pas à les départager (choix d'Armel du 26 décembre 2026, #640).
- Secteur : nature juridique SIRENE. À défaut, classement du libellé par le LLM (public, privé, associatif, international), au niveau « probable ».

## Lire le Journal officiel

- Lire tous les arrêtés, décrets et décisions qui portent une mesure nominative. Aucune liste fermée de fonctions. Garder les exclusions existantes (naturalisations, décorations, offices).
- Une seule passe Batch par article. Réponse JSON : civilité, prénoms, nom, qualité actuelle, mesure, fonction, organisme, lieu, date d'effet, fonction précédente.
- Une valeur absente du texte est effacée. Le reste de la ligne est conservé.
- Un seul point d'entrée reçoit un article et rend ce JSON. Le LLM doit pouvoir être remplacé sans toucher au reste.
- L'autorisation d'envoi vaut pour une source entière, jamais article par article.
- Toute inférence passe par Batch OpenAI. Aucun plafond de dépense (décision d'Armel du 25 décembre 2026) ; le coût de chaque réponse est enregistré.

## Mesures

Écrites dans `build` et rappelées dans chaque PR, avant et après.

| Mesure | Aujourd'hui | Seuil |
| --- | --- | --- |
| Fiches par nom distinct | 1,95 | ≤ 1,2 |
| Précision du rapprochement | non mesurée | ≥ 98 % |
| Employeurs déclarés à la HATVP au secteur connu | proche de 0 % | ≥ 90 % |
| Nominations retrouvées sur dix numéros du Journal officiel | non mesurée | ≥ 90 % |
| Textes cités par l'annuaire et reliés à leur acte | 54 sur 7 425 | ≥ 80 % |

- **Précision, mesure automatique** à chaque calcul : Répertoire national des élus complet, date de naissance masquée pendant le rapprochement. Même nom et même date : une personne. Dates différentes : deux personnes.
- **Précision, mesure manuelle** : 100 paires du Journal officiel au même nom, moitié noms rares, moitié noms courants, tirées sans regarder la décision du programme. L'agent les prépare avec les liens vers les pièces. Tous les contrôles sont confiés à Claude. Un vérificateur séparé tranche. Il ne voit pas la décision du programme, ne reprend pas ses critères et donne ses sources. Sans preuve concrète, il répond « impossible à dire ». Fichier dans `tests/golden/`. En attendant, la mesure automatique fait foi.

  Exception faite une fois, dans #577, le 25 décembre 2026 : Armel a tranché 7 paires et a demandé à Claude de trancher les 93 autres, avec des recherches en ligne et sans regarder la décision du programme. Le fichier dit qui a répondu. Une seule des 100 paires réunit deux personnes : cette mesure montre surtout le rappel. La mesure automatique continue de faire foi pour la précision.
- **Dix numéros** : compter à partir du texte officiel. Le seuil de 90 % vaut pour l'ensemble des lignes et pour la moyenne des dix numéros.

## Budget de complexité

- 25 tables au plus, toutes sources comprises. Aucune fonction, aucun déclencheur SQL. Aucune vue construite sur une autre vue.
- Le code qui rapproche, construit et publie se découpe par responsabilité : 180 caractères au plus par ligne, 80 lignes au plus par méthode. Aucun plafond sur le nombre de lignes : la modularité, les fonctionnalités et les principes SOLID priment (Armel, 29 décembre 2026).
- Un nouveau connecteur : un fichier, et un test sur un extrait réel de la source.
- Documentation : `README.md`, `AGENTS.md`, `BACKLOG.md` et les documents gardés plus bas. Aucun journal de qualification.

Dépasser une limite demande l'accord d'Armel avant d'écrire le code.

## Remarques et revues

Une remarque, humaine ou automatique, devient du code dans deux cas : elle est reproduite sur des données réelles, ou elle fait baisser une mesure. Sinon, une ligne dans `BACKLOG.md`.

Une issue `dérive` cite la règle enfreinte et sa preuve. Elle se traite en premier. Si elle est fausse, répondre avec la preuve du contraire et la fermer, sans rien coder.

Ne pas traiter : livraisons concurrentes, ordres inversés, rejeux, reprises partielles. Le recalcul complet les rend sans objet.

Avant chaque PR : `dotnet test tests/Demotrack.Tests`, puis `npm run typecheck`, `npm run lint` et `npm run build` dans `frontend`.

## Réutiliser

- `backend/Ingestion` : les connecteurs. `backend/Data` : leurs manifestes.
- `backend/Canonical/Observations.cs` et les correspondances de `backend/Canonical/*Observations.cs` : contrat d'entrée du nouveau cœur, réduit aux champs utiles.
- `RneRegionalCouncillorObservations.cs` : modèle pour lire le reste du Répertoire national des élus.
- `LunaBatches.cs`, `LunaResponses.cs`, `BusinessNumbers.cs`, `OrganizationNames.cs`, `PersonNameComparison.cs`, `Telemetry.cs`.
- Les pages et composants du site, sans la double lecture de l'ancienne et de la nouvelle API.

## Supprimer

Accord donné, après le tag `avant-refonte` et une fois le jalon 3 fermé :

- `backend/Graph`, `backend/Events`, `backend/Workers`, `backend/PublicApi.cs`, `backend/SearchExport.cs`.
- Le reste de `backend/Canonical`, dont toutes les migrations.
- Les écritures Neo4j des fichiers `backend/Ingestion/*Import.cs`. Garder leurs correspondances utiles, par exemple dans `HatvpImport.cs`.
- Les tests de ces parties.
- Neo4j, RabbitMQ, MassTransit et Redis.
- `docs/`, sauf `sources.md`, `catalogue-des-sources.md`, `prototype-rapprochement.mjs` et la partie juridique de `exploitation.md`.

## Ordre de travail

Chaque étape est un jalon GitHub. Passer à la suivante quand il ne reste que des tickets qui attendent Armel ou qui en dépendent. L'étape 4 attend en plus la fermeture du jalon 3. D'ici là, passer à la 5.

1. **Geler.** Tag `avant-refonte`, aucune PR sur l'ancien moteur.
2. **Nouveau cœur** sur l'annuaire DILA, la HATVP, l'Assemblée, le Sénat et les nominations que le connecteur JORF extrait déjà. Terminé quand les deux premières mesures sont au seuil et que deux calculs de suite sont identiques.
3. **Site** : parcours 1, 2 et 4. Terminé quand `docker compose up` affiche la nouvelle version.
4. **Supprimer** la liste ci-dessus. Terminé quand il reste trois conteneurs.
5. **Organismes et employeurs.** Terminé quand la mesure du secteur est au seuil et que les parcours 3 et 7 rendent des résultats.
6. **Journal officiel complet.** Terminé quand les deux dernières mesures sont au seuil.
7. **Sources actuelles restantes**, par leurs identifiants officiels. Terminé quand les parcours 5, 6 et 8 rendent des résultats.
8. **Ouverture au public.** Terminé quand le cadre juridique est validé et le site en ligne.
9. **Sources cibles** de la version finale, une à la fois, pour compléter les parcours 1, 2, 3, 5 et 9.
10. **Sources complémentaires**, acceptées par Armel le 26 décembre 2026, une à la fois. Terminé quand les parcours 5 et 6 rendent des résultats sur ces données.
