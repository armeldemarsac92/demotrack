-- Recheck batches spend more time compiling the expanded proof queries than selecting candidates.
ALTER FUNCTION knowledge.stage_nominal_candidate_evidence(integer) SET jit = off;
