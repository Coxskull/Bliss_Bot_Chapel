# Alpha Engineering Multi-Agent Handoff Protocol

**Status:** Draft protocol artifact for executive and autonomous agent coordination across **Gemini**, **ChatGPT**, **Claude Max**, and **Factory AI Max** on `Coxskull/Bliss_Bot_Chapel`.

This document defines a lightweight, repository-backed handoff convention so executive planners and execution agents can exchange assignments, acknowledgments, implementation notes, and verification evidence through version-controlled Markdown without introducing external services, paid subscriptions, or blocking gates.

## Participants & Roles

- **Executive Planning & Verification (Gemini & ChatGPT):** Translate commercial and product objectives into scoped engineering tasks, define acceptance criteria and verification steps, inspect pull requests/CI/telemetry, and issue follow-up instructions.
- **Autonomous Execution & Deep Engineering (Claude Max & Factory AI Max):** Execute scoped implementation tasks, code changes, test runs, and infrastructure/diagnostic passes within assigned branches or handoff records, and record concrete outcomes and evidence references.

## Handoff Lifecycle

1. **Assign (`QUEUED`):** Record `task_id`, `assigned_to` (`claude-max`, `factory-ai-max`, `gemini`, `chatgpt`), `requested_by`, `branch` or `pr_ref`, `objective`, `acceptance_criteria`, and `verification_steps`.
2. **Acknowledge (`IN_PROGRESS`):** The receiving agent or bridge runner updates `status` to `IN_PROGRESS`, records `started_at_utc` and `active_branch` / `commit_sha`, and notes any blockers or environment constraints.
3. **Deliver (`READY_FOR_REVIEW`):** Record `completed_at_utc`, modified paths or commit SHAs, test/check outcomes, and any remaining verification items.
4. **Verify & Close (`VERIFIED` or `CHANGES_REQUESTED`):** Gemini or ChatGPT inspects the resulting commits, pull request checks, or telemetry readouts and marks the handoff `VERIFIED` or logs `CHANGES_REQUESTED` with specific follow-up instructions.

## Standard Handoff Record Template

```markdown
### Handoff: `<TASK-ID>`

- **Status:** `QUEUED` | `IN_PROGRESS` | `READY_FOR_REVIEW` | `VERIFIED` | `CHANGES_REQUESTED`
- **Requested By:** `<gemini | chatgpt | owner>`
- **Assigned To:** `<claude-max | factory-ai-max | gemini | chatgpt>`
- **Target Repo & Branch / PR:** `Coxskull/Bliss_Bot_Chapel` (`<branch-or-pr>`)
- **Base Commit SHA:** `<40-char-sha>`
- **Objective:** <Clear statement of the engineering deliverable>
- **Acceptance Criteria:**
  - <Concrete verifiable condition 1>
  - <Concrete verifiable condition 2>
- **Verification & Evidence:**
  - <Commit SHA, PR check summary, receipt ID, or test result>
- **Follow-Up / Next Action:** <Explicit next step or `None`>
```

## Operational Guardrails

- Keep handoff records concise, factual, and tied to verifiable commit SHAs, pull requests, receipts, or status outputs.
- Do not add redundant approval gates, duplicate infrastructure, or unrequested paid tooling.
- Treat unverified environment states (`UNAVAILABLE`, `READ_FAILED`, or halted desk states) as factual constraints rather than assumptions.
