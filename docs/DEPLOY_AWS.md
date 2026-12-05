# Deploying to AWS or an AWS AI Factory

This guide runs the API container on AWS, or on compute inside an
[AWS AI Factory](https://aws.amazon.com/about-aws/global-infrastructure/ai-factories/), so that the LLM judge
and the agents under test can stay inside your own boundary. It is the AWS counterpart of the
[Azure deployment](DEPLOY.md). Unlike Azure, there is no infrastructure-as-code template for AWS: you run the
published container on the platform of your choice, such as Amazon ECS, Amazon EKS or an EC2 instance.

> [!IMPORTANT]
> None of this has been run against an AWS AI Factory or against live Amazon Bedrock. The `bedrock` judge is
> tested against a fake Bedrock endpoint only. AWS's public AI Factory pages don't document endpoint host
> names, API paths or authentication inside a factory, so every one of them is a setting here. Model
> availability varies by geography. AI Factories are an offering for enterprises and governments.

## 1. The container

Use the published image, pinned to a digest or a released `api-v*` tag and mirrored into your own registry
(for example Amazon ECR) if your policy requires it:

```bash
docker pull ghcr.io/charles2ke/agent-chaos-monkey-api:<api-v* tag>
```

Or build it from source; the build context is `backend/`:

```bash
docker build -f backend/ChaosMonkey.Api/Dockerfile -t agent-chaos-monkey-api backend
```

The container listens on port 8080 as a non-root user. Put it behind your load balancer or ingress with HTTPS,
and wire `GET /api/health` (liveness) and `GET /api/health/ready` (readiness) into your platform's probes.

## 2. The judge: keyless Amazon Bedrock

The `bedrock` provider signs every judge request with AWS Signature Version 4, using the default AWS
credential chain, so no Bedrock API key is stored. Attach an IAM role to the workload: an ECS task role, EKS Pod
Identity or an EC2 instance profile. Web identity (IRSA) and IAM Identity Center profiles need the AWS STS and SSO
packages, which the API doesn't include. The role needs `bedrock:InvokeModel` on the model or
inference profile you judge with, for example:

```json
{
  "Version": "2012-10-17",
  "Statement": [
    {
      "Effect": "Allow",
      "Action": "bedrock:InvokeModel",
      "Resource": "<ARN of the foundation model or inference profile>"
    }
  ]
}
```

Then configure the judge:

| Variable | Value |
| --- | --- |
| `Llm__Provider` | `bedrock` |
| `Llm__Region` | The Region to sign for, e.g. `us-west-2`. Falls back to `AWS_REGION` / `AWS_DEFAULT_REGION` |
| `Llm__Model` | A Bedrock model or inference profile ID, or its ARN |
| `Llm__BaseUrl` | Optional. Leave unset for `https://bedrock-runtime.<region>.amazonaws.com`; inside an AI Factory, set the factory's HTTPS Bedrock Runtime endpoint |
| `Llm__MaxTokens` | Output token cap, sent as `inferenceConfig.maxTokens` |

The judge calls `POST <endpoint>/model/<model ID>/converse`, the Bedrock
[Converse API](https://docs.aws.amazon.com/bedrock/latest/APIReference/API_runtime_Converse.html), which takes
the same request for Claude, OpenAI and other Bedrock models. `Llm__ApiKey` is ignored for `bedrock`, and so are
ambient `ANTHROPIC_API_KEY` / `OPENAI_API_KEY` variables. `Llm__BaseUrl` must be HTTPS without
credentials, a query or a fragment.

If your factory exposes Bedrock's Anthropic Messages API or its OpenAI-compatible Chat Completions API with a
Bedrock API key instead, use the `anthropic` provider with `Llm__BaseUrl=https://<factory host>/anthropic/v1`, or
the `openai` provider with `Llm__BaseUrl=https://<factory host>/openai/v1`. Those need `Llm__ApiKey` from your
secret store, and short-term Bedrock API keys expire after at most 12 hours. See
[Inside an AWS AI Factory](../README.md#inside-an-aws-ai-factory).

### Evidence of where judging happened

```bash
curl -s https://<api-host>/api/evaluator
# {"provider":"bedrock","model":"<model ID>","configured":true,
#  "endpointHost":"<factory Bedrock host>","authentication":"aws-iam"}
```

Every run saves the judge's host as `report.evaluatorEndpointHost` next to `report.evaluatorModel`, and the UI
shows it under the verdict. Only the host name is recorded: never a URL, a key or an AWS credential. When the
rule-based judge scored a run, for example because AWS credentials couldn't be resolved, `usedLlm` is `false`,
`evaluatorEndpointHost` is absent and the summary says the LLM judge was unavailable.

## 3. Agents under test inside the factory

Agents hosted in the factory are reached through the same exact-URL allowlists as anywhere else; nothing here
relaxes them. Use HTTPS, with no URL credentials, query strings or fragments:

```bash
LabGateway__Enabled=true
# An agent that takes the harness's own request shape:
LabGateway__AgentEndpoints__0=https://support-agent.factory.example.internal/run
# Or an agent on another platform, allowlisted by its exact endpoint:
LabGateway__Agents__0__Endpoint=https://models.factory.example.internal/openai/v1/chat/completions
LabGateway__Agents__0__Protocol=openai-chat
LabGateway__Agents__0__Model=<model ID>
LabGateway__Agents__0__ApiKey=<from your secret store>
```

Set `LabGateway__PublicBaseUrl` only when a remote agent calls the tool gateway back, and set it to the API's
trusted URL inside the factory network. See
[Opt-in gateway integration](../README.md#opt-in-gateway-integration) and
[Agents on any platform](AGENT_PLATFORMS.md).

## 4. A private certificate authority

If factory endpoints use certificates from a private CA, add the CA to the container's trust store rather than
disabling certificate validation, which the harness never does. Build a derived image:

```dockerfile
FROM ghcr.io/charles2ke/agent-chaos-monkey-api:<api-v* tag>
USER root
COPY factory-root-ca.crt /usr/local/share/ca-certificates/factory-root-ca.crt
RUN update-ca-certificates
USER $APP_UID
```

The file must be a PEM certificate with a `.crt` extension. .NET on Linux reads the system trust store, so the
judge and agent clients then trust the factory endpoints. This derived image was checked only to build. What was
tested end to end, outside a container, is pointing `SSL_CERT_FILE` at a PEM bundle of the system CAs plus a private
CA: the `bedrock` judge then reached a fake Bedrock endpoint over HTTPS with a certificate from that CA.

## 5. Deployment checklist

- [ ] Image pinned to a digest or released tag, mirrored if your policy requires it
- [ ] HTTPS ingress in front of port 8080, with liveness and readiness probes
- [ ] `CHAOS_MONKEY_API_KEY` set from a secret store and `AllowedOrigins__*` limited to your UI origins
      (see [Running Agent Chaos Monkey inside an enterprise](ENTERPRISE.md))
- [ ] Workload IAM role with `bedrock:InvokeModel` on the judge model only, and no `Llm__ApiKey`
- [ ] `Llm__Region`, `Llm__Model` and, inside a factory, `Llm__BaseUrl` set; `/api/evaluator` reports
      `authentication: "aws-iam"` and the expected `endpointHost`
- [ ] Every agent endpoint reviewed as an exact allowlist entry over HTTPS
- [ ] A private CA, if any, added to the image's trust store
