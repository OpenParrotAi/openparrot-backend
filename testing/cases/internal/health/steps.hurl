GET {{connect_base_url}}/healthz
HTTP 200
[Asserts]
jsonpath "$.status" == "ok"
jsonpath "$.service" == "connect"


GET {{identity_base_url}}/healthz
HTTP 200
[Asserts]
jsonpath "$.status" == "ok"
jsonpath "$.service" == "identity"


GET {{route_base_url}}/healthz
HTTP 200
[Asserts]
jsonpath "$.status" == "ok"
jsonpath "$.service" == "route"


GET {{session_base_url}}/healthz
HTTP 200
[Asserts]
jsonpath "$.status" == "ok"
jsonpath "$.service" == "session"


GET {{settings_base_url}}/healthz
HTTP 200
[Asserts]
jsonpath "$.status" == "ok"
jsonpath "$.service" == "settings"


GET {{connect_base_url}}/openapi/v1.json
HTTP 200
[Asserts]
jsonpath "$.openapi" startsWith "3."


GET {{identity_base_url}}/openapi/v1.json
HTTP 200
[Asserts]
jsonpath "$.openapi" startsWith "3."


GET {{route_base_url}}/openapi/v1.json
HTTP 200
[Asserts]
jsonpath "$.openapi" startsWith "3."


GET {{session_base_url}}/openapi/v1.json
HTTP 200
[Asserts]
jsonpath "$.openapi" startsWith "3."


GET {{settings_base_url}}/openapi/v1.json
HTTP 200
[Asserts]
jsonpath "$.openapi" startsWith "3."

