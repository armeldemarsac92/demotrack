# Vérification de la liste des dix numéros

Le 25 décembre 2026, à la demande d'Armel, un modèle de langage (Claude) a relu un échantillon de `nominations.csv` dans les textes officiels. Aucun humain ne l'a relu. La liste vient elle-même d'agents Claude : une erreur commune aux deux lectures ne se verrait pas.

- **Tirage** : par empreinte de l'identifiant. Trois articles de la liste par numéro, et un article par numéro que le tri retient et que la liste ignore. 40 articles.
- **Lecture** : un agent séparé a lu les 40 textes en entier. Il n'avait ni la liste ni les réponses de la lecture par lots. Il connaissait seulement ce qui compte et ne compte pas.
- **Comparaison** : 103 lignes de la liste, 103 retrouvées, avec la même mesure et la même fonction. L'agent a relevé 5 lignes de plus, tranchées d'après le texte dans le tableau.

**Lignes oubliées : 0. Lignes fausses : 0.** La liste n'est pas modifiée.

| Numéro | Article | Dans la liste | Relevé | Écart tranché |
| --- | --- | --- | --- | --- |
| 1991-05-17 | [JORFARTI000001737616](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000001737616) | 2 | 2 |  |
| 1991-05-17 | [JORFARTI000001932040](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000001932040) | 1 | 1 |  |
| 1991-05-17 | [JORFARTI000001544183](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000001544183) | 1 | 1 |  |
| 1991-05-17 | [JORFARTI000001543629](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000001543629) | 0 | 0 |  |
| 1995-05-19 | [JORFARTI000001941157](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000001941157) | 1 | 1 |  |
| 1995-05-19 | [JORFARTI000002329176](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000002329176) | 1 | 2 | « il est le correspondant du Médiateur » précise la même mission, sans seconde nomination |
| 1995-05-19 | [JORFARTI000002132270](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000002132270) | 1 | 1 |  |
| 1995-05-19 | [JORFARTI000001505045](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000001505045) | 0 | 0 |  |
| 2000-09-27 | [JORFARTI000001323944](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000001323944) | 1 | 1 |  |
| 2000-09-27 | [JORFARTI000001061029](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000001061029) | 9 | 9 |  |
| 2000-09-27 | [JORFARTI000001255019](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000001255019) | 9 | 9 |  |
| 2000-09-27 | [JORFARTI000002421488](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000002421488) | 0 | 0 |  |
| 2003-10-04 | [JORFARTI000002238206](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000002238206) | 1 | 1 |  |
| 2003-10-04 | [JORFARTI000002238207](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000002238207) | 1 | 1 |  |
| 2003-10-04 | [JORFARTI000002100917](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000002100917) | 1 | 1 |  |
| 2003-10-04 | [JORFARTI000002429845](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000002429845) | 0 | 0 |  |
| 2007-05-19 | [JORFARTI000001305494](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000001305494) | 10 | 10 |  |
| 2007-05-19 | [JORFARTI000002288783](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000002288783) | 5 | 5 |  |
| 2007-05-19 | [JORFARTI000002081173](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000002081173) | 1 | 1 |  |
| 2007-05-19 | [JORFARTI000001887412](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000001887412) | 0 | 0 |  |
| 2010-04-08 | [JORFARTI000022075518](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000022075518) | 3 | 3 |  |
| 2010-04-08 | [JORFARTI000022075536](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000022075536) | 1 | 1 |  |
| 2010-04-08 | [JORFARTI000022075546](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000022075546) | 1 | 1 |  |
| 2010-04-08 | [JORFARTI000022075411](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000022075411) | 0 | 0 |  |
| 2013-07-11 | [JORFARTI000027689236](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000027689236) | 9 | 9 |  |
| 2013-07-11 | [JORFARTI000027689216](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000027689216) | 1 | 1 |  |
| 2013-07-11 | [JORFARTI000027689214](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000027689214) | 4 | 4 |  |
| 2013-07-11 | [JORFARTI000027689499](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000027689499) | 0 | 0 |  |
| 2016-12-07 | [JORFARTI000033545012](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000033545012) | 17 | 17 |  |
| 2016-12-07 | [JORFARTI000033545686](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000033545686) | 14 | 14 |  |
| 2016-12-07 | [JORFARTI000033545630](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000033545630) | 1 | 1 |  |
| 2016-12-07 | [JORFARTI000033545385](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000033545385) | 0 | 0 |  |
| 2019-04-25 | [JORFARTI000038410264](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000038410264) | 1 | 1 |  |
| 2019-04-25 | [JORFARTI000038410268](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000038410268) | 1 | 1 |  |
| 2019-04-25 | [JORFARTI000038410270](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000038410270) | 1 | 1 |  |
| 2019-04-25 | [JORFARTI000038410306](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000038410306) | 0 | 3 | passage de grade « avec maintien dans leurs fonctions » : un grade seul ne compte pas |
| 2023-08-31 | [JORFARTI000048012040](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000048012040) | 2 | 2 |  |
| 2023-08-31 | [JORFARTI000048012055](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000048012055) | 1 | 1 |  |
| 2023-08-31 | [JORFARTI000048012013](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000048012013) | 1 | 1 |  |
| 2023-08-31 | [JORFARTI000048012021](https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000048012021) | 0 | 1 | article d'exécution : la nomination est dans l'article précédent du même décret, déjà dans la liste |
