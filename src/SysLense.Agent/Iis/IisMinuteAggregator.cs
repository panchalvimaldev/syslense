using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Iis;

/// <summary>Limits and thresholds for IIS aggregation (from <c>Collectors:Iis</c> options).</summary>
internal sealed record IisAggregationLimits(
    int SlowRequestMs = 5000,
    int SlowestPerMinute = 5,
    int MaxErrorSamplesPerMinute = 100,
    int MaxSlowSamplesPerMinute = 200,
    int MaxUrlsPerMinute = 200,
    int MaxClientsPerMinute = 50);

/// <summary>Everything a flush produced.</summary>
internal sealed record IisFlushResult(
    IReadOnlyList<IisRequestAggregate> Requests,
    IReadOnlyList<IisClientAggregate> Clients,
    IReadOnlyList<IisRequestSample> Samples)
{
    public static IisFlushResult Empty { get; } = new([], [], []);

    public bool IsEmpty => Requests.Count == 0 && Clients.Count == 0 && Samples.Count == 0;
}

/// <summary>
/// Per-minute aggregation of one site's requests (SPEC §5.2). IIS writes lines in completion order, so a minute is
/// complete once a line from a later minute appears, or once it is older than the flush delay. Each open minute
/// remembers where its first line was, so the tail position committed with flushed data never skips unflushed lines.
/// </summary>
internal sealed class IisMinuteAggregator(int siteId, IisAggregationLimits limits, IisRedactor redactor)
{
    public const string OtherUrl = "{other}";

    private readonly SortedDictionary<DateTime, MinuteBucket> _open = [];
    private DateTime _latestMinute = DateTime.MinValue;

    public int SiteId => siteId;

    public int OpenMinutes => _open.Count;

    /// <summary>Position of the earliest line not yet flushed (offset, #Fields directive), or null if nothing is open.</summary>
    public (long Offset, string Fields)? EarliestOpen =>
        _open.Count == 0 ? null : _open.Values.Select(b => (b.FirstOffset, b.FirstFields)).MinBy(x => x.FirstOffset);

    public void Add(in W3CEntry entry, long lineOffset, string fieldsDirective)
    {
        var minute = new DateTime(entry.TimestampUtc.Ticks - (entry.TimestampUtc.Ticks % TimeSpan.TicksPerMinute), DateTimeKind.Utc);
        if (!_open.TryGetValue(minute, out var bucket))
        {
            bucket = new MinuteBucket(minute, lineOffset, fieldsDirective);
            _open[minute] = bucket;
        }

        if (minute > _latestMinute)
        {
            _latestMinute = minute;
        }

        bucket.Add(entry, limits, redactor);
    }

    /// <summary>
    /// Emits minutes that are complete: earlier than the latest minute seen, or ended more than
    /// <paramref name="flushDelay"/> before <paramref name="nowUtc"/>. With <paramref name="all"/>, emits everything
    /// (file rollover, shutdown).
    /// </summary>
    public IisFlushResult Flush(DateTime nowUtc, TimeSpan flushDelay, bool all = false)
    {
        var ready = _open.Values
            .Where(b => all || b.Minute < _latestMinute || b.Minute + TimeSpan.FromMinutes(1) + flushDelay <= nowUtc)
            .ToList();
        if (ready.Count == 0)
        {
            return IisFlushResult.Empty;
        }

        var requests = new List<IisRequestAggregate>();
        var clients = new List<IisClientAggregate>();
        var samples = new List<IisRequestSample>();
        foreach (var b in ready)
        {
            _open.Remove(b.Minute);
            b.Emit(siteId, limits, redactor, requests, clients, samples);
        }

        return new IisFlushResult(requests, clients, samples);
    }

    internal static double? P95(List<int> sorted) =>
        sorted.Count == 0 ? null : sorted[Math.Max(0, (int)Math.Ceiling(0.95 * sorted.Count) - 1)];

    private sealed class Stats
    {
        public int Count;
        public int S2, S3, S4, S5;
        public List<int> Times { get; } = [];
        public long BytesSent;
        public long BytesReceived;
        public bool HasSent;
        public bool HasReceived;

        public void Add(in W3CEntry e)
        {
            Count++;
            switch (e.Status / 100)
            {
                case 2: S2++; break;
                case 3: S3++; break;
                case 4: S4++; break;
                case 5: S5++; break;
            }

            if (e.TimeTakenMs is { } t)
            {
                Times.Add(t);
            }

            if (e.BytesSent is { } s)
            {
                BytesSent += s;
                HasSent = true;
            }

            if (e.BytesReceived is { } r)
            {
                BytesReceived += r;
                HasReceived = true;
            }
        }

        public void Merge(Stats o)
        {
            Count += o.Count;
            S2 += o.S2;
            S3 += o.S3;
            S4 += o.S4;
            S5 += o.S5;
            Times.AddRange(o.Times);
            BytesSent += o.BytesSent;
            BytesReceived += o.BytesReceived;
            HasSent |= o.HasSent;
            HasReceived |= o.HasReceived;
        }

        public IisRequestAggregate ToAggregate(int siteId, string method, string? url, DateTime minute)
        {
            Times.Sort();
            double? sum = Times.Count == 0 ? null : Times.Sum(t => (double)t);
            return new IisRequestAggregate(siteId, method, url, minute, Count, S2, S3, S4, S5,
                sum / Times.Count, P95(Times), Times.Count == 0 ? null : Times[^1], sum,
                HasSent ? BytesSent : null, HasReceived ? BytesReceived : null);
        }
    }

    private sealed class ClientStats
    {
        public int Count;
        public int S4, S404, S5;
        public double TimeSum;
        public int TimeMax;
        public bool HasTime;
        public long BytesSent;
        public bool HasSent;
        public Dictionary<string, int> Urls { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> Agents { get; } = new(StringComparer.Ordinal);
    }

    private sealed class Candidate(W3CEntry entry)
    {
        public W3CEntry Entry { get; } = entry;

        public SortedSet<string> Reasons { get; } = new(StringComparer.Ordinal);
    }

    private sealed class MinuteBucket(DateTime minute, long firstOffset, string firstFields)
    {
        private readonly Stats _total = new();
        private readonly Dictionary<string, (string Method, string Url, Stats Stats)> _urls = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ClientStats> _clients = new(StringComparer.Ordinal);
        private readonly List<Candidate> _errors = [];
        private readonly List<Candidate> _slow = [];
        private readonly PriorityQueue<Candidate, int> _slowest = new();

        public DateTime Minute => minute;

        public long FirstOffset => firstOffset;

        public string FirstFields => firstFields;

        public void Add(in W3CEntry e, IisAggregationLimits limits, IisRedactor redactor)
        {
            _total.Add(e);
            var url = UrlNormalizer.Normalize(e.Stem);
            var key = e.Method + " " + url;
            if (!_urls.TryGetValue(key, out var u))
            {
                u = (e.Method, url, new Stats());
                _urls[key] = u;
            }

            u.Stats.Add(e);

            var clientKey = redactor.Client(e.ClientIp) ?? "-";
            if (!_clients.TryGetValue(clientKey, out var c))
            {
                c = new ClientStats();
                _clients[clientKey] = c;
            }

            c.Count++;
            if (e.Status is >= 400 and < 500)
            {
                c.S4++;
            }

            if (e.Status == 404)
            {
                c.S404++;
            }

            if (e.Status >= 500)
            {
                c.S5++;
            }

            if (e.TimeTakenMs is { } t)
            {
                c.TimeSum += t;
                c.TimeMax = Math.Max(c.TimeMax, t);
                c.HasTime = true;
            }

            if (e.BytesSent is { } bs)
            {
                c.BytesSent += bs;
                c.HasSent = true;
            }

            if (c.Urls.Count < 500 || c.Urls.ContainsKey(url))
            {
                c.Urls[url] = c.Urls.GetValueOrDefault(url) + 1;
            }

            if (e.UserAgent is { } ua && (c.Agents.Count < 5 || c.Agents.ContainsKey(ua)))
            {
                c.Agents[ua] = c.Agents.GetValueOrDefault(ua) + 1;
            }

            Candidate? candidate = null;
            if (e.Status >= 500 && _errors.Count < limits.MaxErrorSamplesPerMinute)
            {
                candidate = new Candidate(e);
                candidate.Reasons.Add(Contracts.Payloads.IisSampleReasons.ServerError);
                _errors.Add(candidate);
            }

            if (e.TimeTakenMs is { } time)
            {
                if (time >= limits.SlowRequestMs && _slow.Count < limits.MaxSlowSamplesPerMinute)
                {
                    candidate ??= new Candidate(e);
                    candidate.Reasons.Add(Contracts.Payloads.IisSampleReasons.Slow);
                    _slow.Add(candidate);
                }

                if (limits.SlowestPerMinute > 0)
                {
                    if (_slowest.Count < limits.SlowestPerMinute)
                    {
                        _slowest.Enqueue(candidate ?? new Candidate(e), time);
                    }
                    else if (_slowest.TryPeek(out _, out var fastest) && time > fastest)
                    {
                        _slowest.DequeueEnqueue(candidate ?? new Candidate(e), time);
                    }
                }
            }
        }

        public void Emit(int siteId, IisAggregationLimits limits, IisRedactor redactor,
            List<IisRequestAggregate> requests, List<IisClientAggregate> clients, List<IisRequestSample> samples)
        {
            requests.Add(_total.ToAggregate(siteId, string.Empty, null, minute));

            // Keep the URLs that matter most (by total time, then count); fold the long tail into {other}.
            var ranked = _urls.Values.OrderByDescending(u => u.Stats.Times.Sum(t => (long)t)).ThenByDescending(u => u.Stats.Count).ToList();
            foreach (var u in ranked.Take(limits.MaxUrlsPerMinute))
            {
                requests.Add(u.Stats.ToAggregate(siteId, u.Method, u.Url, minute));
            }

            if (ranked.Count > limits.MaxUrlsPerMinute)
            {
                var other = new Stats();
                foreach (var u in ranked.Skip(limits.MaxUrlsPerMinute))
                {
                    other.Merge(u.Stats);
                }

                requests.Add(other.ToAggregate(siteId, string.Empty, OtherUrl, minute));
            }

            // Busiest clients by count, plus the most time-consuming ones.
            var byCount = _clients.OrderByDescending(c => c.Value.Count).Take(limits.MaxClientsPerMinute);
            var byTime = _clients.OrderByDescending(c => c.Value.TimeSum).Take(Math.Max(1, limits.MaxClientsPerMinute / 5));
            foreach (var (client, s) in byCount.Concat(byTime).DistinctBy(c => c.Key))
            {
                clients.Add(new IisClientAggregate(siteId, client, minute, s.Count, s.S4, s.S404, s.S5,
                    s.HasTime ? s.TimeSum : null, s.HasTime ? s.TimeMax : null, s.HasSent ? s.BytesSent : null, s.Urls.Count,
                    s.Urls.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal).Take(5)
                        .Select(x => new IisUrlCount(x.Key, x.Value)).ToList(),
                    IisRedactor.UserAgent(s.Agents.OrderByDescending(x => x.Value).Select(x => x.Key).FirstOrDefault())));
            }

            var kept = new List<Candidate>();
            var seen = new HashSet<Candidate>(ReferenceEqualityComparer.Instance);
            foreach (var (c, _) in _slowest.UnorderedItems)
            {
                c.Reasons.Add(Contracts.Payloads.IisSampleReasons.Slowest);
            }

            foreach (var c in _errors.Concat(_slow).Concat(_slowest.UnorderedItems.Select(x => x.Element)))
            {
                if (seen.Add(c))
                {
                    kept.Add(c);
                }
            }

            foreach (var c in kept.OrderBy(c => c.Entry.TimestampUtc))
            {
                var e = c.Entry;
                samples.Add(new IisRequestSample(e.TimestampUtc, siteId, e.Method, Truncate(UrlNormalizer.MaskPersonal(e.Stem), 1024), redactor.Query(e.Query), e.Host,
                    e.Status, e.SubStatus, e.Win32Status, e.TimeTakenMs, e.BytesSent, e.BytesReceived,
                    redactor.Client(e.ClientIp), redactor.UserName(e.User), IisRedactor.UserAgent(e.UserAgent), [.. c.Reasons]));
            }
        }

        private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
    }
}
