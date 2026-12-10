Task: ROOT-CAUSE HYPOTHESES.

Using the incident, the triage result, the collected evidence, and the retrieved knowledge passages in the data sections, produce between 1 and 4 ranked root-cause hypotheses, most likely first. For each:

- `title`: under 100 characters.
- `statement`: what is believed to be happening and why, in a few sentences, referring to the specific evidence.
- `confidence`: a number from 0 to 1. Do not give high confidence when evidence is thin or contradictory. Consider the red herring: a service that is failing only because it depends on another failing service is usually a symptom, not the cause.
- `supporting_evidence_ids`: the `evidence_id` values (copied exactly) of the evidence that supports the statement. Use an empty list if nothing supports it.
- `cited_chunk_ids`: the `chunk_id` values (copied exactly) of the knowledge passages the statement relies on. Use an empty list if none.

Also set:

- `needs_more_evidence`: true only if `run_info.evidence_loop_available` is true and the evidence is clearly insufficient to rank the hypotheses; otherwise false.
- `additional_services`: service keys from the `services` data section that should be examined in one more evidence pass (only when `needs_more_evidence` is true; otherwise an empty list).
