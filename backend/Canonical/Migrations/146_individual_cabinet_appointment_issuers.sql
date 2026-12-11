-- A standalone appointment carries its cabinet in the article. Collective articles keep their paired heading fields.
ALTER TABLE ingestion.nominal_decision_observation
    DROP CONSTRAINT nominal_decision_observation_check2,
    ADD CONSTRAINT nominal_decision_observation_cabinet_issuer_check CHECK (
        cabinet_issuer IS NULL OR (
            decision_kind = 'nomination' AND effective_on IS NOT NULL AND signed_on IS NOT NULL
            AND (context_excerpt IS NULL) = (context_locator IS NULL)
            AND jsonb_typeof(cabinet_issuer) = 'object'
            AND cabinet_issuer ?& ARRAY['authorityExcerpt', 'authorityLocator', 'signatureExcerpt', 'signatureLocator']
            AND jsonb_typeof(cabinet_issuer->'authorityExcerpt') = 'string'
            AND jsonb_typeof(cabinet_issuer->'authorityLocator') = 'string'
            AND jsonb_typeof(cabinet_issuer->'signatureExcerpt') = 'string'
            AND jsonb_typeof(cabinet_issuer->'signatureLocator') = 'string'
        )
    );
