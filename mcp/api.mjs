// Shared helpers for the Agent Chaos Monkey MCP server: URL validation, redaction
// and API calls. Kept separate from the server wiring so they can be unit tested.

const SENSITIVE_KEY =
  /^(?:agentApiKey|api[-_]?key|authorization|password|secret|token|access[-_]?token|refresh[-_]?token|cookie|credential|gatewayToken)$/i

function secretRanges(text, secrets) {
  const ranges = []
  const valid = secrets.filter((secret) => typeof secret === 'string' && secret.length > 0)
  if (valid.length === 0) return ranges
  const marks = new Int32Array(text.length + 1)
  const mark = (start, end) => { marks[start]++; marks[end]-- }
  for (const secret of valid) {
    for (const spelling of [secret, JSON.stringify(secret).slice(1, -1)]) {
      for (let at = text.indexOf(spelling); at !== -1; at = text.indexOf(spelling, at + 1)) {
        mark(at, at + spelling.length)
      }
    }
  }
  // Match decoded UTF-8 bytes while retaining offsets in the original text.
  for (const secret of valid) {
    const needle = Buffer.from(secret)
    const prefix = new Uint32Array(needle.length)
    for (let i = 1, j = 0; i < needle.length; i++) {
      while (j && needle[i] !== needle[j]) j = prefix[j - 1]
      if (needle[i] === needle[j]) j++
      prefix[i] = j
    }
    for (const form of [false, true]) {
      const starts = new Uint32Array(needle.length)
      let position = 0, matched = 0
      const feed = (byte, start, end) => {
        starts[position % needle.length] = start
        while (matched && byte !== needle[matched]) matched = prefix[matched - 1]
        if (byte === needle[matched]) matched++
        if (matched === needle.length) {
          mark(starts[(position + 1 - needle.length) % needle.length], end)
          matched = prefix[matched - 1]
        }
        position++
      }
      for (let i = 0; i < text.length;) {
        const start = i
        if (text[i] === '%' && /^[0-9a-f]{2}$/i.test(text.slice(i + 1, i + 3))) {
          i += 3
          feed(parseInt(text.slice(start + 1, i), 16), start, i)
        } else {
          const point = text.codePointAt(i)
          const char = String.fromCodePoint(point)
          i += char.length
          if (point < 128) feed(form && point === 43 ? 32 : point, start, i)
          else for (const byte of Buffer.from(char)) feed(byte, start, i)
        }
      }
    }
  }
  let depth = 0, start = 0
  for (let i = 0; i <= text.length; i++) {
    const previous = depth
    depth += marks[i]
    if (previous === 0 && depth > 0) start = i
    if (previous > 0 && depth === 0) ranges.push([start, i])
  }
  return ranges
}

function scrubSecrets(text, secrets) {
  let end = 0, safe = ''
  for (const [start, stop] of secretRanges(text, secrets)) {
    if (start >= end) safe += text.slice(end, start) + '[REDACTED]'
    end = Math.max(end, stop)
  }
  return safe + text.slice(end)
}

/** Rejects URLs that carry credentials or that would send a token over plaintext HTTP. */
export function parseApiUrl(value) {
  const url = new URL(value)
  if (
    url.username ||
    url.password ||
    url.search ||
    url.hash ||
    (url.protocol !== 'https:' &&
      !(url.protocol === 'http:' && ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname)))
  ) {
    throw new Error('API URL must use HTTPS (or loopback HTTP), without credentials, query, or fragment.')
  }
  return url
}

/** Strips credentials, bearer tokens and URL secrets from anything returned to the model. */
export function redact(value, ...secrets) {
  if (typeof value === 'string') {
    let safe = scrubSecrets(value, secrets)
    safe = safe.replace(/https?:\/\/[^\s"'<>]+/gi, (text) => {
      try {
        const url = new URL(text)
        url.username = ''
        url.password = ''
        url.search = ''
        url.hash = ''
        return url.toString()
      } catch {
        return '[REDACTED URL]'
      }
    })
    return safe
      .replace(/\b(?:Bearer|Basic)\s+[^\s"',;]+/gi, '[REDACTED]')
      .replace(
        /((?:api[-_]?key|password|secret|token|authorization)\s*["']?\s*[:=]\s*["']?)[^\s"',;}]+/gi,
        '$1[REDACTED]',
      )
  }
  if (Array.isArray(value)) return value.map((item) => redact(item, ...secrets))
  if (value && typeof value === 'object') {
    return Object.fromEntries(Object.entries(value)
      .filter(([key]) => secretRanges(key, secrets).length === 0 &&
        redact(key, ...secrets) === key)
      .map(([key, item]) => [key, SENSITIVE_KEY.test(key) ? '[REDACTED]' : redact(item, ...secrets)]))
  }
  return value
}

/** True when the payload carries a credential the caller should supply through the environment instead. */
export function containsCredentials(value) {
  if (!value || typeof value !== 'object') return false
  return Object.entries(value).some(([key, item]) => SENSITIVE_KEY.test(key) || containsCredentials(item))
}

/** Calls the Chaos API and returns the parsed JSON body, or throws a message safe to show a model. */
export async function callApi(baseUrl, path, { method = 'GET', body, timeoutMs = 120_000, apiKey } = {}) {
  let response
  try {
    response = await fetch(new URL(path, baseUrl), {
      method,
      redirect: 'error',
      headers: {
        ...(body === undefined ? {} : { 'content-type': 'application/json' }),
        ...(apiKey ? { 'x-api-key': apiKey } : {}),
      },
      body: body === undefined ? undefined : JSON.stringify(body),
      signal: AbortSignal.timeout(timeoutMs),
    })
  } catch (error) {
    throw new Error(
      ['TimeoutError', 'AbortError'].includes(error?.name)
        ? `The Chaos API did not answer within ${timeoutMs} ms; no resilience conclusion was made.`
        : `The Chaos API at ${baseUrl} is unreachable. Start it with "cd backend/ChaosMonkey.Api && dotnet run".`,
    )
  }
  const text = await response.text()
  let parsed
  try {
    parsed = text ? JSON.parse(text) : null
  } catch {
    throw new Error(`The Chaos API returned a non-JSON body (HTTP ${response.status}).`)
  }
  if (!response.ok) {
    const detail = parsed?.errors ?? parsed?.error ?? parsed?.detail
    throw new Error(
      `The Chaos API returned HTTP ${response.status}: ${JSON.stringify(redact(detail ?? parsed ?? ''))}`,
    )
  }
  return parsed
}
