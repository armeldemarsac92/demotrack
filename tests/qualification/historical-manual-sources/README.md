# Dossiers documentaires sélectionnés manuellement

Ce dossier conserve les manifestes, les sélections et les vérifications utilisés pour qualifier les sources historiques `biographies`, `documented-transitions` et `wikidata`. Les fichiers C# sont conservés comme références de qualification hors des projets exécutables. Les deux QID Wikidata ont été sélectionnés à la main. Le catalogue des transitions et les dossiers de cabinet décrivent des pièces choisies pour des cas précis. Les trois manifestes biographiques décrivent des notices ou des corroborations nommément sélectionnées.

Les imports déjà acceptés conservent leurs référentiels, pièces, localisateurs et retraits dans PostgreSQL. `rebuild <source>` rejoue ces lots depuis le journal, selon les règles de publication et de retrait existantes. Wikidata reste en revue interne, sous réserve de la visibilité de la notice officielle correspondante.

Les deux collectes biographiques actives parcourent le [répertoire de la Transition écologique](https://www.ecologie.gouv.fr/ministres) et le [flux de nominations de Bercy](https://presse.economie.gouv.fr/search/nomination/feed/rss2/). La vérification BODACC des mandats issus des déclarations continue par la file d’enrichissement.
