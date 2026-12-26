SET client_encoding = 'UTF8';
COPY sortquestion (sorquecod, sorquelib, sorquenumtri) FROM stdin;
80	Retirée (rappelée répondue)	8
0	En cours	1
10	Réponse reçue	2
20	Transformée (QE en QOSD)	3
30	Transformée (autres)	4
50	Retirée	5
60	Retirée (décès)	6
70	Retirée (fin de mandat)	7
100	Caduque	9
200	Directe	10
\.
COPY tam_questions (id, sorquecod, matricule, natquecod, legislature, etaquecod, uuid, numero, reference, titre, version, datecloture, delaijours, nom, prenom, nomtechnique, codequalite, cirnum, circonscription, groupe, rubrique, datejodepot, mindepotid, mindepotlib, datejotran, mintranid, mintranlib, minreplib1, minrepid1, delaijoursrep1, datejorep1, datesynctam, natqueord, repub, uuidtransori, dattransori, uuidtrans, dattrans, uuidquerappelee, refquerappelee, daterappel, txtque, themes, renvoi1, renvoi2, renvoi3, datesignal, pagejodepot, pageerr, dateerr, ratgrp, thecrible, txterrque, tranisreattr, compub, dateseance, rang, caduque_redeposee, datewww, datetraitementwww) FROM stdin;
297378	100	01060R	QE	14	100	-2c0be305:14bfd224f1b:-1cb1	15231	SEQ150315231	Nominations discrétionnaires de préfets en mission de service public	1	2017-06-30 00:00:00	840	Masson	Jean Louis	MASSON JEANLOUIS	M.	570	Moselle	NI	Préfets et sous-préfets	2015-03-12 00:00:00	636	Intérieur	2017-06-23 00:00:00	749	Intérieur	\N	\N	\N	\N	\N	6	5	\N	\N	\N	\N	\N	\N	\N	\N	#16#22#	Question caduque redéposée	\N	\N	\N	539	\N	\N	\N	\N		N		\N	\N	\N	\N	2026-11-18 11:54:23.176626
295573	10	04033B	QE	14	100	ecc1742:14b0e3b6f1f:3e0	14640	SEQ150114640	Formation des bénévoles des associations d'accompagnement et de soins palliatifs	1	2015-12-17 00:00:00	322	Retailleau	Bruno	RETAILLEAU BRUNO	M.	850	Vendée	UMP	Soins palliatifs	2015-01-29 00:00:00	614	Affaires sociales, santé et droits des femmes	\N	\N	\N	Affaires sociales, santé et droits des femmes	614	322	2015-12-17 00:00:00	\N	6	5	\N	\N	\N	\N	\N	\N	\N	\N	#23#25#	Bénévolat	\N	\N	\N	178	\N	\N	\N	\N		N		\N	\N	\N	\N	2026-11-18 11:54:23.176626
298283	100	04033B	QE	14	100	-3d89d714:14c56ca7817:-7e4d	15573	SEQ150415573	Protection sociale des retraités de l'artisanat et du commerce	1	2017-06-30 00:00:00	820	Retailleau	Bruno	RETAILLEAU BRUNO	M.	850	Vendée	UMP	Retraités	2015-04-02 00:00:00	614	Affaires sociales, santé et droits des femmes	2017-06-23 00:00:00	755	Solidarités et santé	\N	\N	\N	\N	\N	6	5	\N	\N	\N	\N	\N	\N	\N	\N	#20#25#	Commerce et artisanat	\N	\N	\N	725	\N	\N	\N	\N		N		\N	\N	\N	\N	2026-11-18 11:54:23.176626
\.
