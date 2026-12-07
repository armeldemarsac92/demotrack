namespace Demotrack.Graph;

internal sealed partial class GraphStore
{
    private const string HatvpGovernmentRule = "hatvp-dila-government-appointment-1";
    private const int HatvpGovernmentReviewVersion = 3;
    private const string PrimeMinisterTitles = "['premier ministre', 'première ministre']";

    private static string MinisterTitle(string title) => $"({title} = 'Ministre' OR {title} STARTS WITH 'Ministre délégué')";

    private static string NameWithoutDiacritics(string name) => $$"""
        reduce(normalized = '', character IN split(normalize({{name}}, NFD), '') |
            normalized + CASE WHEN character =~ '\\p{M}' THEN '' ELSE character END)
        """;

    private static string GovernmentOffice(string expression) =>
        $$"""replace({{DilaJorfName(expression)}}, ',', '')""";

    // The HATVP title may omit the delegation to the Prime Minister.
    private static string GovernmentPortfolio(string expression) =>
        $$"""replace({{GovernmentOffice(expression)}}, ' auprès du premier ministre', '')""";

    private static string DirectoryGovernmentOffice(string expression) => $$"""
        CASE WHEN {{GovernmentOffice(expression)}} STARTS WITH 'ministère '
            THEN 'ministre' + substring({{GovernmentOffice(expression)}}, size('ministère'))
            ELSE {{GovernmentOffice(expression)}} END
        """;

    private static string GovernmentIdentityProof => $$"""
        MATCH (person:Person)-[:HELD]->(assignment:Position)-[directoryProof:SUPPORTED_BY]->(directory)
        MATCH (assignment)-[:AT]->(office:Organization)
            -[:DESCRIBED_BY]->(service:OrganizationRecord {documentId: directory.id})-[:SUPPORTED_BY]->(directory)
        WITH *, coalesce(toLower(assignment.title) IN {{PrimeMinisterTitles}}, false) AS primeMinister
        WHERE (primeMinister OR {{MinisterTitle("assignment.title")}})
            AND person.givenName IS NOT NULL AND person.familyName IS NOT NULL AND directoryProof.locator IS NOT NULL
        UNWIND directoryProof.references AS reference
        WITH * WHERE reference =~ 'https://www[.]legifrance[.]gouv[.]fr/jorf/id/JORFTEXT[0-9]{12}'
        MATCH (text:LegalText {id: 'JORFTEXT' + substring(split(reference, 'JORFTEXT')[1], 0, 12)})
            <-[:ESTABLISHED_BY]-(decision:Decision {kind: 'nomination'})<-[:SUBJECT_OF]-(jorf:Person)
        MATCH (decision)-[proof:SUPPORTED_BY]->(archive:SourceDocument {connector: 'jorf', imported: true})
        WITH *, {{DilaJorfName("person.givenName + ' ' + person.familyName")}} AS fullName,
            {{GovernmentPortfolio("proof.governmentRole")}} AS portfolio,
            coalesce(proof.effectiveAt, proof.signedAt) AS officialStart
        WHERE fullName = {{DilaJorfName("jorf.name")}}
            AND proof.locator IS NOT NULL AND proof.articleId IS NOT NULL
            AND proof.signedAt IS NOT NULL AND proof.publishedAt <= directory.publishedAt
            AND CASE WHEN primeMinister THEN
                toLower(service.name) IN {{PrimeMinisterTitles}} AND toLower(proof.governmentRole) IN {{PrimeMinisterTitles}}
                AND trim(directoryProof.locator) <> '' AND trim(proof.locator) <> ''
                AND proof.nature = 'DECRET' AND trim(proof.excerpt) <> ''
                AND officialStart =~ '[0-9]{4}-[0-9]{2}-[0-9]{2}' AND officialStart <= directory.publishedAt
            ELSE
                {{DirectoryGovernmentOffice("service.name")}} = {{GovernmentOffice("proof.governmentRole")}}
                AND portfolio =~ "^ministre( déléguée?)? (chargé[e]? |de |d'|du |des |aux |à |au ).+"
                AND proof.contextLocator IS NOT NULL
            END
            AND NOT EXISTS {
                MATCH (otherPerson:Person)-[:HELD]->(otherAssignment:Position)-[otherProof:SUPPORTED_BY]->(directory)
                MATCH (otherAssignment)-[:AT]->(:Organization)
                    -[:DESCRIBED_BY]->(otherService:OrganizationRecord {documentId: directory.id})
                WHERE otherAssignment <> assignment AND reference IN otherProof.references
                    AND CASE WHEN primeMinister THEN toLower(otherService.name) IN {{PrimeMinisterTitles}}
                        ELSE {{DirectoryGovernmentOffice("otherService.name")}} = {{DirectoryGovernmentOffice("service.name")}} END
                    AND {{DilaJorfName("otherPerson.givenName + ' ' + otherPerson.familyName")}} = fullName
            }
        CALL (text, proof, archive) {
            MATCH (text)<-[:ESTABLISHED_BY]-(fact:Decision)-[claim:SUPPORTED_BY]->(edition:SourceDocument {connector: 'jorf', imported: true})
            WHERE claim.articleId = proof.articleId
            WITH archive, edition, collect(DISTINCT [fact.id, coalesce(claim.governmentRole, ''),
                claim.excerpt, coalesce(claim.contextExcerpt, ''), coalesce(claim.effectiveAt, ''),
                claim.signedAt, claim.publishedAt]) AS facts
            WITH archive, collect({edition: edition, facts: facts}) AS revisions
            WITH revisions, head([revision IN revisions WHERE revision.edition = archive | revision.facts]) AS original
            WHERE all(revision IN revisions WHERE size(revision.facts) = size(original)
                AND all(fact IN revision.facts WHERE fact IN original))
            RETURN true AS coherentArticle
        }
        CALL (hatvp, fullName, primeMinister) {
            MATCH (declarant:Person)-[:DECLARED]->(declaration:Declaration)-[declarationProof:SUPPORTED_BY]->(hatvp)
            WITH *, {{DilaJorfName("declarant.name")}} AS filingName
            WHERE (filingName = fullName OR (primeMinister AND filingName = {{NameWithoutDiacritics("fullName")}}))
                AND declaration.externalId IS NOT NULL AND declaration.version IS NOT NULL
                AND (primeMinister OR declarationProof.publicTitleLocator = declarationProof.locator + '/general/qualiteDeclarantForPDF')
            RETURN declarant, declaration, declarationProof
        }
        MATCH (declarant)-[:HELD]->(mandate:Position {kind: CASE WHEN primeMinister THEN 'professional' ELSE 'public_mandate' END})
            -[:DECLARED_IN]->(declaration)
        MATCH (mandate)-[mandateProof:SUPPORTED_BY]->(hatvp)
        MATCH (mandate)-[:AT]->(ministry:Organization)
            -[:DESCRIBED_BY]->(ministryRecord:OrganizationRecord {documentId: hatvp.id})
        WHERE CASE WHEN primeMinister THEN
                toLower(mandate.title) IN {{PrimeMinisterTitles}} AND toLower(ministryRecord.name) IN {{PrimeMinisterTitles}}
                AND trim(declarationProof.locator) <> ''
                AND mandateProof.locator STARTS WITH declarationProof.locator + '/activProfCinqDerniereDto/items['
                AND mandateProof.externalId = declaration.externalId AND mandateProof.version = declaration.version
                AND NOT coalesce(mandate.dateConflict, false) AND NOT coalesce(mandateProof.dateConflict, false)
                AND (mandate.endDate IS NULL OR officialStart <= mandate.endDate OR officialStart STARTS WITH mandate.endDate)
                AND CASE mandate.startPrecision WHEN 'day' THEN mandate.startDate = officialStart
                    WHEN 'month' THEN mandate.startDate = left(officialStart, 7) ELSE false END
                AND EXISTS {
                    MATCH (ministryRecord)-[recordProof:SUPPORTED_BY {positionId: mandate.id}]->(hatvp)
                    WHERE recordProof.locator = mandateProof.locator AND recordProof.externalId = declaration.externalId
                        AND recordProof.version = declaration.version
                }
                AND NOT EXISTS {
                    MATCH (:Withdrawal {id: '{{HatvpParliamentTuplePrefix}}' + declaration.externalId + ':' + declaration.version})
                }
                AND NOT EXISTS {
                    MATCH (otherDeclarant:Person)-[:DECLARED]->(otherDeclaration:Declaration
                        {externalId: declaration.externalId, version: declaration.version})-[:SUPPORTED_BY]->(hatvp)
                    WHERE otherDeclaration <> declaration OR otherDeclarant <> declarant
                }
            ELSE
                mandateProof.locator = declarationProof.locator + '/general/organe/labelOrgane'
                AND {{GovernmentPortfolio("declarationProof.publicTitle")}} = portfolio
                AND {{GovernmentOffice("ministryRecord.name")}} =
                    'ministère' + substring(replace(replace(portfolio, 'ministre déléguée ', 'ministre délégué '),
                        'ministre délégué chargée ', 'ministre délégué chargé '), size('ministre'))
                AND mandate.startPrecision = 'day' AND NOT coalesce(mandateProof.dateConflict, mandate.dateConflict, false)
                AND mandate.startDate = officialStart
            END
            AND none(id IN [person.id, assignment.id, office.id, service.id, directory.id, jorf.id, decision.id, text.id,
                proof.articleId, archive.id, declarant.id, declaration.id, mandate.id, mandate.legacyId, mandate.previousId,
                ministry.id, ministryRecord.id, hatvp.id,
                'canonical:person:' + person.id] WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
        """;

    private static string GovernmentIdentitySourceLocks => """
        MATCH (state:SourceState)
        WHERE state.id IN ['dila', 'hatvp', 'jorf']
        WITH state ORDER BY state.id
        SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
        WITH collect(state) AS states
        WHERE size(states) = 3
        WITH head([state IN states WHERE state.id = 'dila']) AS dilaState,
            head([state IN states WHERE state.id = 'hatvp']) AS hatvpState,
            head([state IN states WHERE state.id = 'jorf']) AS jorfState
        MATCH (directory:SourceDocument {id: dilaState.currentDocumentId, connector: 'dila', imported: true}),
            (hatvp:SourceDocument {id: hatvpState.currentDocumentId, connector: 'hatvp', imported: true})
        """;

    private static string GovernmentIdentityReadScope => $$"""
        CALL (directory, linkedPerson, linkedPrimeMinister) {
            WITH * WHERE NOT linkedPrimeMinister
            RETURN linkedPerson AS person
            UNION
            WITH *, {{NameWithoutDiacritics(DilaJorfName("linkedPerson.givenName + ' ' + linkedPerson.familyName"))}} AS linkedName
            MATCH (directory)<-[:SUPPORTED_BY]-(position:Position)<-[:HELD]-(otherPerson:Person)
            WHERE (toLower(position.title) IN {{PrimeMinisterTitles}} OR (linkedPrimeMinister AND {{MinisterTitle("position.title")}}))
                AND {{NameWithoutDiacritics(DilaJorfName("otherPerson.givenName + ' ' + otherPerson.familyName"))}} = linkedName
            RETURN DISTINCT otherPerson AS person
        }
        """;

    private static string GovernmentIdentityCandidates(bool publicRead = false) => $$"""
        CALL (directory, hatvp{{(publicRead ? ", linkedPerson, linkedPrimeMinister" : "")}}) {
            {{(publicRead ? GovernmentIdentityReadScope : "")}}
            {{GovernmentIdentityProof}}
            WITH DISTINCT person, assignment, decision, jorf, declarant, declaration, mandate,
                archive, directoryProof, proof, text, declarationProof, mandateProof, reference, primeMinister
            ORDER BY archive.id, reference
            WITH declarant, collect({person: person, assignment: assignment, jorf: jorf, decision: decision,
                declaration: declaration, mandate: mandate, archive: archive, dilaLocator: directoryProof.locator,
                jorfLocator: proof.locator, reference: reference, declarationProof: declarationProof,
                mandateProof: mandateProof, act: {decision: decision, proof: proof, evidence: {{JorfEvidenceFrom("archive")}}} }) AS options,
                count(DISTINCT [person.id, assignment.id, decision.id, declaration.id, mandate.id, proof.governmentRole,
                    proof.excerpt, proof.contextExcerpt, proof.effectiveAt, proof.signedAt, proof.publishedAt] +
                    CASE WHEN primeMinister THEN [jorf.id, text.id, proof.articleId, mandateProof.locator] ELSE [] END) AS alternatives
            WITH declarant, head(options) AS candidate WHERE alternatives = 1
            WITH collect(candidate {.*, declarant: declarant}) AS options
            RETURN [candidate IN options WHERE NOT EXISTS {
                UNWIND [other IN options WHERE other.person = candidate.person | other.declarant] +
                    [candidate.person, candidate.jorf] AS observed
                MATCH (prior:DomainEvent {source: 'identity', eventType: 'PersonIdentityLinked'})-[:OBSERVED_IDENTITY]->(observed)
                MATCH (other:IdentityLink {id: prior.aggregateId})
                WHERE other.canonicalId <> 'canonical:person:' + candidate.person.id
                    AND other.reviewSequence = prior.aggregateSequence AND NOT coalesce(other.reconciliationDisabled, false)
            }] AS candidates
        }
        """;

    public async Task<(int Candidates, int Accepted)> ReconcileHatvpGovernmentIdentitiesAsync(string now,
        CancellationToken token, string? restoreId = null)
    {
        using var activity = Telemetry.Activities.StartActivity("identity.candidate.discovery");
        var rows = await ExecuteAsync(
            $$"""
            {{GovernmentIdentitySourceLocks}}
            WITH * WHERE $restoreId IS NOT NULL
                OR coalesce(jorfState.governmentIdentityReviewVersion, 0) <> $reviewVersion
                OR coalesce(jorfState.governmentIdentityReviewedRevision, -1) <> coalesce(jorfState.identityEvidenceRevision, 0)
                OR coalesce(jorfState.governmentIdentityDilaDocumentId, '') <> directory.id
                OR coalesce(jorfState.governmentIdentityHatvpDocumentId, '') <> hatvp.id
            {{GovernmentIdentityCandidates()}}
            CALL (directory, hatvp, candidates) {
                WITH * WHERE $restoreId IS NULL
                MATCH (recorded:DomainEvent {source: 'identity', eventType: 'PersonIdentityLinked', derivationRuleVersion: $rule})
                    -[:OBSERVED_IDENTITY {role: 'declarant'}]->(declarant:Person)
                MATCH (link:IdentityLink {id: recorded.aggregateId})
                WHERE link.reviewSequence = recorded.aggregateSequence
                    AND NOT any(candidate IN candidates WHERE candidate.declarant = declarant
                        AND link.canonicalId = 'canonical:person:' + candidate.person.id
                        AND EXISTS {
                            MATCH (recorded)-[:BASED_ON {role: 'dila'}]->(directory),
                                (recorded)-[:BASED_ON {role: 'hatvp'}]->(hatvp),
                                (recorded)-[:BASED_ON {role: 'jorf'}]->(candidateArchive:SourceDocument),
                                (recorded)-[:USES_DECISION {role: 'jorf-appointment'}]->(candidateDecision:Decision)
                            WHERE candidateArchive = candidate.archive AND candidateDecision = candidate.decision
                        })
                WITH DISTINCT link, recorded ORDER BY link.id
                SET link.lockVersion = coalesce(link.lockVersion, 0) + 1
                WITH link, recorded WHERE link.reviewSequence = recorded.aggregateSequence
                    AND NOT coalesce(link.reconciliationDisabled, false)
                SET link.reviewSequence = link.reviewSequence + 1
                REMOVE link.reviewKey
                WITH link, randomUUID() AS eventId
                CREATE (event:DomainEvent {
                    id: eventId, eventType: 'PersonIdentityLinkRevoked', schemaVersion: 1,
                    aggregateType: 'IdentityLink', aggregateId: link.id, aggregateSequence: link.reviewSequence,
                    canonicalId: link.canonicalId, source: 'identity', idempotencyKey: link.id + ':' + toString(link.reviewSequence),
                    partitionKey: link.id, producerVersion: '1', derivationRuleVersion: 'government-appointment-evidence-changed-1',
                    reconciliationMode: 'correction', observedAt: $now, recordedAt: $now, correlationId: eventId
                })
                CREATE (:OutboxMessage {id: event.id, status: 'pending', attempts: 0, availableAt: datetime(), createdAt: datetime()})
            }
            CALL (directory, hatvp, candidates) {
                UNWIND candidates AS candidate
                WITH directory, hatvp, candidate, candidate.person AS person, candidate.jorf AS jorf,
                    candidate.declarant AS declarant, candidate.assignment AS assignment, candidate.mandate AS mandate,
                    candidate.declaration AS declaration, candidate.decision AS decision, candidate.archive AS archive
                WITH *, 'canonical:person:' + person.id AS canonicalId
                WHERE ($restoreId IS NULL OR $restoreId = canonicalId)
                WITH * ORDER BY canonicalId, declarant.id
                {{LockCanonicalIdentityReviewFor("canonicalId")}}
                WITH *
                CALL (person, declarant, canonicalId) {
                    MATCH (prior:DomainEvent {source: 'identity', eventType: 'PersonIdentityLinked',
                        derivationRuleVersion: $rule, canonicalId: canonicalId})-[:OBSERVED_IDENTITY {role: 'declarant'}]->(declarant)
                    MATCH (prior)-[:OBSERVED_IDENTITY {role: 'dila'}]->(person)
                    RETURN min(prior.aggregateId) AS existingLinkId
                }
                MERGE (link:IdentityLink {id: coalesce(existingLinkId, 'identity:link:' + randomUUID())})
                SET link.lockVersion = coalesce(link.lockVersion, 0) + 1
                WITH *, directory.id + '\n' + hatvp.id + '\n' + archive.id + '\n' + assignment.id + '\n' + mandate.id +
                    '\n' + decision.id + '\n' + candidate.reference AS reviewKey
                WHERE ($restoreId IS NOT NULL AND (review.reconciliationDisabled OR coalesce(link.reconciliationDisabled, false)))
                    OR ($restoreId IS NULL AND NOT review.reconciliationDisabled AND NOT coalesce(link.reconciliationDisabled, false)
                        AND (link.reviewKey IS NULL OR link.reviewKey <> reviewKey))
                SET link.reviewSequence = coalesce(link.reviewSequence, 0) + 1, link.reviewKey = reviewKey,
                    link.reconciliationDisabled = false, link.canonicalId = canonicalId, review.reconciliationDisabled = false
                WITH *, randomUUID() AS eventId
                CREATE (event:DomainEvent {
                    id: eventId, eventType: 'PersonIdentityLinked', schemaVersion: 1,
                    aggregateType: 'IdentityLink', aggregateId: link.id, aggregateSequence: link.reviewSequence,
                    canonicalId: canonicalId, source: 'identity', idempotencyKey: link.id + ':' + toString(link.reviewSequence),
                    partitionKey: link.id, producerVersion: '1', derivationRuleVersion: $rule,
                    reconciliationMode: CASE WHEN $restoreId IS NOT NULL THEN 'correction'
                        WHEN link.reviewSequence = 1 THEN 'bootstrap' ELSE 'live' END,
                    observedAt: $now, recordedAt: $now, correlationId: eventId,
                    dilaLocator: candidate.dilaLocator, jorfLocator: candidate.jorfLocator, officialReference: candidate.reference
                })
                CREATE (event)-[:OBSERVED_IDENTITY {role: 'dila'}]->(person),
                    (event)-[:OBSERVED_IDENTITY {role: 'jorf'}]->(jorf),
                    (event)-[:OBSERVED_IDENTITY {role: 'declarant'}]->(declarant),
                    (event)-[:BASED_ON {role: 'dila'}]->(directory),
                    (event)-[:BASED_ON {role: 'hatvp'}]->(hatvp),
                    (event)-[:BASED_ON {role: 'jorf'}]->(archive),
                    (event)-[:USES_POSITION {role: 'dila-assignment'}]->(assignment),
                    (event)-[:USES_POSITION {role: 'hatvp-mandate'}]->(mandate),
                    (event)-[:USES_DECLARATION {role: 'hatvp-declaration'}]->(declaration),
                    (event)-[:USES_DECISION {role: 'jorf-appointment'}]->(decision)
                CREATE (:OutboxMessage {id: event.id, status: 'pending', attempts: 0, availableAt: datetime(), createdAt: datetime()})
                RETURN count(event) AS accepted
            }
            FOREACH (_ IN CASE WHEN $restoreId IS NULL THEN [1] ELSE [] END |
                SET jorfState.governmentIdentityReviewVersion = $reviewVersion,
                    jorfState.governmentIdentityReviewedRevision = coalesce(jorfState.identityEvidenceRevision, 0),
                    jorfState.governmentIdentityDilaDocumentId = directory.id,
                    jorfState.governmentIdentityHatvpDocumentId = hatvp.id)
            RETURN size(candidates) AS candidates, accepted
            """, new { now, restoreId, rule = HatvpGovernmentRule, reviewVersion = HatvpGovernmentReviewVersion }, write: true, token);
        var result = rows.SingleOrDefault();
        return result is null ? (0, 0) : (checked((int)(long)result["candidates"]), checked((int)(long)result["accepted"]));
    }

    private static string HatvpGovernmentIdentityMatch => $$"""
        MATCH (canonical)-[:RESOLVED_FROM]->(link:IdentityLink {active: true, derivationRuleVersion: '{{HatvpGovernmentRule}}'})
        WHERE NOT coalesce(link.reconciliationDisabled, false) AND link.reviewSequence = link.projectedSequence
        MATCH (link)-[:BASED_ON {role: 'dila'}]->(directory:SourceDocument {imported: true, connector: 'dila'}),
            (link)-[:BASED_ON {role: 'hatvp'}]->(hatvp:SourceDocument {imported: true, connector: 'hatvp'}),
            (link)-[:BASED_ON {role: 'jorf'}]->(archive:SourceDocument {imported: true, connector: 'jorf'})
        MATCH (:SourceState {id: 'dila', currentDocumentId: directory.id}),
            (:SourceState {id: 'hatvp', currentDocumentId: hatvp.id})
        WITH DISTINCT canonical, link, directory, hatvp, archive
        MATCH (link)-[:OBSERVED_IDENTITY {role: 'dila'}]->(person:Person),
            (link)-[:OBSERVED_IDENTITY {role: 'declarant'}]->(declarant:Person),
            (link)-[:OBSERVED_IDENTITY {role: 'jorf'}]->(jorf:Person)
        WHERE canonical.id = 'canonical:person:' + person.id
        WITH DISTINCT canonical, link, directory, hatvp, archive, person, declarant, jorf
        MATCH (link)-[:USES_POSITION {role: 'dila-assignment'}]->(assignment:Position),
            (link)-[:USES_POSITION {role: 'hatvp-mandate'}]->(mandate:Position),
            (link)-[:USES_DECLARATION {role: 'hatvp-declaration'}]->(declaration:Declaration),
            (link)-[:USES_DECISION {role: 'jorf-appointment'}]->(decision:Decision)
        WITH *, person AS linkedPerson, coalesce(toLower(assignment.title) IN {{PrimeMinisterTitles}}, false) AS linkedPrimeMinister
        {{GovernmentIdentityCandidates(publicRead: true)}}
        UNWIND candidates AS candidate
        WITH * WHERE candidate.person = person AND candidate.declarant = declarant AND candidate.jorf = jorf AND candidate.archive = archive
            AND candidate.assignment = assignment AND candidate.mandate = mandate AND candidate.declaration = declaration
            AND candidate.decision = decision AND candidate.dilaLocator = link.dilaLocator
            AND candidate.jorfLocator = link.jorfLocator AND candidate.reference = link.officialReference
        WITH canonical, link, person, directory, declarant, declaration, hatvp, jorf, archive, assignment, mandate,
            candidate.declarationProof AS declarationProof, candidate.mandateProof AS mandateProof, candidate.act AS act
        """;
}
