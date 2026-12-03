SHELL := /bin/bash

RUN ?= smoke
ROOT := ..
ENV_FILE := config/e2e.env
BASE_COMPOSE := ../docker/compose.local-source.yml
E2E_COMPOSE := compose/docker-compose.e2e.yml
COMPOSE := docker compose --env-file $(ENV_FILE) -f $(BASE_COMPOSE) -f $(E2E_COMPOSE)
EVAL_OPTIONS = $(if $(BASELINE),--baseline "$(BASELINE)",) $(if $(PROFILES),--profile "$(PROFILES)",) $(if $(SCENARIOS),--scenario "$(SCENARIOS)",) $(if $(EVAL_OUTPUT),--output "$(EVAL_OUTPUT)",)

export COMPOSE_PROJECT_NAME ?= openparrot-e2e-local
export OPENPARROT_E2E_RUN_ID ?= local
export E2E_REPORT_RUN_ID ?= interactive

.PHONY: doctor config list coverage coverage-strict validate-setup \
	provision-setup release-preflight eval-test eval-validate eval-run eval-compare up execute run \
	schema-readonly security-egress security-egress-egress-only \
	security-egress-config logs status down

doctor:
	@command -v docker >/dev/null
	@command -v python3 >/dev/null
	@docker compose version
	@python3 --version
	@$(COMPOSE) config --quiet
	@python3 runner/coverage.py
	@python3 runner/run.py --run $(RUN) --list

config:
	@$(COMPOSE) config

list:
	@python3 runner/run.py --run $(RUN) --list

coverage:
	@python3 runner/coverage.py

coverage-strict:
	@python3 runner/coverage.py --strict

validate-setup:
	@python3 runner/setup_manifest.py setups/release-reference-v1/setup.json

provision-setup: validate-setup
	@test -n "$(BASE_URL)" || (echo "BASE_URL is required" >&2; exit 2)
	@test -n "$(EVIDENCE_OUT)" || (echo "EVIDENCE_OUT is required" >&2; exit 2)
	@python3 runner/provision_setup.py setups/release-reference-v1/setup.json \
		--base-url "$(BASE_URL)" --evidence-out "$(EVIDENCE_OUT)"

release-preflight: validate-setup
	@test -n "$(CANDIDATE_LOCK)" || (echo "CANDIDATE_LOCK is required" >&2; exit 2)
	@python3 runner/candidate_lock.py "$(CANDIDATE_LOCK)" $(if $(EXPECTED_CANDIDATE_REVISION),--expect-revision "$(EXPECTED_CANDIDATE_REVISION)",)
	@python3 runner/run.py --run release --list
	@python3 runner/coverage.py --strict

eval-test:
	@python3 -m unittest unit.test_evaluations -v

eval-validate:
	@test -n "$(SUITE)" || (echo "SUITE is required" >&2; exit 2)
	@python3 runner/evaluation_manifest.py "evaluations/$(SUITE)/suite.json"

eval-run: eval-validate
	@test -n "$(CANDIDATE_LOCK)" || (echo "CANDIDATE_LOCK is required" >&2; exit 2)
	@python3 runner/evaluation.py --suite "$(SUITE)" --candidate-lock "$(CANDIDATE_LOCK)" $(EVAL_OPTIONS)

eval-compare:
	@test -n "$(BASELINE)" || (echo "BASELINE is required" >&2; exit 2)
	@test -n "$(RESULT)" || (echo "RESULT is required" >&2; exit 2)
	@python3 runner/evaluation_report.py --baseline "$(BASELINE)" --result "$(RESULT)" $(if $(COMPARE_OUT),--out "$(COMPARE_OUT)",)

up:
	@$(COMPOSE) up -d --build --wait

execute:
	@python3 runner/run.py --run $(RUN)

run:
	@runner/lifecycle.sh $(RUN)

schema-readonly:
	@runner/lifecycle.sh schema-readonly

security-egress:
	@security-egress/run.sh

security-egress-egress-only:
	@security-egress/run.sh --egress-only

security-egress-config:
	@security-egress/run.sh --config

logs:
	@$(COMPOSE) logs --no-color

status:
	@$(COMPOSE) ps

down:
	@$(COMPOSE) down --volumes --remove-orphans
