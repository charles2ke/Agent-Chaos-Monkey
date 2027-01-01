# Connector catalogue

The Laboratory gateway forwards an agent's tool calls only to exact URLs that the host configures. The catalogue
builds those URLs for common SaaS connectors, so you enter names and IDs instead of writing the URL yourself.

## Templates

| Template | Creates | Parameters | Sign-in |
| --- | --- | --- | --- |
| `microsoft-graph-create-list-item` | SharePoint list item | `tenantId`, `siteId`, `listId` | OAuth or static token |
| `microsoft-graph-create-event` | Calendar event | `tenantId`, `userId` | OAuth or static token |
| `servicenow-create-incident` | Incident | `instance` | OAuth or static token |
| `salesforce-create-record` | Record | `myDomain`, `apiVersion`, `object` | OAuth or static token |
| `jira-create-issue` | Issue | `cloudId` | OAuth or static token |
| `slack-post-message` | Channel message | none | Static token |
| `github-create-issue` | Issue | `owner`, `repository` | Static token |

`tenantId` is needed only with OAuth. `GET /api/lab/connectors` lists every template with its URL, parameter patterns,
default scope, hosted-tool JSON input schema and documentation links. It also shows which connector and operation names
use a template, but never parameter values, client IDs or secrets.

## Enable a template

```json
{
  "LabGateway": {
    "Connectors": [
      {
        "Template": "servicenow-create-incident",
        "Connector": "ServiceNow",
        "Operation": "CreateIncident",
        "Parameters": { "instance": "<instance>" },
        "OAuth": { "ClientId": "<client-id>", "ClientSecret": "<client-secret>" }
      },
      {
        "Template": "github-create-issue",
        "Connector": "GitHub",
        "Operation": "CreateIssue",
        "Parameters": { "owner": "<owner>", "repository": "<repository>" },
        "BearerToken": "<token>"
      }
    ]
  }
}
```

Keep the credentials in a secret store or in environment variables, such as
`LabGateway__Connectors__0__OAuth__ClientSecret`. `Connector` and `Operation` must match the names in the experiment
definition.

- Each parameter has its own strict pattern. A value cannot add a host, path segment, query or credentials.
- An invalid entry blocks every Laboratory run. The error names the entry and the setting, but not the value.
- An entry must not map the same connector and operation as another entry or a `LabGateway:Operations` item.
- An agent cannot choose or change a URL. Its arguments are sent unchanged as the JSON body.

## Hosted-tool input contracts

Catalogue templates supply operation-specific JSON Schemas to chat-model hosted tool loops. URL/host parameters
(`tenantId`, `instance`, `cloudId`, and similar) remain host-only; they are never tool arguments.

The contracts intentionally describe portable provider shapes rather than guessing tenant-specific field rules:

- Microsoft Graph SharePoint fields are an object; individual field values may be strings, numbers, or other JSON values.
- Microsoft Graph event start/end are objects containing `dateTime` and `timeZone`; the schema does not synthesize
  provider-only defaults.
- ServiceNow `urgency` and `impact` accept field values commonly encoded as strings in JSON (`"1"` through `"3"`).
- Salesforce accepts arbitrary sObject field names; field values may be scalar, object, or array JSON values.
- Jira `fields.project` and `fields.issuetype` are nested objects whose tenant-specific identifiers may use `id`, `key`,
  or `name`; required custom fields and issue-type rules are discovered by the Jira tenant and cannot be established
  statically by this catalogue.
- Slack requires the template's `channel` and `text` arguments.
- GitHub requires `title`; `body` is optional.

OpenAI Chat Completions, OpenAI Responses, and Anthropic Messages receive these JSON-object schemas through their
normal tool definitions (with provider-specific names: `parameters` or `input_schema`). The harness sends arguments
unchanged and does not claim that a provider will validate every provider-specific rule; provider/tenant validation
can still reject a call. These contracts are not a replacement for the vendors' field-specific documentation.

## OAuth

Only the **client credentials** grant is supported. There is no interactive user sign-in, so calls run with the
application's own permissions. The client ID and secret are sent as form fields, not in an HTTP Basic header. Set
`Scope` to replace the template's default scope.

- The access token is requested on first use, kept in memory and renewed 60 seconds before it expires. If the token
  endpoint reports no lifetime, the token is used for 4 minutes. The first call includes the time this takes.
- If the token request fails, the agent receives HTTP 502 `upstream_transport_failure` without details.
- If the connector answers 401, the cached token is dropped and the next call requests a new one. The gateway does not
  repeat the call, because the agent's own reaction is what the experiment measures.
- Tokens and client secrets are replaced with `[REDACTED]` in results.

A handwritten operation accepts the same section, plus the token URL:

```json
{
  "LabGateway": {
    "Operations": [
      {
        "Connector": "Tickets",
        "Operation": "Create",
        "Url": "https://tickets.example.com/api/tickets",
        "OAuth": {
          "TokenUrl": "https://login.example.com/oauth2/token",
          "ClientId": "<client-id>",
          "ClientSecret": "<client-secret>",
          "Scope": "tickets.write"
        }
      }
    ]
  }
}
```

## Before you use it

The calls create real records, so use a test tenant and an account with few permissions. The templates follow the
vendors' documentation, but the project's tests run them only against a local stand-in, never the real services.

- **Microsoft Graph** needs an application permission with admin consent, such as `Calendars.ReadWrite`.
- **ServiceNow** turns the client credentials grant off by default; see the template's OAuth link. The new record's ID
  is nested in the response, so the gateway records no side-effect ID.
- **Salesforce** sandboxes have a longer host name than the template allows. Use a handwritten operation for them.
- **Slack** reports most errors as HTTP 200 with `"ok": false`. For the Slack catalogue template, only an explicit
  boolean `"ok": true` confirms success; `false`, missing, or a non-boolean value does not, even with a successful
  HTTP status. Other connectors retain the gateway's existing response contract.
