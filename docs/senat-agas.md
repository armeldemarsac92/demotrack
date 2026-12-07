# Collaborateurs parlementaires du Sénat

Le quadrillage des deux PDF AGAS détermine les lignes et les cellules fusionnées. Chaque page fournit sa première cellule, son numéro et sa date d’édition. L’import compare les listes par employeur et par ordre alphabétique. Elles doivent porter la même date et contenir les mêmes couples employeur et collaborateur avec exactement le même nombre d’occurrences. L’astérisque d’annotation est écarté de la comparaison. [Liste par employeur](https://www.senat.fr/pubagas/liste_senateurs_collaborateurs.pdf) · [Liste alphabétique](https://www.senat.fr/pubagas/liste_collaborateurs_senateurs2.pdf)

Le rattachement demeure une candidature interne. Le libellé de l’employeur, hors civilité, doit correspondre à un nom complet unique dans le trombinoscope et dans l’export SQL. Les sources doivent désigner le même matricule `senmat`, avec un mandat sénatorial qui couvre la date de l’édition. La comparaison conserve les accents et harmonise la casse, les espaces et les apostrophes. Chaque candidature garde les localisateurs de l’option, de l’acteur et du mandat. Les autres lignes restent sans candidature. [Trombinoscope](https://www.senat.fr/trombinoaga/) · [Données sénateurs](https://data.senat.fr/les-senateurs/)

Une ligne atteste une mention à la date d’édition. Les dates contractuelles et l’identité individuelle du collaborateur restent indéterminées. Les occurrences d’un même nom gardent chacune leur localisateur. La réutilisation publique du PDF AGAS demande une vérification juridique propre à ce document. [Licence des données de data.senat.fr](https://data.senat.fr/licence/)

## Qualification interne

Importer d’abord le référentiel des mandats du Sénat et attendre sa projection. La collecte AGAS confronte les PDF à la version exacte du référentiel SQL publiée dans PostgreSQL. Une édition sénatoriale différente doit être importée et projetée avant d’accepter ses nouvelles mentions.

```sh
rtk docker compose exec backend dotnet Demotrack.dll import senat
rtk docker compose exec backend dotnet Demotrack.dll collection-status
rtk docker compose exec backend dotnet Demotrack.dll import senat-agas
```

La vue interne `ingestion.current_senat_agas_candidate` conserve le libellé et les références d’une mention vérifiée. Le remplacement de son édition et le retrait effacent les libellés visés en conservant les références nécessaires au registre de retrait. Les documents originaux sont lus en mémoire. Les résultats restent hors des lectures publiques et des exports.

```sh
printf '%s\n' '<cle-mention>' | rtk proxy docker compose exec -T backend dotnet Demotrack.dll withdraw senat-agas observation
rtk docker compose exec backend dotnet Demotrack.dll rebuild senat-agas
```

L’édition officielle du 6 décembre 2026 contenait 915 lignes concordantes. Sur PostgreSQL, 738 ont été rattachées à un mandat précis. Les 177 autres figurent seulement dans le bilan. Le test a retiré un libellé et en a retrouvé exactement 737 après reconstruction. [Qualification PostgreSQL](refonte-postgresql.md#collaborations-parlementaires)
