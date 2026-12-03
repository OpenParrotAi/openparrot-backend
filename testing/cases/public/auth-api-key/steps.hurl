GET {{public_base_url}}/api/llm/providers
HTTP 401


GET {{public_base_url}}/api/llm/providers
X-OpenParrot-ApiKey: invalid-e2e-client-key
HTTP 401


GET {{public_base_url}}/api/llm/providers
X-OpenParrot-ApiKey: {{client_api_key}}
HTTP 200
[Asserts]
jsonpath "$" isList


GET {{public_base_url}}/api/admin/users
X-OpenParrot-ApiKey: {{client_api_key}}
HTTP 403


GET {{public_base_url}}/api/agents/e2e-out-of-allowlist-agent/runs?limit=1
X-OpenParrot-ApiKey: {{client_api_key}}
HTTP 403


# Legacy direct-service paths have no public compatibility alias.
GET {{public_base_url}}/api/settings/providers
X-OpenParrot-ApiKey: {{client_api_key}}
HTTP 404


GET {{public_base_url}}/api/route/runs/not-a-public-run
X-OpenParrot-ApiKey: {{client_api_key}}
HTTP 404


POST {{public_base_url}}/api/route
X-OpenParrot-ApiKey: {{client_api_key}}
HTTP 404
