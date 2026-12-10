Task: TRIAGE.

Read the incident and the list of known services in the data sections. Return:

- `category`: a short label for the kind of problem (for example `database`, `deployment`, `capacity`, `dependency`, `network`, `unknown`).
- `suspected_services`: the service keys most likely involved, ordered by suspicion. Use only keys that appear in the `services` data section. Include the incident's own service and any service the description points to. At most 4.
- `severity_assessment`: one of `Low`, `Medium`, `High`, `Critical`, based on the described customer impact.
- `summary`: two or three sentences describing what is known and what is not.
