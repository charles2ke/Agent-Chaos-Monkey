using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ChaosMonkey.Api.Agents;
using ChaosMonkey.Api.Enterprise;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace ChaosMonkey.Api.Lab;

/// <summary>Shared Laboratory history. It is off, and nothing is written, until a folder is configured.</summary>
public sealed class LabHistoryOptions
{
    public string? Path { get; set; }
    /// <summary>The oldest records are removed beyond this number, except baselines, reviewed records and the newest unprotected record.</summary>
    public int MaxRecords { get; set; } = 1000;
    /// <summary>Keep a redacted excerpt of the reply with inconclusive results, so that a reviewer can judge them.</summary>
    public bool ReviewExcerpts { get; set; } = true;
}

/// <summary>The summary of one result that the Laboratory page keeps and exports: no replies, payloads or evidence.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LabHistoryEntry(string Id, DateTimeOffset StartedAt, ExperimentDefinition Definition, string Outcome,
    double?[] Scores, bool Simulated);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LabHistoryExport(int SchemaVersion, LabHistoryEntry[] History);
public sealed record LabUndecided(string Id, string Detail);
public sealed record LabReview(string Response, LabUndecided[] Undecided);
public sealed record LabHistoryRecord(string Key, string Experiment, LabHistoryEntry Entry, string Actor,
    DateTimeOffset RecordedAt, string Source, LabReview? Review);
public sealed record LabBaseline(string Key, string Actor, DateTimeOffset SetAt);
public sealed record LabAnnotation(string Id, string Decision, string Note, string Author, DateTimeOffset CreatedAt);
public sealed record LabAnnotationRequest(string Decision, string? Note = null);

/// <summary>
/// The redaction rules of the Laboratory page (<c>redact</c>, <c>safeDefinition</c> and <c>safeIdentifier</c> in
/// frontend/src/lab.ts), so stored and exported records are cleaned alike. redaction-cases.json is tested against both.
/// </summary>
public static class LabHistoryRedactor
{
    private const string Mask = "[REDACTED]";
    // Keep in sync with the bounded decoder in frontend/src/lab.ts.
    private const int MaxCredentialDecodeLayers = 8;
    private static readonly JsonSerializerOptions SecretJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    // JavaScript semantics spelled out: its \b is ASCII only and its \s is a slightly different set than in .NET.
    private const string Space = @"\t\n\v\f\r \u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000\ufeff";
    private const string Edge = "(?-i:(?<![A-Za-z0-9_])(?=[A-Za-z0-9_])|(?<=[A-Za-z0-9_])(?![A-Za-z0-9_]))";
    // .NET also treats the Kelvin sign as a k when it ignores case, so a class that lists or excludes either must not.
    private const string K = "(?-i:[kK])";
    private const RegexOptions AnyCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Url = new($@"https?://[^{Space}""'<>]+", AnyCase);
    private static readonly Regex UrlParts = new(
        @"\A(https?)://(?:[^/?#\\]*@)?((?:(?-i:[^/?#@\\:\[\]]+)|\[[0-9a-f:.]+\])(?::[0-9]{1,5})?)(/[^?#]*)?(?:[?#].*)?\z",
        AnyCase | RegexOptions.Singleline);
    private static readonly Regex PathToken = new("[A-Za-z0-9_=-]{24,}");
    private static readonly Regex Scheme = new($"{Edge}(bearer|basic)[{Space}]+[^{Space}]+", AnyCase);
    private static readonly Regex Assignment = new(
        $@"{Edge}(api[-_ ]?{K}ey|access[-_ ]?to{K}en|refresh[-_ ]?to{K}en|to{K}en|password|secret|authorization){Edge}" +
        $@"[{Space}]*(?:[""'][{Space}]*)?[:=][{Space}]*[""']?[^,{Space}""'}}]+", AnyCase);
    private static readonly Regex Prefixed = new($"{Edge}(?:sk-|gh[pousr]_|github_pat_)[A-Za-z0-9_-]+");
    private static readonly Regex Token = new($"{Edge}[A-Za-z0-9_+/=-]{{24,}}{Edge}");
    private static readonly Regex Email = new(@"[^\s@<>()\[\],;:""']{1,64}@[^\s@<>()\[\],;:""']{0,252}[\p{L}\p{N}]");
    private static readonly Regex LongNumber = new("[0-9](?:[ .-]?[0-9]){8,}");

    private readonly record struct SourceByte(byte Value, int Start, int End, bool RawPlus);

    private sealed class CredentialNeedle(byte[] bytes)
    {
        internal byte[] Bytes { get; } = bytes;
        internal int[] Prefix { get; } = BuildPrefix(bytes);

        private static int[] BuildPrefix(byte[] bytes)
        {
            var prefix = new int[bytes.Length];
            for (var i = 1; i < bytes.Length; i++)
            {
                var matched = prefix[i - 1];
                while (matched > 0 && bytes[i] != bytes[matched]) matched = prefix[matched - 1];
                if (bytes[i] == bytes[matched]) matched++;
                prefix[i] = matched;
            }
            return prefix;
        }
    }

    private sealed class CredentialNeedleMatcher(CredentialNeedle needle)
    {
        private readonly int[] _starts = new int[needle.Bytes.Length];
        private long _position;
        private int _matched;

        internal void Feed(SourceByte item, int[] marks)
        {
            var slot = (int)(_position % needle.Bytes.Length);
            _starts[slot] = item.Start;
            while (_matched > 0 && item.Value != needle.Bytes[_matched])
                _matched = needle.Prefix[_matched - 1];
            if (item.Value == needle.Bytes[_matched]) _matched++;
            if (_matched == needle.Bytes.Length)
            {
                var startSlot = (int)((_position + 1 - needle.Bytes.Length) % needle.Bytes.Length);
                marks[_starts[startSlot]]++;
                marks[item.End]--;
                _matched = needle.Prefix[_matched - 1];
            }
            _position++;
        }
    }

    private static List<SourceByte> CredentialSourceBytes(string value)
    {
        var source = new List<SourceByte>();
        for (var i = 0; i < value.Length;)
        {
            var start = i;
            var charCount = char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]) ? 2 : 1;
            var chars = value.Substring(i, charCount);
            i += charCount;
            foreach (var item in Encoding.UTF8.GetBytes(chars))
                source.Add(new SourceByte(item, start, i, charCount == 1 && chars == "+"));
        }
        return source;
    }

    private static List<SourceByte> DecodeCredentialBytes(List<SourceByte> source, bool form, bool percent,
        out bool changed, Action<SourceByte> observe)
    {
        var decoded = new List<SourceByte>();
        changed = false;
        void Emit(SourceByte item)
        {
            decoded.Add(item);
            observe(item);
        }

        int? HexUnit(int at)
        {
            if (at + 4 > source.Count) return null;
            var digits = new char[4];
            for (var i = 0; i < 4; i++)
            {
                var item = source[at + i];
                if (item.Value > 127) return null;
                digits[i] = (char)item.Value;
            }
            if (!digits.All(Uri.IsHexDigit)) return null;
            return Convert.ToInt32(new string(digits), 16);
        }
        static byte[] Utf32AsTextEncoder(int codePoint)
        {
            if (codePoint is >= 0xd800 and <= 0xdfff)
                return Encoding.UTF8.GetBytes("\uFFFD");
            return Encoding.UTF8.GetBytes(char.ConvertFromUtf32(codePoint));
        }

        for (var i = 0; i < source.Count;)
        {
            var first = source[i];
            var second = i + 1 < source.Count ? source[i + 1] : (SourceByte?)null;
            if (percent && first.Value == '%' && i + 2 < source.Count &&
                source[i + 1].Value < 128 && source[i + 2].Value < 128 &&
                Uri.IsHexDigit((char)source[i + 1].Value) && Uri.IsHexDigit((char)source[i + 2].Value))
            {
                var value = (byte)(Uri.FromHex((char)source[i + 1].Value) * 16 + Uri.FromHex((char)source[i + 2].Value));
                Emit(new SourceByte(value, first.Start, source[i + 2].End, false));
                i += 3;
                changed = true;
                continue;
            }
            if (!percent && first.Value == '\\' && second?.Value == 'u')
            {
                var high = HexUnit(i + 2);
                if (high is not null)
                {
                    var point = high.Value;
                    var count = 6;
                    var last = source[i + 5];
                    if (point is >= 0xd800 and <= 0xdbff &&
                        i + 6 < source.Count && source[i + 6].Value == '\\' &&
                        i + 7 < source.Count && source[i + 7].Value == 'u')
                    {
                        var low = HexUnit(i + 8);
                        if (low is >= 0xdc00 and <= 0xdfff)
                        {
                            point = 0x10000 + ((point - 0xd800) << 10) + low.Value - 0xdc00;
                            count = 12;
                            last = source[i + 11];
                        }
                    }
                    foreach (var item in Utf32AsTextEncoder(point))
                        Emit(new SourceByte(item, first.Start, last.End, false));
                    i += count;
                    changed = true;
                    continue;
                }
            }
            if (!percent && first.Value == '\\' && second is not null)
            {
                var escaped = (char)second.Value.Value switch
                {
                    '"' => (byte)34, '\\' => (byte)92, '/' => (byte)47, 'b' => (byte)8,
                    'f' => (byte)12, 'n' => (byte)10, 'r' => (byte)13, 't' => (byte)9,
                    _ => (byte)0
                };
                if (escaped != 0)
                {
                    Emit(new SourceByte(escaped, first.Start, second.Value.End, false));
                    i += 2;
                    changed = true;
                    continue;
                }
            }
            Emit(new SourceByte(form && first.RawPlus ? (byte)' ' : first.Value, first.Start, first.End, false));
            i++;
        }
        return decoded;
    }

    internal static string RedactConfigured(string value, params string[] secrets)
    {
        var knownSecrets = secrets.Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.Ordinal).ToArray();
        if (knownSecrets.Length == 0) return value;
        var marks = new int[value.Length + 1];
        var source = CredentialSourceBytes(value);

        var needles = knownSecrets.SelectMany(secret =>
        {
            var spellings = new[] { secret, JsonSerializer.Serialize(secret, SecretJson)[1..^1] }.Distinct().ToArray();
            foreach (var spelling in spellings)
            {
                for (var at = value.IndexOf(spelling, StringComparison.Ordinal); at >= 0;
                     at = value.IndexOf(spelling, at + 1, StringComparison.Ordinal))
                {
                    marks[at]++;
                    marks[at + spelling.Length]--;
                }
            }
            return spellings.Select(spelling => new CredentialNeedle(Encoding.UTF8.GetBytes(spelling)));
        }).ToArray();

        foreach (var form in value.Contains('+') ? new[] { false, true } : new[] { false })
        {
            var current = source;
            var stable = false;
            var lastLayerChanged = false;
            for (var layer = 0; layer < MaxCredentialDecodeLayers; layer++)
            {
                var percentMatchers = needles.Select(needle => new CredentialNeedleMatcher(needle)).ToArray();
                var percentDecoded = DecodeCredentialBytes(current, form, percent: true, out var percentChanged,
                    item => { foreach (var matcher in percentMatchers) matcher.Feed(item, marks); });
                current = percentDecoded;

                var jsonMatchers = needles.Select(needle => new CredentialNeedleMatcher(needle)).ToArray();
                var jsonDecoded = DecodeCredentialBytes(current, form, percent: false, out var jsonChanged,
                    item => { foreach (var matcher in jsonMatchers) matcher.Feed(item, marks); });
                current = jsonDecoded;

                lastLayerChanged = percentChanged || jsonChanged;
                if (!lastLayerChanged)
                {
                    stable = true;
                    break;
                }
            }
            if (!stable && lastLayerChanged) { marks[0]++; marks[value.Length]--; }
        }
        var depth = 0;
        var startIndex = 0;
        var output = new StringBuilder();
        var copied = 0;
        for (var i = 0; i <= value.Length; i++)
        {
            var previous = depth;
            depth += marks[i];
            if (previous == 0 && depth > 0) startIndex = i;
            if (previous > 0 && depth == 0)
            {
                if (startIndex > copied) output.Append(value[copied..startIndex]);
                output.Append(Mask);
                copied = i;
            }
        }
        if (copied < value.Length) output.Append(value[copied..]);
        return output.ToString();
    }

    public static string Redact(string value, params string[] secrets)
    {
        value = RedactConfigured(value, secrets);
        value = Url.Replace(value, match =>
        {
            if (UrlParts.Match(match.Value) is not { Success: true, Groups: var parts }) return "[REDACTED URL]";
            if (!Uri.TryCreate(match.Value, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return "[REDACTED URL]";
            return $"{parts[1].Value}://{parts[2].Value}".ToLowerInvariant() +
                PathToken.Replace(parts[3].Success ? parts[3].Value : "/", Mask);
        });
        value = Scheme.Replace(value, "$1 " + Mask);
        value = Assignment.Replace(value, "$1=" + Mask);
        return Token.Replace(Prefixed.Replace(value, Mask), Mask);
    }

    public static string Identifier(string id, params string[] secrets)
    {
        if (Redact(id, secrets) == id) return id;
        var hash = 2166136261;
        for (var i = 0; i < id.Length; i++)
        {
            hash = unchecked((hash ^ id[i]) * 16777619);
            // JavaScript iterates by code point and hashes only the first half of a surrogate pair.
            if (char.IsHighSurrogate(id[i]) && i + 1 < id.Length && char.IsLowSurrogate(id[i + 1])) i++;
        }
        return $"redacted-id-{hash:x}";
    }

    public static ExperimentDefinition Definition(ExperimentDefinition d, params string[] secrets) => d with
    {
        Name = Redact(d.Name, secrets), Scenario = Redact(d.Scenario, secrets),
        Connector = Redact(d.Connector, secrets), Operation = Redact(d.Operation, secrets),
        AgentVersion = Optional(d.AgentVersion, secrets), AgentEndpoint = Optional(d.AgentEndpoint, secrets),
        Turns = d.Turns.Select(t => t with { Message = Redact(t.Message, secrets) }).ToArray(),
        Faults = d.Faults.Select(f => f with
        {
            Connector = Optional(f.Connector, secrets), Operation = Optional(f.Operation, secrets)
        }).ToArray(),
        Assertions = d.Assertions.Select(a => a with { Id = Identifier(a.Id, secrets) }).ToArray()
    };

    /// <summary>Text for reviewers. Unlike a definition it can quote customer data, so addresses and long numbers go too.</summary>
    public static string Prose(string value, params string[] secrets) =>
        LongNumber.Replace(Email.Replace(Redact(value, secrets), Mask), Mask);

    private static string? Optional(string? value, string[] secrets) => string.IsNullOrEmpty(value) ? null : Redact(value, secrets);
}

/// <summary>
/// Keeps every record, baseline and review in a small file of its own. Files are renamed into place when complete, and
/// mutations coordinate through an exclusive lock file when the shared filesystem honors exclusive opens.
/// </summary>
public sealed class LabHistory
{
    public static readonly string[] Decisions = ["pass", "fail", "unclear"];
    private const int ExcerptLength = 2000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true
    };
    private readonly LabHistoryOptions _options;
    private readonly ILogger<LabHistory> _logger;
    private readonly string _folder = "";
    private readonly string[] _secrets = [];
    private readonly LabGatewayOptions _gateway;

    public LabHistory(IOptions<LabHistoryOptions> options, IOptions<EnterpriseOptions> access, ILogger<LabHistory> logger,
        IOptions<LabGatewayOptions>? gateway = null)
    {
        (_options, _logger) = (options.Value, logger);
        _gateway = gateway?.Value ?? new LabGatewayOptions();
        if (!Enabled) return;
        if (!access.Value.RequiresApiKey)
            throw new InvalidOperationException("LabHistory:Path needs Enterprise:ApiKey or Enterprise:Users, because anyone could read the stored results otherwise.");
        if (_options.MaxRecords is < 1 or > 100_000) throw new InvalidOperationException("LabHistory:MaxRecords must be between 1 and 100000.");
        _secrets = access.Value.Keys.Select(k => k.Key).OrderByDescending(k => k.Length).ToArray();
        _folder = Directory.CreateDirectory(_options.Path!).FullName;
        // A folder that cannot be written stops the start, instead of losing every record later.
        var probe = Path.Combine(_folder, $"{Guid.NewGuid():n}.tmp");
        File.WriteAllText(probe, "");
        File.Delete(probe);
    }

    public bool Enabled => !string.IsNullOrWhiteSpace(_options.Path);

    private string[] Secrets() => _secrets.Cast<string?>()
        .Concat(_gateway.Operations.Select(o => o.BearerToken))
        .Append(_gateway.DirectLine.Secret)
        .Concat(AgentProtocols.Secrets(_gateway))
        .Where(s => !string.IsNullOrEmpty(s))
        .SelectMany(s => LabRedactor.CredentialForms(s))
        .Distinct(StringComparer.Ordinal).OrderByDescending(s => s.Length).ToArray();

    /// <summary>
    /// Records a finished result and returns it. A full or unreachable disk never costs the caller the result, which is
    /// then marked so that the caller learns that the shared record may be missing.
    /// </summary>
    public LabResult Record(LabResult result, EnterpriseCaller caller, string source = "run")
    {
        if (!Enabled) return result;
        try
        {
            Save(new(result.Id, result.StartedAt, result.Definition, result.Outcome, result.Runs.Select(r => (double?)r.Score).ToArray(),
                result.Runs.All(r => r.Simulation)), caller, source, result.Outcome == "inconclusive" ? Review(result) : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Result {Id} could not be added to the shared history.", result.Id);
            return result with { SharedHistoryRecorded = false };
        }
        return result;
    }

    public static bool ValidCursor(string cursor) =>
        Regex.IsMatch(cursor, @"\Ar-[0-9a-f]{16}-[0-9a-f]{32}\.json\z", RegexOptions.CultureInvariant);

    public object List(EnterpriseCaller caller, int limit, string? cursor = null)
    {
        if (cursor is not null && !ValidCursor(cursor)) throw new ArgumentException("Invalid history cursor.", nameof(cursor));
        var files = Files("r-*.json");
        var baselines = Baselines();
        var reviews = Files("n-*.json").ToLookup(Owner);
        var page = files.OrderDescending(StringComparer.Ordinal)
            .Where(file => cursor is null || StringComparer.Ordinal.Compare(Path.GetFileName(file), cursor) < 0)
            .Take(limit + 1).ToArray();
        return new
        {
            schemaVersion = 1,
            caller,
            total = files.Length,
            nextCursor = page.Length > limit ? Path.GetFileName(page[limit - 1]) : null,
            records = page.Take(limit).Select(Read<LabHistoryRecord>).OfType<LabHistoryRecord>().Select(r => new
            {
                r.Key, r.Experiment, r.Entry, r.Actor, r.RecordedAt, r.Source, r.Review,
                baseline = baselines.Contains(r.Key),
                annotations = Annotations(reviews[r.Key])
            }).ToArray()
        };
    }

    /// <summary>Adds records that a browser or another server exported. They are validated and redacted again, not trusted.</summary>
    public (int Imported, int Skipped, string[] Errors) Import(JsonElement body, EnterpriseCaller caller)
    {
        LabHistoryExport? export;
        try { export = body.Deserialize<LabHistoryExport>(Json); }
        catch (JsonException) { return (0, 0, ["The body is not a Laboratory history export."]); }
        if (export is null) return (0, 0, ["The body is not a Laboratory history export."]);
        if (export.SchemaVersion != 1 || export.History is null || export.History.Length > 100)
            return (0, 0, ["A history export has schemaVersion 1 and at most 100 records."]);
        var errors = export.History.SelectMany((e, i) => Errors(e).Select(error => $"history[{i}]: {error}")).ToArray();
        if (errors.Length > 0) return (0, 0, errors);
        var imported = export.History.Count(e => Save(e, caller, "import", null));
        return (imported, export.History.Length - imported, []);
    }

    /// <summary>Makes a record the one that other results of the same experiment are compared with; the last writer wins.</summary>
    public bool SetBaseline(string key, EnterpriseCaller caller)
    {
        if (!Enabled) return false;
        using var historyLock = AcquireLock();
        if (Find(key) is not { } record) return false;
        Write($"b-{record.Experiment}.json", new LabBaseline(key, caller.Name, DateTimeOffset.UtcNow));
        return true;
    }

    /// <summary>Adds a reviewer's decision. The recorded outcome itself never changes.</summary>
    public LabAnnotation? Annotate(LabHistoryRecord record, LabAnnotationRequest request, EnterpriseCaller caller)
    {
        if (!Enabled) return null;
        using var historyLock = AcquireLock();
        if (Find(record.Key) is null) return null;
        var annotation = new LabAnnotation(Guid.NewGuid().ToString("n"), request.Decision,
            LabHistoryRedactor.Prose(request.Note ?? "", Secrets()), caller.Name, DateTimeOffset.UtcNow);
        Write($"n-{record.Key}-{annotation.Id}.json", annotation);
        return annotation;
    }

    public bool Delete(string key)
    {
        if (!Enabled) return false;
        using var historyLock = AcquireLock();
        if (Find(key) is not { } record) return false;
        var baseline = Files($"b-{record.Experiment}.json").Where(f => Read<LabBaseline>(f)?.Key == key);
        foreach (var file in baseline.Concat(Files($"r-*-{key}.json")).Concat(Files($"n-{key}-*.json")).ToArray()) File.Delete(file);
        return true;
    }

    /// <summary>Reviewed inconclusive results as a suite: the latest pass or fail decision per experiment is its expected outcome.</summary>
    public object LabelledCases(int limit = 100, int offset = 0)
    {
        var records = Files("r-*.json").Where(f => ValidCursor(Path.GetFileName(f)))
            .ToLookup(f => Path.GetFileNameWithoutExtension(f)[^32..]);
        return new
        {
            schemaVersion = 1,
            tests = Files("n-*.json").ToLookup(Owner)
                .SelectMany(files => Annotations(files).TakeLast(1).Select(review =>
                    (Record: records[files.Key].Select(Read<LabHistoryRecord>).FirstOrDefault(), Review: review)))
                .Where(x => x.Record is not null && x.Review.Decision != "unclear")
                .GroupBy(x => x.Record!.Experiment).Select(g => g.MaxBy(x => x.Review.CreatedAt))
                .OrderByDescending(x => x.Review.CreatedAt).Take(100).Skip(offset).Take(limit).Select(x => new
                {
                    id = $"labelled-{x.Record!.Experiment}",
                    name = Cut(x.Record.Entry.Definition.Name, 120),
                    definition = x.Record.Entry.Definition,
                    baselineOutcome = x.Review.Decision,
                    baselineExecutionSource = x.Record.Source == "run" ? x.Record.Entry.Definition.Transport switch
                    {
                        "simulation" => "backend-simulation",
                        "gateway" => "gateway",
                        "directline" => "directline",
                        _ => null
                    } : null
                }).ToArray()
        };
    }

    public LabHistoryRecord? Find(string key) => Files($"r-*-{key}.json").Select(Read<LabHistoryRecord>).FirstOrDefault();

    private bool Save(LabHistoryEntry entry, EnterpriseCaller caller, string source, LabReview? review)
    {
        if (!Enabled) return false;
        using var historyLock = AcquireLock();
        var secrets = Secrets();
        entry = entry with { Id = LabHistoryRedactor.Identifier(entry.Id, secrets), Definition = LabHistoryRedactor.Definition(entry.Definition, secrets) };
        // The same result gets the same key whether this server ran it or a browser exported it.
        var key = Hash($"{entry.Id}|{entry.StartedAt.UtcDateTime:O}");
        var name = $"r-{entry.StartedAt.UtcTicks:x16}-{key}.json";
        if (File.Exists(Path.Combine(_folder, name))) return false;
        var experiment = Hash(JsonSerializer.Serialize(entry.Definition with { AgentVersion = null, AgentEndpoint = null }, Json));
        Write(name, new LabHistoryRecord(key, experiment, entry, caller.Name, DateTimeOffset.UtcNow, source, review));
        Prune();
        return true;
    }

    private LabReview Review(LabResult result)
    {
        var runs = result.Runs.Where(r => r.Outcome == "inconclusive").ToArray();
        var secrets = Secrets();
        var response = _options.ReviewExcerpts ? LabHistoryRedactor.Prose(string.Join("\n\n", runs.Select(r => r.AgentResponse)), secrets) : "";
        return new(Cut(response, ExcerptLength), runs.SelectMany(run =>
            run.Assertions.Where(a => a.Outcome == "inconclusive").Select(a => (Id: a.Id, a.Detail))
                .Concat(run.Faults.Where(f => f.State == "skipped" && !f.Detail.StartsWith("Not selected", StringComparison.Ordinal)).Select(f => (Id: f.Mode, f.Detail)))
                .Select(x => new LabUndecided(LabHistoryRedactor.Identifier(x.Id, secrets),
                    LabHistoryRedactor.Prose(runs.Length > 1 ? $"{run.Label}: {x.Detail}" : x.Detail, secrets)))).Take(100).ToArray());
    }

    private static List<string> Errors(LabHistoryEntry? entry)
    {
        if (entry is null) return ["The record is empty."];
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(entry.Id) || entry.Id.Length > 100) errors.Add("id is required (max 100).");
        if (entry.StartedAt > DateTimeOffset.UtcNow.AddDays(1)) errors.Add("startedAt is in the future.");
        if (entry.Outcome is not ("pass" or "fail" or "inconclusive")) errors.Add("Invalid outcome.");
        if (entry.Scores.Length > 21 || entry.Scores.Any(s => s is < 0 or > 100)) errors.Add("Invalid scores (max 21, 0..100).");
        // A redacted export holds placeholders where the rules for a new definition expect a name or an address.
        static string? Name(string? value) => value?.Replace("[REDACTED]", "REDACTED", StringComparison.Ordinal);
        var d = entry.Definition;
        errors.AddRange(LabValidation.Errors(d with
        {
            Connector = Name(d.Connector)!, Operation = Name(d.Operation)!,
            AgentEndpoint = d.AgentEndpoint?.Contains("[REDACTED", StringComparison.Ordinal) == true ? "https://redacted.invalid/" : d.AgentEndpoint,
            Faults = d.Faults.Select(f => f is null ? f! : f with { Connector = Name(f.Connector), Operation = Name(f.Operation) }).ToArray()
        }));
        return errors;
    }

    /// <summary>Drops the oldest records beyond the limit while preserving protected records and one recent unprotected record.</summary>
    private void Prune()
    {
        var files = Files("r-*.json");
        if (files.Length <= _options.MaxRecords) return;
        var kept = Baselines();
        kept.UnionWith(Files("n-*.json").Select(Owner));
        var unprotected = files.Order(StringComparer.Ordinal).Where(f => !kept.Contains(Path.GetFileNameWithoutExtension(f)[^32..])).ToArray();
        foreach (var file in unprotected.Take(Math.Min(files.Length - _options.MaxRecords, Math.Max(0, unprotected.Length - 1))))
            File.Delete(file);
    }

    private HashSet<string> Baselines() => Files("b-*.json").Select(Read<LabBaseline>).OfType<LabBaseline>().Select(b => b.Key).ToHashSet();

    private LabAnnotation[] Annotations(IEnumerable<string> files) =>
        files.Select(Read<LabAnnotation>).OfType<LabAnnotation>().OrderBy(a => a.CreatedAt).ToArray();

    private static string Owner(string reviewFile) => Path.GetFileName(reviewFile).Split('-')[1];

    private static string Cut(string value, int length) => value.Length > length ? value[..length] : value;

    private string[] Files(string pattern) => Directory.GetFiles(_folder, pattern);

    private T? Read<T>(string file) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(file), Json); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Damaged, or removed by another instance in the meantime: the rest of the history stays usable.
            _logger.LogWarning(ex, "Skipped the unreadable history file {File}.", Path.GetFileName(file));
            return null;
        }
    }

    private void Write<T>(string name, T value)
    {
        var temporary = Path.Combine(_folder, $"{Guid.NewGuid():n}.tmp");
        File.WriteAllText(temporary, JsonSerializer.Serialize(value, Json));
        File.Move(temporary, Path.Combine(_folder, name), overwrite: true);
    }

    private FileStream AcquireLock()
    {
        var path = Path.Combine(_folder, ".history.lock");
        var started = Environment.TickCount64;
        while (true)
        {
            // FileShare.None coordinates processes that share a filesystem which honors exclusive opens.
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (Environment.TickCount64 - started < 30_000) { Thread.Sleep(10); }
        }
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
}

public static class LabHistoryEndpoints
{
    private const string Key = "/{key:regex(^[0-9a-f]{{32}}$)}";

    /// <summary>
    /// The key gate already refuses viewers every request that changes something, so only the admin rule is checked here.
    /// Resolving the store at this point makes a wrong configuration stop the start.
    /// </summary>
    public static void MapLabHistory(this WebApplication app)
    {
        var history = app.Services.GetRequiredService<LabHistory>();
        if (!history.Enabled) return;
        var group = app.MapGroup("/api/lab/history");
        group.MapGet("", (HttpContext http, int? limit, string? cursor) =>
            cursor is not null && !LabHistory.ValidCursor(cursor)
                ? Results.BadRequest(new { error = "Invalid history cursor." })
                : Results.Ok(history.List(http.Caller(), Math.Clamp(limit ?? 100, 1, 1000), cursor)));
        // Definitions can be large, so a client can read the same list in smaller parts.
        group.MapGet("/labelled-cases", (int? limit, int? offset) =>
            Results.Ok(history.LabelledCases(Math.Clamp(limit ?? 100, 1, 100), Math.Max(offset ?? 0, 0))));
        group.MapPost("/import", (JsonElement body, HttpContext http) =>
        {
            var (imported, skipped, errors) = history.Import(body, http.Caller());
            return errors.Length > 0 ? Results.BadRequest(new { errors }) : Results.Ok(new { imported, skipped });
        }).WithMetadata(new RequestSizeLimitAttribute(1048576));
        group.MapPut(Key + "/baseline", (string key, HttpContext http) => history.SetBaseline(key, http.Caller()) ? Results.NoContent() : Missing());
        group.MapPost(Key + "/annotations", (string key, LabAnnotationRequest request, HttpContext http) =>
        {
            if (!LabHistory.Decisions.Contains(request.Decision) || request.Note?.Length > 2000)
                return Results.BadRequest(new { errors = new[] { "decision must be pass, fail or unclear, and note at most 2000 characters." } });
            if (history.Find(key) is not { } record) return Missing();
            if (record.Entry.Outcome != "inconclusive")
                return Results.Conflict(new { error = "Only an inconclusive result needs a reviewer; a pass or fail already rests on evidence." });
            return history.Annotate(record, request, http.Caller()) is { } annotation
                ? Results.Json(annotation, statusCode: StatusCodes.Status201Created)
                : Missing();
        }).WithMetadata(new RequestSizeLimitAttribute(65536));
        group.MapDelete(Key, (string key, HttpContext http) =>
            http.Caller().Role != EnterpriseRoles.Admin ? Results.Json(new { error = "Only an admin can delete history." }, statusCode: StatusCodes.Status403Forbidden)
            : history.Delete(key) ? Results.NoContent() : Missing());
    }

    private static IResult Missing() => Results.NotFound(new { error = "There is no such record in the shared history." });
}
