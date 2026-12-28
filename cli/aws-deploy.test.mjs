import { test } from 'node:test'
import assert from 'node:assert/strict'
import { mkdtempSync, writeFileSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { spawnSync } from 'node:child_process'
import { fileURLToPath } from 'node:url'

const script = fileURLToPath(new URL('../infra/aws/deploy.sh', import.meta.url))

function deploy(env = {}) {
  const dir = mkdtempSync(join(tmpdir(), 'aws-deploy-test-'))
  try {
    writeFileSync(join(dir, 'aws'), `#!/usr/bin/env bash
case "$*" in
  --version) echo aws-cli/2.0 ;;
  "sts get-caller-identity"*) echo 123456789012 ;;
  *StackStatus*) echo "\${TEST_STACK_STATUS:-UPDATE_COMPLETE}" ;;
  *OriginDomainName*) if [[ "\${TEST_FAIL_CONFIG:-false}" == true ]]; then exit 1; fi; echo "\${TEST_DOMAIN:-None}" ;;
  *OriginCertificateArn*) echo "\${TEST_CERTIFICATE:-None}" ;;
  "ec2 describe-managed-prefix-lists"*) echo pl-example ;;
  *RepositoryUri*) echo example.invalid/repository ;;
  "ecr get-login-password"*) echo 'reached image build' >&2; exit 42 ;;
  *) exit 99 ;;
esac
`, { mode: 0o755 })
    writeFileSync(join(dir, 'docker'), `#!/usr/bin/env bash
if [[ "$1" == version ]]; then echo amd64; else exit 42; fi
`, { mode: 0o755 })
    const cleanEnv = { ...process.env, PATH: `${dir}:${process.env.PATH}`, AWS_REGION: 'test-region' }
    for (const key of ['ORIGIN_DOMAIN_NAME', 'ORIGIN_CERTIFICATE_ARN', 'ALLOW_INSECURE_ORIGIN', 'MODEL_ID', 'TEST_STACK_STATUS', 'TEST_DOMAIN', 'TEST_CERTIFICATE', 'TEST_FAIL_CONFIG']) delete cleanEnv[key]
    return spawnSync('bash', [script], { env: { ...cleanEnv, ...env }, encoding: 'utf8' })
  } finally {
    rmSync(dir, { recursive: true, force: true })
  }
}

test('updates retain a complete HTTPS origin without repeating parameters', () => {
  const result = deploy({ TEST_DOMAIN: 'origin.example.com', TEST_CERTIFICATE: 'arn:aws:acm:region:account:certificate/example' })
  assert.match(result.stderr, /reached image build/)
  assert.doesNotMatch(result.stderr, /Refusing insecure/)
})

test('a missing or incomplete retained HTTPS origin requires explicit opt-in', () => {
  for (const env of [{}, { TEST_DOMAIN: 'origin.example.com' }, { TEST_CERTIFICATE: 'arn:aws:acm:region:account:certificate/example' }]) {
    const result = deploy(env)
    assert.match(result.stderr, /Refusing insecure HTTP/)
    assert.notEqual(result.status, 0)
  }
})

test('a first deployment requires HTTPS or an explicit insecure opt-in', () => {
  const result = deploy({ TEST_STACK_STATUS: 'MISSING', MODEL_ID: 'test-model' })
  assert.match(result.stderr, /Refusing insecure HTTP/)
  assert.notEqual(result.status, 0)
})

test('explicit origin configuration must be complete', () => {
  const result = deploy({ ORIGIN_DOMAIN_NAME: 'origin.example.com', TEST_CERTIFICATE: 'arn:aws:acm:region:account:certificate/example' })
  assert.match(result.stderr, /must be set together/)
  assert.notEqual(result.status, 0)
})

test('a complete explicit HTTPS origin permits an update', () => {
  const result = deploy({ ORIGIN_DOMAIN_NAME: 'origin.example.com', ORIGIN_CERTIFICATE_ARN: 'arn:aws:acm:region:account:certificate/example' })
  assert.match(result.stderr, /reached image build/)
  assert.doesNotMatch(result.stderr, /Refusing insecure/)
})

test('an unreadable retained origin fails closed', () => {
  const result = deploy({ TEST_FAIL_CONFIG: 'true' })
  assert.match(result.stderr, /Could not read the stack's retained origin configuration/)
  assert.notEqual(result.status, 0)
})

test('explicit opt-in permits an existing insecure origin', () => {
  const result = deploy({ ALLOW_INSECURE_ORIGIN: 'true' })
  assert.match(result.stderr, /reached image build/)
  assert.doesNotMatch(result.stderr, /Refusing insecure/)
})
