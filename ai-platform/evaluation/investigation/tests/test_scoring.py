import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from scoring import SCENARIOS, check_run, summarize, token_delta, token_totals  # noqa: E402

EVIDENCE = {"e1", "e2"}


def task(status="Succeeded", proposal=None, rejected=False):
    return {"status": status, "attempt": 1, "proposal": proposal, "proposalRejected": rejected,
            "modelUsage": [{"step": "TRIAGE", "provider": "openrouter", "model": "m", "fallback": False}] * 3,
            "fallbackUsed": False}


def hypothesis(title, statement="", rank=1, evidence=("e1",), status="Supported", citations=()):
    return {"rank": rank, "status": status, "confidence": 0.8, "title": title, "statement": statement,
            "supportingEvidenceIds": list(evidence), "citations": list(citations)}


def test_every_scenario_has_a_simulation_file():
    datasets = Path(__file__).resolve().parents[4] / "datasets" / "simulated-logs"
    assert {p.stem for p in datasets.glob("*.json")} == set(SCENARIOS)
    assert len(SCENARIOS) >= 3


def test_payment_matcher():
    s = SCENARIOS["payment-db-pool-exhaustion"]
    assert s.names_cause(hypothesis("Database connection pool exhaustion in Payment API"))
    assert not s.names_cause(hypothesis("Order API gateway timeouts"))


def test_inventory_matcher_rejects_the_red_herring():
    s = SCENARIOS["inventory-db-cpu-spike"]
    assert s.names_cause(hypothesis("Inventory database CPU saturation", "A slow query does a full table scan"))
    assert not s.names_cause(hypothesis("Bad Notification API deployment", "Roll back notification-api 3.2.0 to fix inventory CPU"))
    assert not s.names_cause(hypothesis("Inventory API connection leak"))


def test_notification_matcher():
    s = SCENARIOS["notification-third-party-outage"]
    assert s.names_cause(hypothesis("Third-party email provider outage", "mailrelay returns 503"))
    assert not s.names_cause(hypothesis("Notification API faulty deployment", "The faulty release broke sending"))


def test_check_run_scores_validity():
    s = SCENARIOS["payment-db-pool-exhaustion"]
    good = check_run(s, task(proposal={"actionType": "RollbackDeployment", "targetService": "payment-api", "parameters": {}}),
                     [hypothesis("Payment API pool exhaustion", citations=[{"chunkId": "c", "documentId": "d", "text": "t"}])], EVIDENCE)
    assert good["top1_correct"] and good["schema_valid"] and good["evidence_valid"]
    assert good["citations_valid"] and good["proposal_allowlisted"] and good["llm_calls"] == 3

    invented = check_run(s, task(), [hypothesis("Payment API pool exhaustion", evidence=("e9",))], EVIDENCE)
    assert not invented["evidence_valid"]

    rejected = check_run(s, task(rejected=True), [hypothesis("Payment API pool exhaustion")], EVIDENCE)
    assert not rejected["proposal_allowlisted"]

    failed = check_run(s, task(status="Failed"), [], EVIDENCE)
    assert not any(failed[k] for k in ("top1_correct", "schema_valid", "evidence_valid", "proposal_allowlisted"))

    unverified = check_run(s, task(), [hypothesis("Payment API pool exhaustion", evidence=(), status="Unverified")], EVIDENCE)
    assert unverified["evidence_valid"]


def test_summary_thresholds_are_inclusive_and_errors_count_against():
    ok = {"top1_correct": True, "schema_valid": True, "evidence_valid": True, "citations_valid": True,
          "proposal_allowlisted": True, "duration_s": 10, "llm_calls": 4}
    wrong = dict(ok, top1_correct=False)
    assert summarize([ok, ok, ok, ok, wrong])["passed"]                 # 4/5 = 80% passes
    assert not summarize([ok, ok, ok, wrong, wrong])["pass_top1"]       # 3/5 fails
    assert not summarize([ok, ok, ok, ok, {"error": "boom"}])["pass_validity"]
    assert not summarize([])["passed"]


def test_tokens_come_from_the_prometheus_counter():
    before = token_totals('opspilot_llm_tokens_total{provider="openrouter",model="m",kind="input"} 100.0\n'
                          'opspilot_llm_tokens_total{provider="openrouter",model="m",kind="output"} 10.0\n'
                          '# HELP x\n')
    after = token_totals('opspilot_llm_tokens_total{provider="openrouter",model="m",kind="input"} 1100.0\n'
                         'opspilot_llm_tokens_total{provider="gemini",model="g",kind="input"} 50.0\n'
                         'opspilot_llm_tokens_total{provider="openrouter",model="m",kind="output"} 210.0\n')
    assert token_delta(before, after) == {"input": 1050, "output": 200}
