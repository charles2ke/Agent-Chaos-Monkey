#!/usr/bin/env bash
# Deploys Agent Chaos Monkey to AWS: infrastructure, API image and UI. Run it again to update.
# Walkthrough: docs/DEPLOY_AWS.md
#
#   MODEL_ID             Bedrock model or inference profile ID. Required on the first run.
#   AWS_REGION           Defaults to the Region of your AWS CLI profile.
#   STACK_NAME           Defaults to agent-chaos-monkey.
#   SKIP_MODEL_CHECK     Set to true to skip the one small Bedrock request that proves model access.
#
# Optional template parameters. An unset one keeps its current value:
#   ENABLE_SHARED_HISTORY, ALB_IDLE_TIMEOUT, JUDGE_TIMEOUT_SECONDS, LOG_RETENTION_DAYS, ORIGIN_DOMAIN_NAME,
#   ORIGIN_CERTIFICATE_ARN
#   ORIGIN_READ_TIMEOUT  The first run sets it to your account's CloudFront quota, between 60 and 120 seconds.
set -euo pipefail

die() {
  printf 'error: %s\n' "$*" >&2
  exit 1
}

step() {
  printf '\n==> %s\n' "$*"
}

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
STACK_NAME="${STACK_NAME:-agent-chaos-monkey}"

for tool in aws docker node npm; do
  command -v "$tool" >/dev/null || die "$tool is required."
done
[[ "$(aws --version 2>&1)" == aws-cli/2.* ]] || die "AWS CLI v2 is required."
docker_arch="$(docker version --format '{{.Server.Arch}}' 2>/dev/null)" || die "Docker is not running."
AWS_REGION="${AWS_REGION:-$(aws configure get region || true)}"
[[ -n "$AWS_REGION" ]] || die "Set AWS_REGION."
export AWS_REGION AWS_PAGER=""

account="$(aws sts get-caller-identity --query Account --output text)"
step "Deploying $STACK_NAME to account $account in $AWS_REGION"

if stack_status="$(aws cloudformation describe-stacks --stack-name "$STACK_NAME" \
  --query 'Stacks[0].StackStatus' --output text 2>&1)"; then
  status="$stack_status"
else
  case "$stack_status" in
    *"(ValidationError)"*"Stack with id ${STACK_NAME} does not exist") status=MISSING ;;
    *) die "Could not read the status of stack $STACK_NAME: $stack_status" ;;
  esac
fi
first_run=false
case "$status" in
  MISSING | REVIEW_IN_PROGRESS)
    first_run=true
    [[ -n "${MODEL_ID:-}" ]] || die "Set MODEL_ID to a Bedrock model or inference profile ID."
    ;;
  CREATE_COMPLETE | UPDATE_COMPLETE | UPDATE_ROLLBACK_COMPLETE) ;;
  *) die "Stack $STACK_NAME is $status. Wait for it to finish, or delete it if its creation failed." ;;
esac

# Building for the local architecture avoids emulation, so Apple silicon deploys to ARM64 Fargate.
case "$docker_arch" in
  amd64) cpu_architecture=X86_64 ;;
  arm64) cpu_architecture=ARM64 ;;
  *) die "Unsupported Docker architecture: $docker_arch" ;;
esac

prefix_list="$(aws ec2 describe-managed-prefix-lists \
  --filters Name=prefix-list-name,Values=com.amazonaws.global.cloudfront.origin-facing \
  --query 'PrefixLists[0].PrefixListId' --output text)"
[[ "$prefix_list" == pl-* ]] || die "The CloudFront managed prefix list was not found in $AWS_REGION."

# The longest API request is capped by this quota, so use what the account has. 120 stays below the ALB idle timeout.
origin_read_timeout() {
  local list quota
  for list in list-service-quotas list-aws-default-service-quotas; do
    quota="$(aws service-quotas "$list" --service-code cloudfront --region us-east-1 --output json \
      --query "Quotas[?QuotaName=='Response timeout per origin'].Value | [0]" 2>/dev/null || true)"
    quota="${quota%%.*}"
    if [[ "$quota" =~ ^[0-9]+$ ]] && ((quota >= 60)); then
      echo $((quota < 120 ? quota : 120))
      return
    fi
  done
  echo 60
}

parameters=(
  "CloudFrontPrefixListId=$prefix_list"
  "CpuArchitecture=$cpu_architecture"
)
add_parameter() {
  if [[ -n "$2" ]]; then
    parameters+=("$1=$2")
  fi
}
if [[ "$first_run" == true ]]; then
  ORIGIN_READ_TIMEOUT="${ORIGIN_READ_TIMEOUT:-$(origin_read_timeout)}"
fi
add_parameter OriginReadTimeout "${ORIGIN_READ_TIMEOUT:-}"
add_parameter EnableSharedHistory "${ENABLE_SHARED_HISTORY:-}"
add_parameter AlbIdleTimeout "${ALB_IDLE_TIMEOUT:-}"
add_parameter JudgeTimeoutSeconds "${JUDGE_TIMEOUT_SECONDS:-}"
add_parameter LogRetentionDays "${LOG_RETENTION_DAYS:-}"

origin_domain="${ORIGIN_DOMAIN_NAME:-}"
origin_certificate="${ORIGIN_CERTIFICATE_ARN:-}"
if [[ -n "$origin_domain" || -n "$origin_certificate" ]]; then
  if [[ -z "$origin_domain" || -z "$origin_certificate" ]]; then
    die "ORIGIN_DOMAIN_NAME and ORIGIN_CERTIFICATE_ARN must be set together for an HTTPS origin."
  fi
elif [[ "${ALLOW_INSECURE_ORIGIN:-false}" != true ]]; then
  retained_domain=""
  retained_certificate=""
  if [[ "$first_run" != true ]]; then
    retained_domain="$(aws cloudformation describe-stacks --stack-name "$STACK_NAME" \
      --query "Stacks[0].Parameters[?ParameterKey=='OriginDomainName'].ParameterValue | [0]" --output text)" ||
      die "Could not read the stack's retained origin configuration."
    retained_certificate="$(aws cloudformation describe-stacks --stack-name "$STACK_NAME" \
      --query "Stacks[0].Parameters[?ParameterKey=='OriginCertificateArn'].ParameterValue | [0]" --output text)" ||
      die "Could not read the stack's retained origin configuration."
  fi
  if [[ -z "$retained_domain" || "$retained_domain" == None || -z "$retained_certificate" || "$retained_certificate" == None ]]; then
    die "Refusing insecure HTTP CloudFront origin. Set ORIGIN_DOMAIN_NAME and ORIGIN_CERTIFICATE_ARN for HTTPS, or set ALLOW_INSECURE_ORIGIN=true only for an explicit insecure deployment."
  fi
fi

add_parameter OriginDomainName "$origin_domain"
add_parameter OriginCertificateArn "$origin_certificate"

if [[ -n "${MODEL_ID:-}" ]]; then
  step "Resolving $MODEL_ID to the exact ARNs the task role may invoke"
  if profile="$(aws bedrock get-inference-profile --inference-profile-identifier "$MODEL_ID" \
    --query "[inferenceProfileArn, join(',', models[].modelArn)]" --output text 2>/dev/null)"; then
    IFS=$'\t' read -r profile_arn model_arns <<<"$profile"
  else
    profile_arn=""
    model_arns="$(aws bedrock get-foundation-model --model-identifier "$MODEL_ID" \
      --query modelDetails.modelArn --output text)" ||
      die "$MODEL_ID is neither an inference profile nor a foundation model in $AWS_REGION."
  fi
  printf '%s\n' ${profile_arn:+"$profile_arn"} "${model_arns//,/$'\n'}"
  parameters+=("BedrockModelId=$MODEL_ID" "BedrockModelArns=$model_arns" "BedrockInferenceProfileArn=$profile_arn")

  if [[ "${SKIP_MODEL_CHECK:-false}" != true ]]; then
    step "Sending one small request to $MODEL_ID with your own credentials"
    aws bedrock-runtime converse --model-id "$MODEL_ID" --inference-config maxTokens=64 \
      --messages '[{"role":"user","content":[{"text":"Reply with OK."}]}]' >/dev/null ||
      die "Your account cannot use $MODEL_ID yet. See the prerequisites in docs/DEPLOY_AWS.md."
  fi
fi

deploy() {
  aws cloudformation deploy --stack-name "$STACK_NAME" --template-file "$root/infra/aws/template.yaml" \
    --capabilities CAPABILITY_IAM --no-fail-on-empty-changeset --parameter-overrides "${parameters[@]}" "$@"
}

output() {
  aws cloudformation describe-stacks --stack-name "$STACK_NAME" \
    --query "Stacks[0].Outputs[?OutputKey=='$1'].OutputValue" --output text
}

if [[ "$first_run" == true ]]; then
  # In an account that has never used ECS, CloudFormation can fail to create the cluster until this role exists.
  if ! aws iam get-role --role-name AWSServiceRoleForECS >/dev/null 2>&1; then
    step "Creating the ECS service-linked role"
    aws iam create-service-linked-role --aws-service-name ecs.amazonaws.com >/dev/null
    sleep 15
  fi
  step "Creating the infrastructure with no running task, because its image repository is still empty"
  deploy DesiredCount=0
fi

repository="$(output RepositoryUri)"
image="$repository:$(date -u +%Y%m%d%H%M%S)"
step "Building and pushing $image"
aws ecr get-login-password | docker login --username AWS --password-stdin "${repository%%/*}"
DOCKER_BUILDKIT=1 BUILDX_NO_DEFAULT_ATTESTATIONS=1 docker build --platform "linux/$docker_arch" \
  --file "$root/backend/ChaosMonkey.Api/Dockerfile" --tag "$image" "$root/backend"
docker push "$image"

step "Building the UI with same-origin API calls"
(
  cd "$root/frontend"
  npm ci
  # An explicit empty value also overrides a frontend/.env.production left behind by an Azure deployment.
  env -u VITE_BASE_PATH -u VITE_STATIC_DEMO VITE_API_BASE_URL= npm run build
)

step "Rolling out the API"
deploy "ImageTag=${image##*:}" DesiredCount=1

step "Uploading the UI"
bucket="$(output UiBucketName)"
# Keep older fingerprinted assets available to clients still using a cached index.html.
aws s3 sync "$root/frontend/dist/assets" "s3://$bucket/assets" --only-show-errors \
  --cache-control 'public,max-age=31536000,immutable'
aws s3 sync "$root/frontend/dist" "s3://$bucket" --delete --exclude 'assets/*' --only-show-errors \
  --cache-control no-cache
aws cloudfront create-invalidation --distribution-id "$(output DistributionId)" --paths '/*' >/dev/null

cat <<EOF

UI and API: $(output Url)
Sign in with any user name and the API key as the password. Read the key with:

  aws secretsmanager get-secret-value --region $AWS_REGION --query SecretString --output text \\
    --secret-id $(output ApiKeySecretArn)
EOF
