CREATE TABLE ingestion.mandate_period (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.position_observation(observation_id) ON DELETE CASCADE,
    starts_on date,
    ends_on date,
    start_raw text,
    end_raw text,
    start_precision text CHECK (start_precision IN ('year', 'month', 'day')),
    end_precision text CHECK (end_precision IN ('year', 'month', 'day')),
    start_locator text,
    end_locator text,
    function_start_locator text,
    function_end_locator text,
    CHECK (starts_on IS NOT NULL OR ends_on IS NOT NULL),
    CHECK (starts_on <= ends_on),
    CHECK ((starts_on IS NULL) = (start_precision IS NULL)),
    CHECK ((ends_on IS NULL) = (end_precision IS NULL))
);

CREATE VIEW read_model.position_period AS
SELECT m.observation_id,
       jsonb_build_object('startsOn', m.starts_on, 'endsOn', m.ends_on,
           'startRaw', m.start_raw, 'endRaw', m.end_raw, 'startPrecision', m.start_precision,
           'endPrecision', m.end_precision, 'startLocator', m.start_locator, 'endLocator', m.end_locator) AS mandate_period,
       jsonb_build_object('startsOn', p.effective_from, 'endsOn', p.effective_to,
           'startRaw', p.effective_from_raw, 'endRaw', p.effective_to_raw, 'startPrecision', p.effective_from_precision,
           'endPrecision', p.effective_to_precision, 'startLocator', m.function_start_locator, 'endLocator', m.function_end_locator) AS function_period
FROM ingestion.mandate_period m
JOIN ingestion.position_observation p USING (observation_id);
