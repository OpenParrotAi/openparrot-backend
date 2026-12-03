# Answer a question after its original run has durably suspended.
POST {{public_base_url}}/api/messages
X-OpenParrot-ApiKey: {{client_api_key}}
Content-Type: application/json
{
  "agentId": "{{e2e_hitl_agent_id}}",
  "userId": "{{e2e_hitl_user_id}}",
  "message": "E2E_HITL_ANSWER_FLOW_V1",
  "channel": "Web",
  "requestedAt": "2026-07-19T08:00:00Z",
  "correlationId": "e2e-hitl-answer-correlation",
  "persistRequestMessageToSession": true,
  "loadConversationHistory": false
}
HTTP 202


GET {{public_base_url}}/api/agents/{{e2e_hitl_agent_id}}/runs?limit=5
X-OpenParrot-ApiKey: {{client_api_key}}
[Options]
retry: 80
retry-interval: 250ms
HTTP 200
[Captures]
answer_run_id: jsonpath "$[0].runId"
[Asserts]
jsonpath "$[0].status" == "WaitingForInput"


GET {{public_base_url}}/api/questions/pending?userId={{e2e_hitl_user_id}}&agentId={{e2e_hitl_agent_id}}&limit=10
X-OpenParrot-ApiKey: {{client_api_key}}
HTTP 200
[Captures]
answer_question_id: jsonpath "$.questions[0].questionId"
[Asserts]
jsonpath "$.questions" count == 1
jsonpath "$.questions[0].runId" == "{{answer_run_id}}"
jsonpath "$.questions[0].state" == "Pending"
jsonpath "$.questions[0].questions[0].header" == "Approval"


GET {{public_base_url}}/api/runs/{{answer_run_id}}/steps
X-OpenParrot-ApiKey: {{client_api_key}}
HTTP 200
[Asserts]
body contains "RunSuspended"


POST {{public_base_url}}/api/channels/Web/questions/{{answer_question_id}}/answer
X-OpenParrot-ApiKey: {{client_api_key}}
Content-Type: application/json
{
  "runId": "{{answer_run_id}}",
  "selectedLabels": [
    "Approve E2E"
  ],
  "customText": null,
  "answers": [
    {
      "questionIndex": 0,
      "selectedLabels": [
        "Approve E2E"
      ],
      "customText": null
    }
  ]
}
HTTP 202
[Asserts]
jsonpath "$.resumed" == true
jsonpath "$.questionId" == "{{answer_question_id}}"


GET {{public_base_url}}/api/questions/pending?userId={{e2e_hitl_user_id}}&agentId={{e2e_hitl_agent_id}}&limit=10
X-OpenParrot-ApiKey: {{client_api_key}}
HTTP 200
[Asserts]
jsonpath "$.questions" count == 0


GET {{public_base_url}}/api/agents/{{e2e_hitl_agent_id}}/runs?limit=5
X-OpenParrot-ApiKey: {{client_api_key}}
[Options]
retry: 80
retry-interval: 250ms
HTTP 200
[Captures]
answer_continuation_run_id: jsonpath "$[0].runId"
[Asserts]
jsonpath "$[0].status" == "Completed"


GET {{public_base_url}}/api/runs/{{answer_continuation_run_id}}/steps
X-OpenParrot-ApiKey: {{client_api_key}}
HTTP 200
[Asserts]
body contains "E2E human-in-the-loop answer resumed v1"


GET {{public_base_url}}/api/runs/{{answer_run_id}}/steps
X-OpenParrot-ApiKey: {{client_api_key}}
HTTP 200
[Asserts]
body contains "RunResumeQueued"


# Dismiss a second durable question and verify its continuation.
POST {{public_base_url}}/api/messages
X-OpenParrot-ApiKey: {{client_api_key}}
Content-Type: application/json
{
  "agentId": "{{e2e_hitl_agent_id}}",
  "userId": "{{e2e_hitl_user_id}}",
  "message": "E2E_HITL_DISMISS_FLOW_V1",
  "channel": "Web",
  "requestedAt": "2026-07-19T08:01:00Z",
  "correlationId": "e2e-hitl-dismiss-correlation",
  "persistRequestMessageToSession": true,
  "loadConversationHistory": false
}
HTTP 202


GET {{public_base_url}}/api/agents/{{e2e_hitl_agent_id}}/runs?limit=5
X-OpenParrot-ApiKey: {{client_api_key}}
[Options]
retry: 80
retry-interval: 250ms
HTTP 200
[Captures]
dismiss_run_id: jsonpath "$[0].runId"
[Asserts]
jsonpath "$[0].status" == "WaitingForInput"


GET {{public_base_url}}/api/questions/pending?userId={{e2e_hitl_user_id}}&agentId={{e2e_hitl_agent_id}}&limit=10
X-OpenParrot-ApiKey: {{client_api_key}}
HTTP 200
[Captures]
dismiss_question_id: jsonpath "$.questions[0].questionId"
[Asserts]
jsonpath "$.questions" count == 1
jsonpath "$.questions[0].runId" == "{{dismiss_run_id}}"
jsonpath "$.questions[0].questions[0].header" == "Dismiss"


POST {{public_base_url}}/api/channels/Web/questions/{{dismiss_question_id}}/dismiss
X-OpenParrot-ApiKey: {{client_api_key}}
Content-Type: application/json
{
  "runId": "{{dismiss_run_id}}"
}
HTTP 202
[Asserts]
jsonpath "$.resumed" == true
jsonpath "$.questionId" == "{{dismiss_question_id}}"


GET {{provider_fixture_base_url}}/__e2e/requests
[Options]
retry: 80
retry-interval: 250ms
HTTP 200
[Asserts]
body contains "The user skipped these questions"


GET {{public_base_url}}/api/agents/{{e2e_hitl_agent_id}}/runs?limit=5
X-OpenParrot-ApiKey: {{client_api_key}}
[Options]
retry: 80
retry-interval: 250ms
HTTP 200
[Captures]
dismiss_continuation_run_id: jsonpath "$[0].runId"
[Asserts]
jsonpath "$[0].status" == "Completed"


GET {{public_base_url}}/api/runs/{{dismiss_continuation_run_id}}/steps
X-OpenParrot-ApiKey: {{client_api_key}}
HTTP 200
[Asserts]
body contains "E2E human-in-the-loop dismiss resumed v1"


# Cancel a third waiting run. Cancellation must not enqueue a continuation.
POST {{public_base_url}}/api/messages
X-OpenParrot-ApiKey: {{client_api_key}}
Content-Type: application/json
{
  "agentId": "{{e2e_hitl_agent_id}}",
  "userId": "{{e2e_hitl_user_id}}",
  "message": "E2E_HITL_CANCEL_FLOW_V1",
  "channel": "Web",
  "requestedAt": "2026-07-19T08:02:00Z",
  "correlationId": "e2e-hitl-cancel-correlation",
  "persistRequestMessageToSession": true,
  "loadConversationHistory": false
}
HTTP 202


GET {{public_base_url}}/api/agents/{{e2e_hitl_agent_id}}/runs?limit=5
X-OpenParrot-ApiKey: {{client_api_key}}
[Options]
retry: 80
retry-interval: 250ms
HTTP 200
[Captures]
cancel_run_id: jsonpath "$[0].runId"
[Asserts]
jsonpath "$[0].status" == "WaitingForInput"


GET {{public_base_url}}/api/questions/pending?userId={{e2e_hitl_user_id}}&agentId={{e2e_hitl_agent_id}}&limit=10
X-OpenParrot-ApiKey: {{client_api_key}}
HTTP 200
[Captures]
cancel_question_id: jsonpath "$.questions[0].questionId"
[Asserts]
jsonpath "$.questions" count == 1
jsonpath "$.questions[0].runId" == "{{cancel_run_id}}"
jsonpath "$.questions[0].questions[0].header" == "Cancel"


POST {{public_base_url}}/api/channels/Web/questions/{{cancel_question_id}}/cancel-run
X-OpenParrot-ApiKey: {{client_api_key}}
Content-Type: application/json
{
  "runId": "{{cancel_run_id}}"
}
HTTP 202
[Asserts]
jsonpath "$.resumed" == false
jsonpath "$.questionId" == "{{cancel_question_id}}"


GET {{public_base_url}}/api/runs/{{cancel_run_id}}
X-OpenParrot-ApiKey: {{client_api_key}}
[Options]
retry: 40
retry-interval: 250ms
HTTP 200
[Asserts]
jsonpath "$.status" == "Failed"
jsonpath "$.failureReason" == "cancelled_by_user"


GET {{public_base_url}}/api/questions/pending?userId={{e2e_hitl_user_id}}&agentId={{e2e_hitl_agent_id}}&limit=10
X-OpenParrot-ApiKey: {{client_api_key}}
HTTP 200
[Asserts]
jsonpath "$.questions" count == 0


# Two resumed paths make two provider turns each; cancellation makes one.
GET {{provider_fixture_base_url}}/__e2e/requests
HTTP 200
[Asserts]
jsonpath "$.requests" count == 5
body contains "E2E_HITL_ANSWER_FLOW_V1"
body contains "Approve E2E"
body contains "E2E_HITL_DISMISS_FLOW_V1"
body contains "The user skipped these questions"
body contains "E2E_HITL_CANCEL_FLOW_V1"
