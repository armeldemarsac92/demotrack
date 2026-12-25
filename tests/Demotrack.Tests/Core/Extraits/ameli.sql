--
-- PostgreSQL database dump
--

SET statement_timeout = 0;
SET client_encoding = 'LATIN1';
SET standard_conforming_strings = off;

COPY amd (id, subid, amdperid, motid, etaid, nomentid, sorid, avcid, avgid, irrid, txtid, opmid, ocmid, ideid, discomid, num, rev, typ, dis, obj, datdep, obs, ord, autext, subpos, mot, numabs, subidder, libgrp, alinea, accgou, colleg, typrectid, motposexa, irrlo1113valid, irrsaisiepar) FROM stdin;
1000612	\N	\N	3	9	19	1	\N	\N	\N	100025	\N	\N	\N	\N	COM-1	0	M	\N	\N	2010-11-24 14:51:29	En application de l'article 44, alinéa 5, du Règlement, cette motion est soumise au Sénat avant la discussion des articles.	1	N	0	\N	1	\N	\N	\N	N	N	\N	M	\N	\N
1044398	123893	\N	\N	9	5	A	F	F	\N	101676	\N	\N	\N	\N	186	0	A	\N	\N	2014-04-16 00:00:00	\N	2	N	0	\N	186	123893	\N	7	N	N	5	M	\N	\N
1212176	181564	\N	\N	7	7529	\N	\N	\N	\N	104941	\N	\N	\N	\N	II-45	0	A	\N	\N	2021-11-21 23:04:02	\N	7	N	0	\N	45	181564	\N	92	N	N	5	M	\N	\N
1313650	204650	\N	\N	7	6961	\N	\N	\N	\N	106870	\N	\N	\N	134598	52	0	A	\N	\N	2026-01-14 08:43:15	\N	10	N	0	\N	52	204650	\N	10	N	N	5	M	\N	\N
1311770	203607	\N	\N	7	7532	\N	\N	\N	\N	106709	\N	\N	123179	134181	II-2213	0	A	\N	\N	2025-12-09 10:27:20	\N	7	N	0	\N	2213	203607	\N	\N	N	N	5	M	\N	\N
1312376	203607	\N	\N	9	7532	N	\N	\N	\N	106709	\N	\N	123179	134181	II-2213	3	A	\N	\N	2025-12-11 00:00:00	La présente rectification porte sur la liste des signataires.	12	N	0	\N	2213	203607	\N	\N	N	N	1	M	\N	\N
1312241	203607	\N	\N	7	7532	\N	\N	\N	\N	106709	\N	\N	123179	134181	II-2213	1	A	\N	\N	2025-12-10 19:43:24	La présente rectification porte sur la liste des signataires.	7	N	0	\N	2213	203607	\N	\N	N	N	1	M	\N	\N
1312323	203607	\N	\N	7	7532	\N	\N	\N	\N	106709	\N	\N	123179	134181	II-2213	2	A	\N	\N	2025-12-11 10:54:59	La présente rectification porte sur la liste des signataires.	7	N	0	\N	2213	203607	\N	\N	N	N	1	M	\N	\N
1314306	\N	\N	\N	8	0	\N	\N	\N	\N	106870	\N	\N	\N	\N	52	1	A	\N	\N	2026-01-19 17:41:50	\N	8	N	0	\N	52	\N	\N	0	N	N	5	M	\N	\N
72822	35911	\N	\N	9	3055	R	R	D	\N	1665	\N	\N	\N	\N	194	0	A	\N	\N	2009-01-07 12:35:33	\N	8	N	20	\N	194	35911	\N	\N	N	N	\N	M	\N	\N
\.

COPY amdsen (amdid, senid, rng, qua, nomuse, prenomuse, hom, grpid) FROM stdin;
1000612	189	0	M.	GÉLARD	Patrice	N	1006
72822	1393	0	M.	RETAILLEAU	Bruno	N	6592
1312376	7532	0	Mme	BELLUROT	Nadine	N	6592
1312376	1505	1	M.	POINTEREAU	Rémy	N	6592
1312376	7582	2	Mme	DUMONT	Françoise	N	6592
1312376	7530	3	M.	BELIN	Bruno	N	6592
1312376	5665	4	Mme	GRUNY	Pascale	N	6592
1312376	5706	5	M.	LEMOYNE	Jean-Baptiste	N	7001
\.

COPY sen_ameli (entid, grpid, comid, comspcid, mat, qua, nomuse, prenomuse, nomtec, hom, app, ratt, nomusemin, senfem) FROM stdin;
189	1006	19	\N	95034F	M.	GÉLARD	Patrice	GELARD	N	N	N	Gélard	N
1393	6592	17	\N	04033B	M.	RETAILLEAU	Bruno	RETAILLEAU BRUNO	N	N	N	Retailleau	N
1505	6592	6624	8253	05012A	M.	POINTEREAU	Rémy	POINTEREAU RÉMY	N	N	N	Pointereau	N
5665	6592	20	8253	14026U	Mme	GRUNY	Pascale	GRUNY_PASCALE	N	N	N	Gruny	N
5706	7001	18	\N	14037X	M.	LEMOYNE	Jean-Baptiste	LEMOYNE_Jean_Baptiste	N	N	N	Lemoyne	N
6961	8769	20	\N	19569H	M.	HENNO	Olivier	HENNO_OLIVIER	N	N	N	Henno	N
7529	9	3391	\N	20018V	M.	MICHAU	Jean-Jacques	MICHAU_JEAN_JACQUES	N	N	N	Michau	N
7530	6592	18	\N	20024T	M.	BELIN	Bruno	BELIN_BRUNO	N	N	O	Belin	N
7532	6592	19	8674	20022R	Mme	BELLUROT	Nadine	BELLUROT_NADINE	N	O	N	Bellurot	O
7582	6592	19	8253	20074E	Mme	DUMONT	Françoise	DUMONT_FRANCOISE	N	N	N	Dumont	O
\.

COPY ses (id, typid, ann, lil) FROM stdin;
35	1	2013	2013-2014
20	1	2008	2008-2009
25	1	2010	2010-2011
59	1	2021	2021-2022
67	1	2025	2025-2026
\.

COPY sor (id, lib, cod, typ) FROM stdin;
A	Adopté	A	S
R	Retiré	R	S
J	Rejeté	RJS	S
K	Rejeté - vote unique	RJB	S
N	Non soutenu	N	S
S	Tombé	S	S
B	Adopté - vote unique	AB	S
1	Adopté	A	C
2	Adopté avec modification	AM	C
3	Rejeté	RJ	C
4	Retiré	RET	C
5	Satisfait ou sans objet	SO	C
6	 	NE	C
\.

COPY sub (id, txtid, merid, typid, lic, lib, pos, sig, posder, prires, dupl, subamd, sorid, txtidder, style, islec, comdelid) FROM stdin;
35911	1665	\N	4	Article 27	Article 27	45	AMELI_SUB_4_1229952074265_1165	48	0	N	O	\N	1665	AUCUN	N	\N
123893	101676	\N	4	Article 5	Article 5	11	AMELI_SUB_4_1397123521020_150	11	\N	N	O	\N	101676	AUCUN	N	\N
181564	104941	\N	4	Article 47	Article 47	205	AMELI_SUB_4__Article_47	205	\N	N	O	\N	104941	AUCUN	N	\N
203607	106709	203606	7	État B	État B	57	AMELI_SUB_7__État_B	57	\N	N	O	\N	106709	AUCUN	N	\N
204650	106870	\N	4	Article 18	Article 18	26	AMELI_SUB_4__Article_18	28	\N	N	O	2	106870	AUCUN	N	\N
\.

COPY txt_ameli (id, natid, lecid, sesinsid, sesdepid, fbuid, num, "int", inl, datdep, urg, dis, secdel, loifin, loifinpar, txtamd, datado, numado, txtexa, pubdellim, numabs, libdelim, libcplnat, doslegsignet, proacc, txttyp, ordsnddelib, txtetaid, fusderid, fusder, fusderord, fusdertyp) FROM stdin;
100025	8	1	25	25	\N	58	Représentation par le Sénat des collectivités territoriales	tendant à renforcer la fonction de représentation par le Sénat des collectivités territoriales de la République	2010-10-21 00:00:00	N	O	N	N	0	N	2010-11-24 00:00:00	58	O	\N	58	\N	\N	ppl10-058	N	C	\N	0	\N	N	0	\N
1665	1	1	20	20	\N	145	Audiovisuel public - Communication audiovisuelle	relatif à la communication audiovisuelle et au nouveau service public de la télévision	2008-12-17 00:00:00	O	O	N	N	0	N	2009-01-16 00:00:00	38	O	\N	145	\N	\N	pjl08-145	N	S	\N	0	\N	N	0	\N
101676	1	1	35	35	\N	441	Artisanat, commerce et très petites entreprises	relatif à l'artisanat, au commerce et aux très petites entreprises	2014-04-09 00:00:00	N	O	N	N	0	N	2014-04-17 00:00:00	100	O	2014-04-14 12:00:00	441	\N	\N	pjl13-376	O	S	\N	10	\N	N	0	\N
104941	1	1	59	59	100539	162	Projet de loi de finances pour 2022	de finances pour 2022	2021-11-18 00:00:00	N	O	N	O	2	N	2021-11-23 00:00:00	40	O	2021-11-26 11:00:00	162	\N	\N	pjlf2022	N	S	\N	12	\N	N	0	\N
106870	2	1	67	67	\N	265	Droit à l'aide à mourir	relative au droit à l'aide à mourir	2026-01-07 00:00:00	N	O	N	N	0	N	2026-01-28 17:25:31	43	O	2026-01-15 12:00:00	265	\N	\N	ppl24-661	N	S	\N	12	\N	N	0	\N
106709	1	1	67	67	100709	138	Projet de loi de finances pour 2026	de finances pour 2026	2025-11-24 00:00:00	N	O	N	O	2	N	2025-12-15 16:24:24	29	O	2025-12-09 11:00:00	138	\N	\N	pjlf2026	N	S	\N	10	\N	N	0	\N
\.

