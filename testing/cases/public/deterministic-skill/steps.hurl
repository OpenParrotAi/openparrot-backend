POST {{public_base_url}}/api/messages
X-OpenParrot-ApiKey: {{client_api_key}}
Content-Type: application/json
{
  "agentId": "{{e2e_agent_id}}",
  "userId": "{{e2e_user_id}}",
  "message": "/e2estable E2E_SKILL_STABILITY_REQUEST",
  "channel": "Web",
  "requestedAt": "2026-07-18T12:00:00Z",
  "correlationId": "e2e-stable-skill-correlation",
  "persistRequestMessageToSession": true,
  "loadConversationHistory": false
}
HTTP 202
[Asserts]
jsonpath "$.agentId" == "{{e2e_agent_id}}"
jsonpath "$.requestId" exists


# The agent is unique to this fresh stack, so its newest run is this request.
GET {{public_base_url}}/api/agents/{{e2e_agent_id}}/runs?limit=1
X-OpenParrot-ApiKey: {{client_api_key}}
[Options]
retry: 60
retry-interval: 500ms
HTTP 200
[Captures]
run_id: jsonpath "$[0].runId"
[Asserts]
jsonpath "$[0].status" == "Completed"


GET {{public_base_url}}/api/runs/{{run_id}}
X-OpenParrot-ApiKey: {{client_api_key}}
HTTP 200
[Asserts]
jsonpath "$.status" == "Completed"
jsonpath "$.failureReason" == null


GET {{public_base_url}}/api/runs/{{run_id}}/steps
X-OpenParrot-ApiKey: {{client_api_key}}
HTTP 200
[Asserts]
body contains "E2E_SKILL_CONTRACT_MARKER_V1"
body contains "E2E deterministic skill response v1"


# The fixture only returns the golden response when both the skill marker and
# user request reached the OpenAI-compatible request.
GET {{provider_fixture_base_url}}/__e2e/requests
HTTP 200
[Asserts]
jsonpath "$.requests" count == 1
body contains "E2E_SKILL_CONTRACT_MARKER_V1"
body contains "E2E_SKILL_STABILITY_REQUEST"
