# Deploying to AWS or an AWS AI Factory

This guide runs the API container on AWS, or on compute inside an
[AWS AI Factory](https://aws.amazon.com/about-aws/global-infrastructure/ai-factories/), so that the LLM judge
and the agents under test can stay inside your own boundary. It is the AWS counterpart of the
[Azure deployment](DEPLOY.md). For your own AWS account, [one script](#deploy-the-api-and-ui-to-your-aws-account)
deploys the API and the UI. Inside an AI Factory, or on Amazon EKS or EC2, run the published container yourself as
the numbered sections describe.

> [!IMPORTANT]
> None of this has been run against an AWS AI Factory or against live Amazon Bedrock. The `bedrock` judge is
> tested against a fake Bedrock endpoint only. AWS's public AI Factory pages don't document endpoint host
> names, API paths or authentication inside a factory, so every one of them is a setting here. Model
> availability varies by geography. AI Factories are an offering for enterprises and governments.

## Deploy the API and UI to your AWS account

[`infra/aws/deploy.sh`](../infra/aws/deploy.sh) creates one CloudFormation stack from
[`infra/aws/template.yaml`](../infra/aws/template.yaml): the API on ECS Fargate behind a load balancer, the UI in a
private S3 bucket, and one CloudFront distribution that serves both. The judge is Amazon Bedrock through the task's
IAM role, so there is no model key.

> [!WARNING]
> The template passes `cfn-lint`, and the script has run against stand-ins for `aws` and `docker`. The authors have
> **not** deployed either to a live AWS account. Try it in a sandbox account first.

### Before you start

- AWS CLI v2, signed in with permission to create the resources above, including IAM roles
- Docker, running, and Node.js with npm
- Access to a Bedrock model. For an Anthropic model, submit the use case details once per account, in the Bedrock
  console's model catalog. A model sold through AWS Marketplace is enabled by the first request from someone with
  Marketplace permissions. The script sends one small request with your credentials, because the API's role can't
  subscribe.

List the inference profiles you can use as `MODEL_ID`. A foundation model ID works too, if the model supports
on-demand requests. Before the first deployment, also choose a host name you control for the CloudFront-to-ALB
connection and request an issued ACM certificate for that name in the same AWS Region. The hostname must be covered by
the certificate:

```bash
export AWS_REGION=us-west-2
aws bedrock list-inference-profiles --query 'inferenceProfileSummaries[].inferenceProfileId' --output table
```

### Deploy

```bash
export MODEL_ID=<model or inference profile ID>
export ORIGIN_DOMAIN_NAME=origin.example.com
export ORIGIN_CERTIFICATE_ARN=arn:aws:acm:us-west-2:123456789012:certificate/...
infra/aws/deploy.sh
```

The script creates the stack with no running task, pushes the API image to the stack's new ECR repository, starts
the task, and uploads the UI. It prints the URL at the end. After the first deployment, create a DNS CNAME for
`ORIGIN_DOMAIN_NAME` pointing to the stack's `LoadBalancerDnsName` output before using the UI or API. For example:

```bash
aws cloudformation describe-stacks --stack-name agent-chaos-monkey \
  --query "Stacks[0].Outputs[?OutputKey=='LoadBalancerDnsName'].OutputValue" --output text
```

Use the returned load balancer hostname as the CNAME target in the DNS zone for `origin.example.com`.

### Verify

```bash
output() {
  aws cloudformation describe-stacks --stack-name agent-chaos-monkey \
    --query "Stacks[0].Outputs[?OutputKey=='$1'].OutputValue" --output text
}
URL=$(output Url)
KEY=$(aws secretsmanager get-secret-value --secret-id "$(output ApiKeySecretArn)" --query SecretString --output text)

curl -s "$URL/api/health/ready"
curl -s -H "X-Api-Key: $KEY" "$URL/api/evaluator"
```

The second command should report `"provider":"bedrock"` and `"authentication":"aws-iam"`. That shows the
configuration only. To prove that Bedrock answers, run a scenario and check that its report has `usedLlm: true`.

### Use the API key

The stack generates the key, and every API call except the health checks needs it.

- **Browser:** open the URL and sign in with any user name and the key as the password. A CloudFront Function turns
  that into the `X-Api-Key` header. The API checks the key; the UI's static files are not protected by it. If you
  mistype the key, API calls return 401: open a new private window and sign in again.
- **Scripts:** send `X-Api-Key`, as above.
- **Agents that call the tool gateway back:** this template does not enable live agent transports. It leaves the
  Laboratory gateway off and sets no public callback URL or agent allowlist, so you first have to add
  `LabGateway__Enabled`, `LabGateway__PublicBaseUrl` (the stack's HTTPS URL) and the allowed agent endpoints to the
  task's environment (see [Opt-in gateway integration](../README.md#opt-in-gateway-integration)). The callbacks then
  send their run's own token in an `Authorization` header, which passes through CloudFront unchanged.

To change the key, store a new one and restart the task:

```bash
aws secretsmanager put-secret-value --secret-id "$(output ApiKeySecretArn)" --secret-string '<new key>'
aws ecs update-service --cluster "$(output ClusterName)" --service "$(output ServiceName)" --force-new-deployment
```

### Limits to know about

- **Long Laboratory runs can fail with a 504.** A run is one HTTP request, its cells run one after another, and each
  can take up to 90 seconds. CloudFront waits 60 to 120 seconds for the response, depending on your account's
  *Response timeout per origin* quota, which the first deployment looks up. Run fewer cells at a time, or request a higher
  quota and then set `ORIGIN_READ_TIMEOUT` and a larger `ALB_IDLE_TIMEOUT`. The UI itself gives up after 180 seconds.
- **There is exactly one task.** Run sessions are in memory, so an agent's callback that reached a second task would be
  refused. An update stops the old task before starting the new one: expect a short
  outage, and runs in progress are lost.
- **Production deployments must use HTTPS for the CloudFront-to-ALB hop** because plain HTTP sends the API key and
  origin-verification secret in cleartext. Set `ORIGIN_DOMAIN_NAME` and `ORIGIN_CERTIFICATE_ARN` on the first deploy,
  then point that name at the stack's `LoadBalancerDnsName` output with a CNAME record. The API is unavailable until
  the record resolves. The deployment script refuses a cleartext origin unless `ALLOW_INSECURE_ORIGIN=true` is set
  explicitly; use that opt-out only for a knowingly insecure deployment.

  ```bash
  ORIGIN_DOMAIN_NAME=origin.example.com ORIGIN_CERTIFICATE_ARN=<same-Region certificate ARN> infra/aws/deploy.sh
  ```

- **There is no NAT gateway.** The task runs in a public subnet with a public IP address for outbound calls, and its
  security group accepts traffic from the load balancer only. The load balancer accepts only CloudFront's address
  ranges, and only requests with a secret header that this distribution adds.
- **The rate limit applies per viewer address**, which the API reads from the last `X-Forwarded-For` entry.

### Keep a shared Laboratory history

```bash
ENABLE_SHARED_HISTORY=true infra/aws/deploy.sh
```

This mounts an encrypted EFS file system and sets `LabHistory__Path` to it. The file system stays when you turn the
option off or delete the stack. Turning the option on again creates a new, empty one.

### Update

Pull the new code and run the script again. Options you don't set keep their values.

```bash
git pull && infra/aws/deploy.sh
```

### Tear down

This uses the `output` function from [Verify](#verify):

```bash
aws s3 rm "s3://$(output UiBucketName)" --recursive
aws cloudformation delete-stack --stack-name agent-chaos-monkey
aws cloudformation wait stack-delete-complete --stack-name agent-chaos-monkey
```

This also deletes the images, logs and API key. If you enabled shared history, delete its file system separately:

```bash
aws efs describe-file-systems --output text \
  --query "FileSystems[?Name=='agent-chaos-monkey-lab-history'].FileSystemId"
aws efs delete-file-system --file-system-id <file system ID>
```

### What you pay for

The load balancer, the Fargate task and their public IPv4 addresses are billed for as long as the stack exists. The
two secrets, ECR image storage, CloudWatch logs, CloudFront and S3 traffic, Bedrock tokens and the optional EFS
storage come on top. Check current prices in the [AWS Pricing Calculator](https://calculator.aws/).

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
