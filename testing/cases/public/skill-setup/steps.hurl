POST {{public_base_url}}/api/auth/login
Content-Type: application/json
{
  "email": "{{admin_email}}",
  "password": "{{admin_password}}",
  "deviceName": "openparrot-e2e-skill-setup"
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


POST {{public_base_url}}/api/skills
Authorization: Bearer {{access_token}}
Content-Type: application/json
{
  "name": "{{e2e_skill_name}}",
  "description": "A deterministic E2E skill contract.",
  "markdown": "# E2E stable skill\n\nE2E_SKILL_CONTRACT_MARKER_V1\n\nAnswer using the deterministic provider fixture.",
  "synonyms": [
    "e2estable"
  ],
  "availability": "Global",
  "editability": "Global",
  "agentAllowance": "AllowanceRequired",
  "skillType": "UserSkill"
}
HTTP 201
[Asserts]
jsonpath "$.name" == "{{e2e_skill_name}}"
jsonpath "$.markdown" contains "E2E_SKILL_CONTRACT_MARKER_V1"
jsonpath "$.skillType" == "UserSkill"


PUT {{public_base_url}}/api/agents/{{e2e_agent_id}}?createOnly=true
Authorization: Bearer {{access_token}}
Content-Type: application/json
{
  "displayName": "E2E Stable Skill Agent",
  "description": "Agent used only by the deterministic E2E skill contract.",
  "provider": "OpenAI",
  "model": "e2e-stable-model",
  "toolAllowlist": [],
  "maxToolIterations": 3,
  "allowedToolRiskLevels": [],
  "skillAllowlist": [
    "{{e2e_skill_name}}"
  ],
  "delegationAllowlist": [],
  "kind": "UserAgent",
  "ownerUserId": null,
  "ownerUserIdSpecified": true
}
HTTP 200
[Asserts]
jsonpath "$.agentId" == "{{e2e_agent_id}}"
jsonpath "$.model" == "e2e-stable-model"
jsonpath "$.kind" == "UserAgent"
jsonpath "$.skillAllowlist" contains "{{e2e_skill_name}}"


PUT {{public_base_url}}/api/agents/{{e2e_agent_id}}/markdown
Authorization: Bearer {{access_token}}
Content-Type: application/json
{
  "markdown": "Follow explicitly selected skills and return the provider answer."
}
HTTP 200
[Asserts]
jsonpath "$.agentId" == "{{e2e_agent_id}}"
jsonpath "$.markdown" contains "Follow explicitly selected skills"


POST {{public_base_url}}/api/auth/logout
Content-Type: application/json
{
  "refreshToken": "{{refresh_token}}"
}
HTTP 204
