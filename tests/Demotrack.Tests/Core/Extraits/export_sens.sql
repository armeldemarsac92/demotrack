CREATE TABLE ignore_moi (a int);
COPY sen (senmat, quacod, sennomuse, sennomtec, senprenomuse, sendatnai, sendatdec, etasencod, sendespro, pcscod, catprocod, sengrppolcodcou, sengrppolliccou, sentypappcou, sencomcodcou, sencomliccou, sencirnumcou, sencircou, senburliccou, senema, sennomusecap, senfem, sennumsie, syscredat, sysmajdat, sendaiurl) FROM stdin;
04008A	M.	Daubresse	DAUBRESSE	Marc-Philippe	1900-01-01 00:00:00	\N	ACTIF	Directeur de société	2300	21	UMP	Les Républicains	\N	LOIS	LOIS	590	Nord	\N	\N	DAUBRESSE	NON	10	\N	2026-12-24 03:06:01	http://www.hatvp.fr/pages_nominatives/daubresse-marc-philippe.html
\.

COPY elusen (eluid, dptnum, eludatdeb, eludatelu, eludatfin, etadebmancod, etafinmancod, temvalcod, evelic, evelib, evelil, eluanndeb, eluannfin, typmancod, senmat, eludatcum, turelucod, syscredat, sysmajdat) FROM stdin;
51227	590	2017-10-02 00:00:00	2017-09-24 00:00:00	2023-10-01 00:00:00	ELECTION	FINMAN	ANCIEN	\N	Nouveau	\N	\N	2023	\N	04008A	\N	RP	2017-09-24 00:00:00	\N
53344	590	2023-10-02 00:00:00	2023-09-24 00:00:00	\N	REN1	ACTIF	ACTIF	\N	\N	\N	\N	\N	SENAT	04008A	\N	NR	\N	\N
\.

COPY eludep (eluid, eludatdeb, depcod, eludatelu, eludatfin, temvalcod, evelic, evelib, evelil, eveobs, eluanndeb, eluannfin, elunbrhab, typmancod, senmat, eludatcum, syscredat, sysmajdat, id_organe_assnat, circo) FROM stdin;
44874	1992-02-03 00:00:00	VEME	\N	1993-04-01 00:00:00	ANCIEN	\N	Nouveau	\N	\N	\N	\N	\N	DEPUTE	04008A	\N	2017-07-25 10:44:18	\N	44311	590
44875	1993-04-02 00:00:00	VEME	\N	1997-04-21 00:00:00	ANCIEN	\N	Nouveau	\N	\N	\N	\N	\N	DEPUTE	04008A	\N	2017-07-25 10:44:18	\N	44312	590
44876	2002-06-19 00:00:00	VEME	\N	2004-04-30 00:00:00	ANCIEN	\N	Nouveau	\N	\N	\N	\N	\N	DEPUTE	04008A	\N	2017-07-25 10:44:18	2017-08-10 10:56:17	230434	590
44877	1997-06-01 00:00:00	VEME	\N	2002-06-18 00:00:00	ANCIEN	\N	Nouveau	\N	\N	\N	\N	\N	DEPUTE	04008A	\N	2017-07-25 10:44:18	\N	44313	590
44878	2005-09-19 00:00:00	VEME	\N	2007-06-19 00:00:00	ANCIEN	\N	Nouveau	\N	\N	\N	\N	\N	DEPUTE	04008A	\N	2017-07-25 10:44:18	2017-08-10 10:56:17	230434	590
44879	2007-06-20 00:00:00	VEME	\N	2010-04-23 00:00:00	ANCIEN	\N	Nouveau	\N	\N	\N	\N	\N	DEPUTE	04008A	\N	2017-07-25 10:44:18	2017-08-10 10:56:17	384266	590
44880	2010-12-14 00:00:00	VEME	\N	2012-06-19 00:00:00	ANCIEN	\N	Nouveau	\N	\N	\N	\N	\N	DEPUTE	04008A	\N	2017-07-25 10:44:18	2017-08-10 10:56:17	384266	590
44881	2012-06-20 00:00:00	VEME	\N	2017-06-20 00:00:00	ANCIEN	\N	Nouveau	\N	\N	\N	\N	\N	DEPUTE	04008A	\N	2017-07-25 10:44:18	\N	644420	590
\.

COPY elueur (eluid, eludatdeb, eludatelu, eludatfin, nationcod, temvalcod, evelic, evelib, evelil, eveobs, eluanndeb, eluannfin, elunbrhab, typmancod, senmat, eludatcum, syscredat, sysmajdat) FROM stdin;
11210	1979-07-17 00:00:00	\N	1981-07-15 00:00:00	XXXXX	ANCIEN	\N	\N	Député européen	\N	1979	1981	\N	EUROPE	06006G	\N	\N	\N
\.

COPY minind (minid, senmat, typmincod, gvtid, memgvtrngprt, mindatdeb, minanndeb, mindatfin, minannfin, mincirfin, temvalcod, evelic, evelib, evelil, eveobs, titmincod, mindel, syscredat, sysmajdat, poicon) FROM stdin;
228	04008A	MIN	3	36	2004-03-31 00:00:00	2004	2004-10-28 00:00:00	2004	\N	ANCIEN	\N	\N	Secrétaire d'État au logement	\N	SECRETMIN	NON	\N	\N	\N
255	04008A	MIN	5	27	2004-10-28 00:00:00	2004	2005-05-31 00:00:00	\N	\N	ANCIEN	\N	\N	Ministre délégué au logement et à la ville	\N	MINDEL	OUI	\N	\N	\N
515	04008A	MIN	16	18	2010-03-22 00:00:00	2010	2010-11-13 00:00:00	\N	\N	ANCIEN	\N	\N	Ministre de la jeunesse et des solidarités actives	\N	MINISTRE	NON	\N	\N	\N
\.

COPY com (typorgcod, orgcod, orgnumtri, orgdatcre, orgdatfin, orgnumtie, temvalcod, evelic, evelib, evelil, orgart, comlilmin, orgurlsim, orgurlcmp, comlibameli, comcodameli, divcod, syscredat, sysmajdat) FROM stdin;
COM	LOIS	7	1900-01-01 00:00:00	\N	\N	ACTIF	LOIS	Lois	COMMISSION DES LOIS CONSTITUTIONNELLES, DE LÉGISLATION, DU SUFFRAGE UNIVERSEL, DU RÈGLEMENT ET D'ADMINISTRATION GÉNÉRALE	de la 	commission des lois constitutionnelles, de législation, du suffrage universel, du Règlement et d'administration générale	/commission/loi/index.html	\N	commission des lois	LOIS	156	\N	2013-11-27 14:35:34
COM	NEANT	10	1900-01-01 00:00:00	\N	\N	ACTIF	Aucune	\N	Aucune	d'	Aucune	\N	\N	Aucune	NEANT	999	\N	2024-11-25 11:32:28
COMENQ	CHUTE	999	2018-02-07 00:00:00	2018-07-07 00:00:00	\N	ANCIEN	CE Moyens de l'Etat après chute Etat islamique	CE Moyens de l'Etat après chute Etat islamique	COMMISSION D'ENQUÊTE SUR L'ORGANISATION ET LES MOYENS DES SERVICES DE L'ETAT POUR FAIRE FACE À L'ÉVOLUTION DE LA MENACE TERRORISTE APRÈS LA CHUTE DE L'ETAT ISLAMIQUE	de la	Commission d'enquête sur l'organisation et les moyens des services de l'Etat pour faire face à l'évolution de la menace terroriste après la chute de l'Etat islamique	/commission/nouv/index.html	\N	CE Moyens de l'Etat après chute Etat islamique	\N	999	2018-02-06 16:26:47	2018-02-16 12:03:28
CMP	ELAN	999	2018-07-19 00:00:00	2018-09-12 00:00:00	\N	ANCIEN	ELAN	projet de loi portant évolution du logement, de l'aménagement et du numérique	ELAN	du	projet de loi portant évolution du logement, de l'aménagement et du numérique	/commission/nouv/index.html	\N	ELAN	ELAN	999	\N	\N
\.

COPY typorg (typorgcod, typorglib, typorglic, typorgnumtri, typorgurlsim, typorgurlcmp, typorglibplu, syscredat, sysmajdat) FROM stdin;
COMITE	Comité	Comité	18	\N	\N	Comités	\N	\N
AUCUN	(aucun)	(aucun)	0	\N	\N	(aucun)	\N	\N
AUTRES	Autres organismes	Autres organismes             	60	\N	\N	Autres organismes	\N	\N
COM	Commission permanente	Commission permanente	7	\N	\N	Commissions permanentes	\N	\N
DELEGA	Délégation	Délégation	16	\N	\N	Délégations	\N	\N
ETUDES	Groupe d'études	Groupes d'études	50	\N	\N	Groupes d'études	\N	\N
GRPSEN	Groupe interparlementaire d'amitié	Groupe d'amitié	50	\N	\N	Groupes interparlementaires d'amitiés	\N	\N
OFFICE	Office parlementaire	Office	16	\N	\N	Offices parlementaires	\N	\N
ORGEXT	Organisme Extra-Parlementaire	Extra-Parlementaire	27	\N	\N	Organismes Extra-Parlementaires	\N	\N
CONEUR	Conseil de l'Europe et UEO	Conseil de l'Europe et UEO	19	\N	\N	Conseil de l'Europe et UEO	\N	\N
GRPPOL	Groupe politique	Groupe politique	11	\N	\N	Groupes politiques	\N	\N
COUJUSREP	Cour de Justice de la République	Cour Justice République	14	\N	\N	Cour de Justice de la République	\N	\N
SENAT	Sénat	Sénat	40	\N	\N	Sénat	\N	\N
CONCST	Conseil Constitutionnel	Conseil Constitutionnel	6	\N	\N	Conseil Constitutionnel	\N	\N
BUR	Bureau du Sénat	Bureau du Sénat	1	\N	\N	Bureau du Sénat	\N	\N
MINIST	Ministère	Ministère	30	\N	\N	Ministères	\N	\N
COMENQ	Commission d'enquête	Commission d'enquête	25	/commission/enquete/index.html	\N	Commissions d'enquête	\N	\N
MISINF	Mission d'information	Mission d'information	43	/commission/missions/index.html	\N	Missions d'information	\N	\N
MISINFCOM	Mission commune d'information 	Mission commune d'information	42	/commission/missions/index.html	\N	Missions communes d'informations	\N	\N
PARPOL	Parti politique	Parti politique	51	\N	\N	Partis politiques	\N	\N
COMPOU	Commission de poursuite	Commission de poursuite	22	\N	\N	Commissions de poursuite	\N	\N
COMADHOC	Commission ad'hoc	Commission ad'hoc	23	\N	\N	Commissions ad'hoc	\N	\N
CMP	Commission mixte paritaire	CMP	27	/commission/cmp/index.html	\N	Commissions mixtes paritaires	\N	\N
ETUDESSCN	Section d'un groupe d'études	Section d'un groupe d'études	51	\N	\N	Sections d'un groupe d'études	\N	\N
OBS	Observatoire	Observatoire	17	\N	\N	Observatoires	\N	\N
COMEUR	Commission européenne	Commission européenne	8	\N	\N	Commission européenne	\N	\N
MISCOM	Mission commune	Mission commune	44	\N	\N	Missions communes	\N	\N
MECSS	Mission d'évaluation et de contrôle de la sécurité sociale	Mission d'évaluation de la SS	21	\N	\N	Mission d'évaluation et de contrôle de la sécurité sociale	\N	\N
GRPSENSCN	Section d'un Groupe interparlementaire d'amitié	Section d'un Groupe d'amitié	50	\N	\N	Sections d'un Groupe interparlementaire d'amitié	\N	\N
CSCE	Conférence sur la sécurité et la coopération en Europe	Conf. sécurité coop. Europe	20	\N	\N	Conférence sur la sécurité et la coopération en Europe	\N	\N
GRPPOLNI	Groupe politique des Non Inscrits	Groupe politique NI	12	\N	\N	Groupe politique des Non Inscrits	\N	\N
COMSPE	Commission spéciale	Commission spéciale	24	/commission/spec/index.html	\N	Commissions spéciales	\N	\N
HAUCOUJUS	Haute Cour de Justice	Haute Cour de Justice	13	\N	\N	Haute Cour de Justice	\N	\N
COMSPEAPU	Commission spéciale chargée du contrôle des comptes et de l'évaluation interne	Commission contrôle comptes	15	\N	\N	Commission spéciale chargée du contrôle des comptes et de l'évaluation interne	\N	\N
COMAPLEG	Commission en charge de l'application des lois	Commission application des lois	9	\N	\N	Commission en charge de l'application des lois	\N	\N
COMSENCOMMU	Commission du Sénat de la Communauté	Commission de la Communauté	55	\N	\N	\N	2015-02-10 14:18:09	\N
GRPLIAISON	Groupe de liaison	Groupe de liaison	\N	\N	\N	\N	\N	\N
\.

COPY memcom (memcomid, orgcod, memcomdatdeb, memcomdatfin, temvalcod, evelic, evelib, evelil, eveobs, senmat, memcomtitsup, syscredat, sysmajdat) FROM stdin;
13147	NEANT	2017-10-02 00:00:00	2017-10-03 00:00:00	ANCIEN	\N	\N	\N	\N	04008A	\N	2017-09-24 18:16:51	2017-10-04 19:09:59
13396	LOIS	2017-10-04 00:00:00	2023-10-01 00:00:00	ANCIEN	\N	\N	\N	\N	04008A	\N	2017-10-04 00:00:00	\N
13910	CHUTE	2018-02-07 00:00:00	2018-07-07 00:00:00	ANCIEN	\N	\N	\N	\N	04008A	\N	2018-02-06 16:33:35	\N
14374	ELAN	2018-07-27 00:00:00	2018-09-12 00:00:00	ANCIEN	\N	\N	\N	\N	04008A	TITULAIRE	\N	\N
\.

COPY foncom (foncomcod, foncomlib, foncomlic, foncomnumtri, foncomlil, foncomlicfem, foncomlibfem, foncomlilfem, foncomlicplu, foncomlibplu, foncomlilplu, foncomlicfemplu, foncomlibfemplu, foncomlilfemplu, syscredat, sysmajdat) FROM stdin;
MEMBRECOM	 	Membre	9	 	Membre	 	 	Membres	 	 	Membres	Membres	Membres	\N	\N
VICPDTCOM	Vice-Président	Vice-Président	4	Vice-Président	Vice-Présidente	Vice-Présidente	Vice-Présidente	Vice-Présidents	Vice-Présidents	Vice-Présidents	Vice-Présidentes	Vice-Présidentes	Vice-Présidentes	\N	\N
\.

COPY fonmemcom (fonmemcomid, foncomcod, fonmemcomdatdeb, fonmemcomdatfin, fonmemcomrngprt, temvalcod, evelic, evelib, evelil, eveobs, memcomid, syscredat, sysmajdat) FROM stdin;
15390	MEMBRECOM	2017-10-02 00:00:00	2017-10-03 00:00:00	\N	ANCIEN	\N	\N	\N	\N	13147	2017-09-24 18:16:51	2017-10-04 19:09:59
15779	MEMBRECOM	2017-10-04 00:00:00	2020-10-06 00:00:00	\N	ANCIEN	\N	\N	\N	\N	13396	2017-10-04 19:44:12	\N
16623	MEMBRECOM	2018-02-07 00:00:00	2018-07-07 00:00:00	\N	ANCIEN	\N	\N	\N	\N	13910	2018-02-06 16:33:35	\N
17115	MEMBRECOM	2018-07-27 00:00:00	2018-09-12 00:00:00	\N	ANCIEN	\N	\N	\N	\N	14374	\N	\N
19170	VICPDTCOM	2020-10-07 00:00:00	2023-10-01 00:00:00	6	ANCIEN	\N	\N	\N	\N	13396	\N	\N
\.

COPY bur (burcod, burlib, burlic, burnumtri, burlil, burlibhon, burlicfem, burlibfem, burlilfem, burlicplu, burlibplu, burlilplu, burlibhonfem, burlibhonplu, syscredat, sysmajdat, burlicfemplu, burlibfemplu, burlilfemplu) FROM stdin;
AUCUNSEN	\N	Sénateur	5	Sénateur	\N	Sénateur	\N	Sénatrice	Sénateurs	\N	Sénateurs	\N	\N	\N	\N	Sénateurs	\N	Sénateurs
PDTSEN	Président du Sénat	Président	1	Président du Sénat	Président honoraire du Sénat	Présidente	Présidente du Sénat	Présidente du Sénat	Présidents	Présidents du Sénat	Présidents du Sénat	Présidente honoraire du Sénat	Présidents honoraires du Sénat	\N	\N	Présidentes	Présidentes du Sénat	Présidentes du Sénat
QUESTESEN	Questeur du Sénat	Questeur	3	Questeur du Sénat	Questeur honoraire du Sénat	Questeure	Questeure du Sénat	Questeure du Sénat	Questeurs	Questeurs du Sénat	Questeurs du Sénat	Questeure honoraire du Sénat	Questeurs honoraires du Sénat	\N	\N	Questeurs	Questeurs du Sénat	Questeures du Sénat
SECRETSEN	Secrétaire du Sénat	Secrétaire	4	Secrétaire du Sénat	Secrétaire honoraire du Sénat	Secrétaire	Secrétaire du Sénat	Secrétaire du Sénat	Secrétaires	Secrétaires du Sénat	Secrétaires du Sénat	Secrétaire honoraire du Sénat	Secrétaires honoraires du Sénat	\N	\N	Secrétaires	Secrétaires du Sénat	Secrétaires du Sénat
VICPDTSEN	Vice-président du Sénat	Vice-président	2	Vice-président du Sénat	Vice-président honoraire du Sénat	Vice-présidente	Vice-présidente du Sénat	Vice-présidente du Sénat	Vice-présidents	Vice-présidents du Sénat	Vice-présidents du Sénat	Vice-présidente honoraire du Sénat	Vice-présidents honoraires du Sénat	\N	\N	Vice-présidentes	Vice-présidentes du Sénat	Vice-présidentes du Sénat
\.

COPY senbur (senburid, burcod, senburdatdeb, senburdatfin, senburrelint, senburrngele, temvalcod, evelic, evelib, evelil, eveobs, senmat, senburhon, syscredat, sysmajdat) FROM stdin;
2396	AUCUNSEN	2017-10-02 00:00:00	2023-10-01 00:00:00	\N	\N	ANCIEN	\N	\N	\N	\N	04008A	\N	2017-09-24 00:00:00	\N
2807	AUCUNSEN	2023-10-02 00:00:00	\N	\N	\N	ACTIF	\N	\N	\N	\N	04008A	\N	\N	\N
\.

COPY dpt (dptnum, dptcod, dptlib, dptnbrsen, dptmodscrsen, dptser, regcod, dptnumtri, dptlic, dptart, dptlibtri, temvalcod, evelic, evelib, evelil, dptser2004, dptcmt, dptdatdeb, dptdatfin, dpturlcmp, syscredat, sysmajdat) FROM stdin;
590	59	Nord	11	RP	B	26	590	Nord	du 	Nord	ACTIF	Nord	Nord	Nord	1	\N	1959-04-28 00:00:00	\N	http://www.cg59.fr/	\N	\N
\.

COPY etadebman (etadebmancod, etadebmanlic) FROM stdin;
ELECTION	Election
REN1	Renouvellement 1
REMPLACE	Remplace
\.

COPY etafinman (etafinmancod, etafinmanlic) FROM stdin;
FINMAN	Fin de mandat
ACTIF	En Cours
\.

