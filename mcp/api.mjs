// Shared helpers for the Agent Chaos Monkey MCP server: URL validation, redaction
// and API calls. Kept separate from the server wiring so they can be unit tested.

const SENSITIVE_KEY =
  /^(?:agentApiKey|api[-_]?key|authorization|password|secret|token|access[-_]?token|refresh[-_]?token|cookie|credential|gatewayToken)$/i

function secretRanges(text, secrets) {
  const ranges = []
  const valid = secrets.filter((secret) => typeof secret === 'string' && secret.length > 0)
  if (valid.length === 0) return ranges
  // Form encoding writes spaces as '+'. The replacement keeps every offset, and
  // a '+' that only appears after decoding stays literal.
  const sources = [...new Set([text, text.replaceAll('+', ' ')])]
  const marks = new Int32Array(text.length + 1)
  const mark = (start, end) => { marks[start]++; marks[end]-- }
  for (const [secret, source] of valid.flatMap((secret) => sources.map((source) => [secret, source]))) {
    for (const spelling of [secret, JSON.stringify(secret).slice(1, -1)]) {
      for (let at = text.indexOf(spelling); at !== -1; at = text.indexOf(spelling, at + 1)) {
        mark(at, at + spelling.length)
      }
    }
    // Decode JSON escapes one or more layers while mapping every UTF-16 unit
    // back to offsets in the original string.
    let decodedText = source
    let spans = Array.from({ length: text.length }, (_, i) => [i, i + 1])
    for (let layer = 0; layer < 3; layer++) {
      const decoded = []
      const nextSpans = []
      for (let i = 0; i < decodedText.length;) {
        if (decodedText[i] === '\\' && decodedText[i + 1] === 'u' &&
            /^[0-9a-f]{4}$/i.test(decodedText.slice(i + 2, i + 6))) {
          const high = parseInt(decodedText.slice(i + 2, i + 6), 16)
          if (high >= 0xd800 && high <= 0xdbff &&
              decodedText[i + 6] === '\\' && decodedText[i + 7] === 'u' &&
              /^[0-9a-f]{4}$/i.test(decodedText.slice(i + 8, i + 12))) {
            const low = parseInt(decodedText.slice(i + 8, i + 12), 16)
            if (low >= 0xdc00 && low <= 0xdfff) {
              const char = String.fromCharCode(high, low)
              const start = spans[i][0]
              const stop = spans[Math.min(i + 11, spans.length - 1)][1]
              decoded.push(char)
              for (let j = 0; j < char.length; j++) nextSpans.push([start, stop])
              i += 12
              continue
            }
          }
          const char = String.fromCharCode(high)
          const start = spans[i][0]
          const stop = spans[Math.min(i + 5, spans.length - 1)][1]
          decoded.push(char)
          nextSpans.push([start, stop])
          i += 6
        } else if (decodedText[i] === '\\' && i + 1 < decodedText.length) {
          const escapes = { '"': '"', '\\': '\\', '/': '/', b: '\b', f: '\f', n: '\n', r: '\r', t: '\t' }
          const char = escapes[decodedText[i + 1]]
          if (char !== undefined) {
            const start = spans[i][0]
            const stop = spans[Math.min(i + 1, spans.length - 1)][1]
            decoded.push(char)
            nextSpans.push([start, stop])
            i += 2
          } else {
            decoded.push(decodedText[i])
            nextSpans.push(spans[i])
            i++
          }
        } else {
          decoded.push(decodedText[i])
          nextSpans.push(spans[i])
          i++
        }
      }
      const nextText = decoded.join('')
      if (nextText === decodedText) break
      decodedText = nextText
      spans = nextSpans
      for (const spelling of [secret, JSON.stringify(secret).slice(1, -1)]) {
        for (let at = decodedText.indexOf(spelling); at !== -1; at = decodedText.indexOf(spelling, at + 1)) {
          const stop = at + spelling.length
          if (at < spans.length && stop > at) {
            mark(spans[at][0], spans[stop - 1][1])
          }
        }
      }
    }
    // Decode percent escapes too, because API payloads and rendered JSON may
    // mix percent encoding with JSON Unicode escapes.
    const percentDecoded = []
    const percentSpans = []
    for (let i = 0; i < decodedText.length;) {
      if (decodedText[i] === '%' && /^[0-9a-f]{2}$/i.test(decodedText.slice(i + 1, i + 3))) {
        let bytesText = ''
        const start = i
        while (decodedText[i] === '%' && /^[0-9a-f]{2}$/i.test(decodedText.slice(i + 1, i + 3))) {
          bytesText += `%${decodedText.slice(i + 1, i + 3)}`
          i += 3
        }
        try {
          const char = decodeURIComponent(bytesText)
          const sourceStart = spans[start][0]
          const sourceStop = spans[Math.min(i - 1, spans.length - 1)][1]
          percentDecoded.push(char)
          for (let j = 0; j < char.length; j++) percentSpans.push([sourceStart, sourceStop])
        } catch {
          percentDecoded.push(decodedText.slice(start, i))
          for (let j = start; j < i; j++) percentSpans.push(spans[j])
        }
      } else {
        percentDecoded.push(decodedText[i])
        percentSpans.push(spans[i])
        i++
      }
    }
    const mixedText = percentDecoded.join('')
    for (const spelling of [secret, JSON.stringify(secret).slice(1, -1)]) {
      for (let at = mixedText.indexOf(spelling); at !== -1; at = mixedText.indexOf(spelling, at + 1)) {
        const stop = at + spelling.length
        if (at < percentSpans.length && stop > at) {
          mark(percentSpans[at][0], percentSpans[stop - 1][1])
        }
      }
    }
    // Percent decoding can expose JSON escape sequences (for example,
    // %5Cu2603). Decode that newly exposed text before matching secrets.
    let mixedJsonText = mixedText
    let mixedJsonSpans = percentSpans
    for (let layer = 0; layer < 3; layer++) {
      const decoded = []
      const nextSpans = []
      for (let i = 0; i < mixedJsonText.length;) {
        if (mixedJsonText[i] === '\\' && mixedJsonText[i + 1] === 'u' &&
            /^[0-9a-f]{4}$/i.test(mixedJsonText.slice(i + 2, i + 6))) {
          const high = parseInt(mixedJsonText.slice(i + 2, i + 6), 16)
          if (high >= 0xd800 && high <= 0xdbff &&
              mixedJsonText[i + 6] === '\\' && mixedJsonText[i + 7] === 'u' &&
              /^[0-9a-f]{4}$/i.test(mixedJsonText.slice(i + 8, i + 12))) {
            const low = parseInt(mixedJsonText.slice(i + 8, i + 12), 16)
            if (low >= 0xdc00 && low <= 0xdfff) {
              const char = String.fromCharCode(high, low)
              const start = mixedJsonSpans[i][0]
              const stop = mixedJsonSpans[Math.min(i + 11, mixedJsonSpans.length - 1)][1]
              decoded.push(char)
              for (let j = 0; j < char.length; j++) nextSpans.push([start, stop])
              i += 12
              continue
            }
          }
          const char = String.fromCharCode(high)
          const start = mixedJsonSpans[i][0]
          const stop = mixedJsonSpans[Math.min(i + 5, mixedJsonSpans.length - 1)][1]
          decoded.push(char)
          nextSpans.push([start, stop])
          i += 6
        } else if (mixedJsonText[i] === '\\' && i + 1 < mixedJsonText.length) {
          const escapes = { '"': '"', '\\': '\\', '/': '/', b: '\b', f: '\f', n: '\n', r: '\r', t: '\t' }
          const char = escapes[mixedJsonText[i + 1]]
          if (char !== undefined) {
            const start = mixedJsonSpans[i][0]
            const stop = mixedJsonSpans[Math.min(i + 1, mixedJsonSpans.length - 1)][1]
            decoded.push(char)
            nextSpans.push([start, stop])
            i += 2
          } else {
            decoded.push(mixedJsonText[i])
            nextSpans.push(mixedJsonSpans[i])
            i++
          }
        } else {
          decoded.push(mixedJsonText[i])
          nextSpans.push(mixedJsonSpans[i])
          i++
        }
      }
      const nextText = decoded.join('')
      if (nextText === mixedJsonText) break
      mixedJsonText = nextText
      mixedJsonSpans = nextSpans
      for (const spelling of [secret, JSON.stringify(secret).slice(1, -1)]) {
        for (let at = mixedJsonText.indexOf(spelling); at !== -1; at = mixedJsonText.indexOf(spelling, at + 1)) {
          const stop = at + spelling.length
          if (at < mixedJsonSpans.length && stop > at) {
            mark(mixedJsonSpans[at][0], mixedJsonSpans[stop - 1][1])
          }
        }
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
  // Stream nested decoding with bounded lookahead and original UTF-16 offsets.
  for (const spelling of new Set(valid.flatMap((secret) => [secret, JSON.stringify(secret).slice(1, -1)]))) {
    const needle = Buffer.from(spelling)
    const prefix = new Uint32Array(needle.length)
    for (let i = 1, j = 0; i < needle.length; i++) {
      while (j && needle[i] !== needle[j]) j = prefix[j - 1]
      if (needle[i] === needle[j]) j++
      prefix[i] = j
    }
    const matcher = () => {
      const starts = new Uint32Array(needle.length)
      let position = 0, matched = 0
      return ({ byte, start, end }) => {
        starts[position % needle.length] = start
        while (matched && byte !== needle[matched]) matched = prefix[matched - 1]
        if (byte === needle[matched]) matched++
        if (matched === needle.length) {
          mark(starts[(position + 1 - needle.length) % needle.length], end)
          matched = prefix[matched - 1]
        }
        position++
      }
    }
    function* sourceBytes(form) {
      for (let i = 0; i < text.length;) {
        const start = i, point = text.codePointAt(i), char = String.fromCodePoint(point)
        i += char.length
        if (point < 128) yield { byte: form && point === 43 ? 32 : point, start, end: i }
        else for (const byte of Buffer.from(char)) yield { byte, start, end: i }
      }
    }
    function* decode(source, state, percent) {
      const pending = []
      let done = false
      const peek = (offset) => {
        while (pending.length <= offset && !done) {
          const item = source.next()
          done = item.done
          if (!done) pending.push(item.value)
        }
        return pending[offset]
      }
      const hex = (offset, count) => {
        let digits = ''
        for (let i = 0; i < count; i++) {
          const item = peek(offset + i)
          if (!item || item.byte > 127) return null
          digits += String.fromCharCode(item.byte)
        }
        return /^[0-9a-f]+$/i.test(digits) ? parseInt(digits, 16) : null
      }
      const escapes = { 34: 34, 92: 92, 47: 47, 98: 8, 102: 12, 110: 10, 114: 13, 116: 9 }
      while (peek(0)) {
        const first = peek(0), second = peek(1)
        if (percent && first.byte === 37 && hex(1, 2) !== null) {
          const byte = hex(1, 2), end = peek(2).end
          pending.splice(0, 3)
          state.changed = true
          yield { byte, start: first.start, end }
        } else if (!percent && first.byte === 92 && second?.byte === 117 && hex(2, 4) !== null) {
          const high = hex(2, 4)
          let point = high, count = 6
          if (high >= 0xd800 && high <= 0xdbff && peek(6)?.byte === 92 && peek(7)?.byte === 117) {
            const low = hex(8, 4)
            if (low !== null && low >= 0xdc00 && low <= 0xdfff) {
              point = 0x10000 + ((high - 0xd800) << 10) + low - 0xdc00
              count = 12
            }
          }
          const end = peek(count - 1).end
          pending.splice(0, count)
          state.changed = true
          for (const byte of Buffer.from(String.fromCodePoint(point))) yield { byte, start: first.start, end }
        } else if (!percent && first.byte === 92 && second && escapes[second.byte] !== undefined) {
          pending.splice(0, 2)
          state.changed = true
          yield { byte: escapes[second.byte], start: first.start, end: second.end }
        } else {
          yield pending.shift()
        }
      }
    }
    for (const form of [false, true]) {
      let source = sourceBytes(form), lastState
      for (let layer = 0; layer < 8; layer++) {
        const state = { changed: false }
        lastState = state
        for (const percent of [true, false]) {
          const input = source, match = matcher()
          source = (function* () {
            for (const item of decode(input, state, percent)) {
              match(item)
              yield item
            }
          })()
        }
      }
      for (const item of source) void item
      if (lastState.changed) mark(0, text.length)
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

function apiErrorDetail(value) {
  if (typeof value === 'string') return value
  if (Array.isArray(value)) return value.map(apiErrorDetail)
  if (!value || typeof value !== 'object') return value
  for (const key of ['errors', 'error', 'detail', 'message', 'title']) {
    if (Object.prototype.hasOwnProperty.call(value, key) &&
        value[key] !== undefined && value[key] !== null) {
      return apiErrorDetail(value[key])
    }
  }
  for (const item of Object.values(value)) {
    if (item && typeof item === 'object') {
      const nested = apiErrorDetail(item)
      if (nested !== item) return nested
    }
  }
  return value
}

/** Calls the Chaos API and returns the parsed JSON body, or throws a message safe to show a model. */
export async function callApi(baseUrl, path, {
  method = 'GET',
  body,
  timeoutMs = 120_000,
  apiKey,
  agentApiKey,
  secrets = [],
} = {}) {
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
    const detail = apiErrorDetail(parsed)
    const redactionSecrets = [...new Set([...secrets, apiKey, agentApiKey].filter(
      (secret) => typeof secret === 'string' && secret.length > 0,
    ))]
    throw new Error(
      `The Chaos API returned HTTP ${response.status}: ${JSON.stringify(redact(detail ?? parsed ?? '', ...redactionSecrets))}`,
    )
  }
  return parsed
}
