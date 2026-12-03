POST {{public_base_url}}/api/auth/login
Content-Type: application/json
{
  "email": "{{admin_email}}",
  "password": "{{admin_password}}",
  "deviceName": "openparrot-e2e-hurl"
}
HTTP 200
[Captures]
access_token: jsonpath "$.accessToken"
refresh_token: jsonpath "$.refreshToken"
[Asserts]
jsonpath "$.user.email" == "{{admin_email}}"
jsonpath "$.user.role" == "Admin"


GET {{public_base_url}}/api/admin/users
Authorization: Bearer {{access_token}}
HTTP 200
[Asserts]
body contains "{{admin_email}}"


POST {{public_base_url}}/api/admin/users
Authorization: Bearer {{access_token}}
Content-Type: application/json
{
  "email": "e2e-bearer-user@example.test",
  "displayName": "E2E Bearer User",
  "password": "E2e-Bearer-User-Password-123!",
  "role": "User"
}
HTTP 201
[Captures]
created_user_id: jsonpath "$.userId"
[Asserts]
jsonpath "$.email" == "e2e-bearer-user@example.test"
jsonpath "$.role" == "User"


GET {{public_base_url}}/api/users/{{created_user_id}}/vaults
Authorization: Bearer {{access_token}}
[Options]
retry: 60
retry-interval: 500ms
HTTP 200
[Asserts]
jsonpath "$" count == 1
jsonpath "$[0].displayName" == "Personal Vault"
jsonpath "$[0].enabled" == true
jsonpath "$[0].isRuntimePersonalVault" == true
jsonpath "$[0].accessMode" == "readWrite"
jsonpath "$[0].instructionsMarkdown" == ""
jsonpath "$[0].defaultInboxFolder" == null
jsonpath "$[0].templatesFolder" == null
jsonpath "$[0].allowedWriteFolders" count == 0
jsonpath "$[0].deniedFolders" count == 0
jsonpath "$[0].linkStyle" == "wikilink"
jsonpath "$[0].conflictPolicy" == "append"


DELETE {{public_base_url}}/api/admin/users/{{created_user_id}}
Authorization: Bearer {{access_token}}
HTTP 204


POST {{public_base_url}}/api/auth/logout
Content-Type: application/json
{
  "refreshToken": "{{refresh_token}}"
}
HTTP 204
