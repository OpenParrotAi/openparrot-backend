POST {{public_base_url}}/api/auth/login
Content-Type: application/json
{
  "email": "{{admin_email}}",
  "password": "{{admin_password}}",
  "deviceName": "openparrot-e2e-human-in-loop-setup"
}
HTTP 200
[Captures]
access_token: jsonpath "$.accessToken"
refresh_token: jsonpath "$.refreshToken"
[Asserts]
jsonpath "$.user.role" == "Admin"


DELETE {{provider_fixture_base_url}}/__e2e/requests
HTTP 204


PUT {{public_base_url}}/api/admin/settings/providers/OpenAI
Authorization: Bearer {{access_token}}
Content-Type: application/json
{
  "apiKey": "{{provider_api_key}}",
  "enabledModels": [
    "e2e-stable-model"
  ],
  "baseUrl": "{{provider_fixture_base_url}}/v1/chat/completions"
}
HTTP 200
[Asserts]
jsonpath "$.provider" == "OpenAI"
jsonpath "$.hasApiKey" == true
jsonpath "$.enabledModels" contains "e2e-stable-model"


PUT {{public_base_url}}/api/agents/{{e2e_hitl_agent_id}}?createOnly=true
Authorization: Bearer {{access_token}}
Content-Type: application/json
{
  "displayName": "E2E Human-in-the-loop Agent",
  "description": "Agent used only by deterministic durable question contracts.",
  "provider": "OpenAI",
  "model": "e2e-stable-model",
  "toolAllowlist": [],
  "maxToolIterations": 3,
  "allowedToolRiskLevels": [],
  "skillAllowlist": [],
  "delegationAllowlist": [],
  "kind": "UserAgent",
  "ownerUserId": null,
  "ownerUserIdSpecified": true
}
HTTP 200
[Asserts]
jsonpath "$.agentId" == "{{e2e_hitl_agent_id}}"
jsonpath "$.model" == "e2e-stable-model"
jsonpath "$.kind" == "UserAgent"


PUT {{public_base_url}}/api/agents/{{e2e_hitl_agent_id}}/markdown
Authorization: Bearer {{access_token}}
Content-Type: application/json
{
  "markdown": "Follow provider tool calls and continue after user input."
}
HTTP 200
[Asserts]
jsonpath "$.agentId" == "{{e2e_hitl_agent_id}}"
jsonpath "$.markdown" contains "Follow provider tool calls"


POST {{public_base_url}}/api/auth/logout
Content-Type: application/json
{
  "refreshToken": "{{refresh_token}}"
}
HTTP 204
