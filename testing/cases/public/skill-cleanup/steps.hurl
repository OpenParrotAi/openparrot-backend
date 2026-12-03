POST {{public_base_url}}/api/auth/login
Content-Type: application/json
{
  "email": "{{admin_email}}",
  "password": "{{admin_password}}",
  "deviceName": "openparrot-e2e-skill-cleanup"
}
HTTP 200
[Captures]
access_token: jsonpath "$.accessToken"
refresh_token: jsonpath "$.refreshToken"
[Asserts]
jsonpath "$.user.role" == "Admin"


DELETE {{public_base_url}}/api/skills/{{e2e_skill_name}}
Authorization: Bearer {{access_token}}
HTTP 204


DELETE {{public_base_url}}/api/agents/{{e2e_agent_id}}
Authorization: Bearer {{access_token}}
HTTP 204


DELETE {{public_base_url}}/api/admin/settings/providers/OpenAI
Authorization: Bearer {{access_token}}
HTTP 204


DELETE {{provider_fixture_base_url}}/__e2e/requests
HTTP 204


POST {{public_base_url}}/api/auth/logout
Content-Type: application/json
{
  "refreshToken": "{{refresh_token}}"
}
HTTP 204
