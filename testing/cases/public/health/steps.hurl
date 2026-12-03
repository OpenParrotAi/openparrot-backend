# The public runner can only reach the ingress and test fixtures.
GET {{public_base_url}}/healthz
HTTP 200
[Asserts]
jsonpath "$.status" == "ok"
jsonpath "$.service" == "connect"


GET {{public_base_url}}/
HTTP 200
[Asserts]
header "Content-Type" contains "text/html"
