POST {{session_base_url}}/api/questions
X-OpenParrot-ApiKey: {{internal_api_key}}
Content-Type: application/json
{
  "questionId": "e2e-contract-question",
  "runId": "e2e-contract-run",
  "toolCallId": "e2e-contract-tool-call",
  "agentId": "e2e-contract-agent",
  "userId": "e2e-contract-user",
  "channel": "Web",
  "questions": [
    {
      "header": "Contract",
      "question": "Does the durable question contract work?",
      "type": "single",
      "options": [
        {
          "label": "Yes",
          "description": "Resolve the contract question."
        },
        {
          "label": "No",
          "description": "Reject the contract question."
        }
      ],
      "allowCustom": false
    }
  ],
  "correlationId": "e2e-contract-correlation"
}
HTTP 201
[Asserts]
jsonpath "$.questionId" == "e2e-contract-question"
jsonpath "$.state" == "Pending"
jsonpath "$.notificationId" == "user-question-e2e-contract-question"


# Route reads the same durable record from Session.
GET {{route_base_url}}/api/route/questions/e2e-contract-question
X-OpenParrot-ApiKey: {{internal_api_key}}
HTTP 200
[Asserts]
jsonpath "$.runId" == "e2e-contract-run"
jsonpath "$.state" == "Pending"


GET {{session_base_url}}/api/questions?userId=e2e-contract-user&agentId=e2e-contract-agent&state=Pending&limit=10
X-OpenParrot-ApiKey: {{internal_api_key}}
HTTP 200
[Asserts]
jsonpath "$.questions" count == 1
jsonpath "$.questions[0].questionId" == "e2e-contract-question"


GET {{session_base_url}}/api/questions/e2e-contract-question
X-OpenParrot-ApiKey: {{internal_api_key}}
HTTP 200
[Asserts]
jsonpath "$.questions[0].header" == "Contract"
jsonpath "$.suspendedAt" == null


POST {{session_base_url}}/api/questions/e2e-contract-question/suspend
X-OpenParrot-ApiKey: {{internal_api_key}}
HTTP 200
[Asserts]
jsonpath "$.state" == "Pending"
jsonpath "$.suspendedAt" exists


POST {{session_base_url}}/api/questions/e2e-contract-question/resolve
X-OpenParrot-ApiKey: {{internal_api_key}}
Content-Type: application/json
{
  "state": "Answered",
  "answers": [
    {
      "header": "Contract",
      "selectedLabels": [
        "Yes"
      ],
      "customText": null
    }
  ],
  "resolvedBy": "e2e-contract"
}
HTTP 200
[Asserts]
jsonpath "$.state" == "Answered"
jsonpath "$.answers[0].selectedLabels" contains "Yes"
jsonpath "$.resolvedAt" exists


# The conditional Pending -> resolved transition may only happen once.
POST {{session_base_url}}/api/questions/e2e-contract-question/resolve
X-OpenParrot-ApiKey: {{internal_api_key}}
Content-Type: application/json
{
  "state": "Dismissed",
  "resolvedBy": "e2e-contract-replay"
}
HTTP 409
[Asserts]
jsonpath "$.error" == "not_pending"
jsonpath "$.state" == "Answered"
