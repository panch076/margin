using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Margin.Core;

public sealed class Bank
{
    public List<Question> Questions { get; } = new();
    public Dictionary<string, Question> ById { get; } = new();
    public int Unusable { get; set; }
    public DateTime? Updated { get; set; }
    public bool IsEmpty => Questions.Count == 0;
    public int Count(Section s) => Questions.Count(q => q.Section == s);
}

public sealed record DownloadProgress(string Stage, int Done, int Total, int Failed);
public sealed record DownloadSummary(int Added, int Failed, int Total, bool Blocked = false);
public sealed record ImportSummary(int Added, int AlreadyHere, int Skipped);

/// The local copy of the question bank. Raw responses are kept in bank.jsonl (one question per line),
/// so the download can resume where it stopped and parsing can improve without downloading again.
public static class BankStore
{
    private const string Api = "https://qbank-api.collegeboard.org/msreportingquestionbank-prod/questionbank";
    private const string Disclosed = "https://saic.collegeboard.org/disclosed/";

    public static string DataDir { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Margin");

    public static string BankPath => Path.Combine(DataDir, "bank.jsonl");
    public static string LookupPath => Path.Combine(DataDir, "lookup.json");

    public static Bank Load()
    {
        var bank = new Bank();
        if (!File.Exists(BankPath)) return bank;
        var live = LoadLiveIds();
        var seenKeys = new HashSet<string>();
        foreach (var raw in File.ReadLines(BankPath, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            JsonNode? node;
            try { node = JsonNode.Parse(raw); } catch (JsonException) { continue; }   // a line cut short by a crash
            var q = Normalizer.FromLine(node, live);
            if (q is null) continue;
            var key = q.ExternalId ?? q.Ibn ?? q.Id;
            if (!seenKeys.Add(key) || bank.ById.ContainsKey(q.Id)) continue;
            if (!q.Gradable) { bank.Unusable++; continue; }
            bank.Questions.Add(q);
            bank.ById[q.Id] = q;
        }
        bank.Updated = File.GetLastWriteTime(BankPath);
        return bank;
    }

    private static HashSet<string> LoadLiveIds()
    {
        var set = new HashSet<string>();
        try
        {
            if (!File.Exists(LookupPath)) return set;
            var root = JsonNode.Parse(File.ReadAllText(LookupPath)) as JsonObject;
            foreach (var name in new[] { "readingLiveItems", "mathLiveItems" })
                if (root?[name] is JsonArray a)
                    foreach (var x in a)
                        if (x is JsonValue v && v.TryGetValue<string>(out var s)) set.Add(s);
        }
        catch { /* the "live" flag is optional */ }
        return set;
    }

    private static HashSet<string> StoredIds()
    {
        var ids = new HashSet<string>();
        if (!File.Exists(BankPath)) return ids;
        foreach (var raw in File.ReadLines(BankPath, Encoding.UTF8))
        {
            try
            {
                if (JsonNode.Parse(raw)?["stub"]?["questionId"] is JsonValue v && v.TryGetValue<string>(out var id)) ids.Add(id);
            }
            catch (JsonException) { }
        }
        return ids;
    }

    /// How many questions are fetched at the same time, and how many requests may start each second.
    /// The question bank blocks a computer for a while (it answers 403) when questions are requested
    /// too quickly, so the download keeps a steady, modest pace instead of going as fast as it can.
    public const int DefaultParallel = 4;
    public static double RequestsPerSecond { get; set; } = 8;

    /// Base pauses, in seconds, for retries and for backing off when the server says to slow down.
    /// Tests shorten them.
    public static double RetryBaseSeconds { get; set; } = 0.5;
    public static double ThrottleBaseSeconds { get; set; } = 20;

    /// Paces the requests and handles "slow down" answers (403, 429, 503). When one arrives, every worker
    /// pauses, then continues at half the pace. If the server still refuses after several pauses in a row,
    /// the run gives up for now: what was downloaded is kept and the next run continues from there.
    private sealed class Throttle
    {
        private const int MaxStrikes = 4;
        private readonly object _gate = new();
        private readonly Action? _onPause;
        private double _intervalMs;
        private long _nextStart, _resumeAt;
        private int _strikes;

        public bool Blocked { get; private set; }

        public Throttle(Action? onPause)
        {
            _onPause = onPause;
            _intervalMs = RequestsPerSecond > 0 ? 1000.0 / RequestsPerSecond : 0;
        }

        /// Waits for this request's turn. False means the run has given up and no request should be made.
        public async Task<bool> WaitTurnAsync(CancellationToken ct)
        {
            long wait;
            lock (_gate)
            {
                if (Blocked) return false;
                var now = Environment.TickCount64;
                var start = Math.Max(now, Math.Max(_nextStart, _resumeAt));
                _nextStart = start + (long)_intervalMs;
                wait = start - now;
            }
            if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait), ct);
            lock (_gate) return !Blocked;
        }

        /// `began` is when the refused request was sent. Requests that were already on their way when a pause
        /// started belong to the same refusal, however late their answers arrive, so they are not counted again.
        public void SlowDown(long began)
        {
            lock (_gate)
            {
                var now = Environment.TickCount64;
                if (began < _resumeAt || Blocked) return;
                _strikes++;
                if (_strikes >= MaxStrikes) { Blocked = true; return; }
                var delay = Math.Min(300, ThrottleBaseSeconds * Math.Pow(2, _strikes - 1));
                _resumeAt = now + (long)(delay * 1000);
                if (_intervalMs > 0) _intervalMs = Math.Min(1000, _intervalMs * 2);
            }
            _onPause?.Invoke();
        }

        public void Recovered() { lock (_gate) _strikes = 0; }
    }

    private const string RefusedMessage =
        "The question bank is refusing requests from this computer for now (error 403). It does this for a while " +
        "after many questions are downloaded quickly. Wait a while, then try again.";

    private static HttpClient CreateClient(HttpMessageHandler? handler, int parallel)
    {
        HttpClient http;
        if (handler is not null)
        {
            http = new HttpClient(handler, disposeHandler: false);
        }
        else
        {
            // Compressed responses, HTTP/2 where the server offers it, and enough connections for every worker otherwise.
            var sockets = new SocketsHttpHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.All,
                MaxConnectionsPerServer = Math.Max(parallel, 2),
                EnableMultipleHttp2Connections = true,
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            };
            http = new HttpClient(sockets, disposeHandler: true)
            {
                DefaultRequestVersion = System.Net.HttpVersion.Version20,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
        }
        http.Timeout = TimeSpan.FromSeconds(60);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Margin/1.0");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return http;
    }

    /// Downloads every question not yet stored. Safe to cancel and run again.
    public static async Task<DownloadSummary> DownloadAsync(
        IProgress<DownloadProgress>? progress, CancellationToken ct, HttpMessageHandler? handler = null, int parallel = DefaultParallel)
    {
        Directory.CreateDirectory(DataDir);
        parallel = Math.Clamp(parallel, 1, 64);
        using var http = CreateClient(handler, parallel);

        progress?.Report(new DownloadProgress("Reading the question list", 0, 0, 0));

        // The practice-test list and the two question lists are independent, so ask for all three at once.
        async Task SaveLookup()
        {
            try
            {
                var lookup = await http.GetStringAsync(Api + "/lookup", ct);
                if (JsonNode.Parse(lookup) is JsonObject) await File.WriteAllTextAsync(LookupPath, lookup, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException) { /* optional */ }
        }
        async Task<List<(int Test, JsonObject Stub)>> List(int test, string domains)
        {
            using var resp = await http.PostAsJsonAsync(Api + "/digital/get-questions",
                new { asmtEventId = 99, test, domain = domains }, ct);
            if ((int)resp.StatusCode is 403 or 429) throw new InvalidOperationException(RefusedMessage);
            resp.EnsureSuccessStatusCode();
            var list = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct)) as JsonArray
                       ?? throw new InvalidDataException("The question list came back in an unexpected format.");
            return list.OfType<JsonObject>().Select(o => (test, o)).ToList();
        }
        var lookupTask = SaveLookup();
        var rwTask = List(1, "INI,CAS,EOI,SEC");
        var mathTask = List(2, "H,P,Q,S");
        await Task.WhenAll(lookupTask, rwTask, mathTask);
        var stubs = rwTask.Result.Concat(mathTask.Result).ToList();

        var have = StoredIds();
        var keys = new HashSet<string>();
        var todo = new List<(int Test, JsonObject Stub, string Id)>();
        foreach (var (test, stub) in stubs)
        {
            var id = stub["questionId"]?.ToString();
            var key = NonEmpty(stub["external_id"]?.ToString()) ?? NonEmpty(stub["ibn"]?.ToString());
            if (string.IsNullOrEmpty(id) || key is null) continue;
            if (!keys.Add(key) || have.Contains(id)) continue;   // the same question is occasionally listed twice
            todo.Add((test, stub, id));
        }

        int done = 0, failed = 0, total = todo.Count;
        progress?.Report(new DownloadProgress("Downloading questions", 0, total, 0));
        if (total == 0) return new DownloadSummary(0, 0, stubs.Count);

        var stage = "Downloading questions";
        var throttle = new Throttle(() =>
        {
            stage = "Paused because the question bank asked to slow down; continuing shortly";
            progress?.Report(new DownloadProgress(stage, Volatile.Read(ref done), total, Volatile.Read(ref failed)));
        });
        var writeLock = new SemaphoreSlim(1, 1);
        // Lines are buffered and flushed every so often. Anything lost in a crash is simply fetched again next time.
        EnsureTrailingNewline();
        await using var writer = new StreamWriter(new FileStream(BankPath, FileMode.Append, FileAccess.Write, FileShare.Read), new UTF8Encoding(false), 1 << 16);
        var unflushed = 0;

        await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct }, async (item, token) =>
        {
            var detail = await FetchWithRetry(http, item.Stub, throttle, token);
            if (detail is null) { Interlocked.Increment(ref failed); }
            else
            {
                var line = new JsonObject { ["test"] = item.Test, ["stub"] = item.Stub.DeepClone(), ["detail"] = detail };
                var text = line.ToJsonString();
                await writeLock.WaitAsync(token);
                try
                {
                    await writer.WriteLineAsync(text);
                    if (++unflushed >= 25) { unflushed = 0; await writer.FlushAsync(token); }
                }
                finally { writeLock.Release(); }
            }
            var d = Interlocked.Increment(ref done);
            if (detail is not null) stage = "Downloading questions";
            if (d % 10 == 0 || d == total) progress?.Report(new DownloadProgress(stage, d, total, Volatile.Read(ref failed)));
        });

        return new DownloadSummary(total - failed, failed, stubs.Count, throttle.Blocked);
    }

    /// One question body, or null if it could not be fetched. Network errors and server errors are retried
    /// a couple of times; "slow down" answers pause every worker and do not count as a failure; a question
    /// that no longer exists gives up at once.
    private static async Task<JsonNode?> FetchWithRetry(HttpClient http, JsonObject stub, Throttle throttle, CancellationToken ct)
    {
        var ext = NonEmpty(stub["external_id"]?.ToString());
        var ibn = NonEmpty(stub["ibn"]?.ToString());
        if (ext is null && ibn is null) return null;

        int attempts = 0, throttled = 0;
        while (attempts < 3 && throttled < 6)
        {
            if (!await throttle.WaitTurnAsync(ct)) return null;
            var began = Environment.TickCount64;
            try
            {
                using var resp = ext is not null
                    ? await http.PostAsJsonAsync(Api + "/digital/get-question", new { external_id = ext }, ct)
                    : await http.GetAsync(Disclosed + Uri.EscapeDataString(ibn!) + ".json", ct);
                var status = (int)resp.StatusCode;
                if (resp.IsSuccessStatusCode)
                {
                    var node = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
                    if (node is JsonObject or JsonArray) { throttle.Recovered(); return node; }
                }
                else if (status is 403 or 429 or 503)
                {
                    throttled++;
                    throttle.SlowDown(began);
                    continue;
                }
                else if (status is 404 or 410)
                {
                    return null;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { /* retried below */ }

            attempts++;
            if (attempts < 3) await Task.Delay(TimeSpan.FromSeconds(RetryBaseSeconds * attempts), ct);
        }
        return null;
    }

    private static string? NonEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    // ---- moving the bank between your own computers ----

    public const string ExportExtension = ".marginbank";

    /// The id of a stored question line, or null if the line is not one.
    private static string? LineId(string raw)
    {
        try
        {
            if (JsonNode.Parse(raw) is not JsonObject o || o["stub"] is not JsonObject stub) return null;
            if (o["detail"] is not (JsonObject or JsonArray)) return null;
            return stub["questionId"] is JsonValue v && v.TryGetValue<string>(out var id) && id.Length > 0 ? id : null;
        }
        catch (JsonException) { return null; }
    }

    /// A download cut short by a crash can leave half a line at the end. Start the next write on a fresh line.
    private static void EnsureTrailingNewline()
    {
        if (!File.Exists(BankPath)) return;
        using var f = new FileStream(BankPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        if (f.Length == 0) return;
        f.Seek(-1, SeekOrigin.End);
        if (f.ReadByte() != '\n') f.WriteByte((byte)'\n');
    }

    /// Writes every stored question, plus the practice-test list, to one file. Returns how many questions it holds.
    /// The file is a header line followed by the same one-question-per-line format the app stores.
    public static int Export(string path)
    {
        if (!File.Exists(BankPath)) throw new InvalidOperationException("There are no downloaded questions to export yet.");
        if (Path.GetFullPath(path) == Path.GetFullPath(BankPath)) throw new InvalidOperationException("Choose a different place to save the export.");

        JsonNode? lookup = null;
        try { if (File.Exists(LookupPath)) lookup = JsonNode.Parse(File.ReadAllText(LookupPath)); } catch (JsonException) { }

        var tmp = path + ".tmp";
        var ids = new HashSet<string>();
        try
        {
            // The count is only known at the end, so the questions are written first and the header after.
            using (var body = new StreamWriter(tmp + ".body", false, new UTF8Encoding(false)))
            {
                foreach (var raw in File.ReadLines(BankPath, Encoding.UTF8))
                {
                    var id = LineId(raw);
                    if (id is not null && ids.Add(id)) body.WriteLine(raw.Trim());
                }
            }
            if (ids.Count == 0) throw new InvalidOperationException("There are no downloaded questions to export yet.");
            var header = new JsonObject
            {
                ["marginBank"] = 1,
                ["exported"] = DateTime.UtcNow.ToString("o"),
                ["count"] = ids.Count,
                ["lookup"] = lookup,
            };
            using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var head = new UTF8Encoding(false).GetBytes(header.ToJsonString() + "\n");
                output.Write(head);
                using var input = File.OpenRead(tmp + ".body");
                input.CopyTo(output);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(tmp + ".body"); File.Delete(tmp); } catch (IOException) { }
        }
        return ids.Count;
    }

    /// Adds the questions in an exported file (or a raw bank.jsonl) to the local bank.
    /// Questions already stored are left alone, so importing the same file twice is harmless.
    public static ImportSummary Import(string path)
    {
        if (Path.GetFullPath(path) == Path.GetFullPath(BankPath)) throw new InvalidOperationException("That is the bank this app is already using.");
        Directory.CreateDirectory(DataDir);
        var have = StoredIds();
        int added = 0, already = 0, skipped = 0;
        string? lookup = null;
        var fresh = new List<string>();

        var first = true;
        foreach (var raw in File.ReadLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (first)
            {
                first = false;
                try
                {
                    if (JsonNode.Parse(raw) is JsonObject head && head.ContainsKey("marginBank"))
                    {
                        if (head["lookup"] is JsonObject l) lookup = l.ToJsonString();
                        continue;
                    }
                }
                catch (JsonException) { }
            }
            var id = LineId(raw);
            if (id is null) { skipped++; continue; }
            if (!have.Add(id)) { already++; continue; }
            fresh.Add(raw.Trim());
            added++;
        }
        if (added == 0 && already == 0) throw new InvalidDataException("That file does not contain Margin questions.");

        if (fresh.Count > 0)
        {
            EnsureTrailingNewline();
            using var writer = new StreamWriter(new FileStream(BankPath, FileMode.Append, FileAccess.Write, FileShare.Read), new UTF8Encoding(false), 1 << 16);
            foreach (var line in fresh) writer.WriteLine(line);
        }
        if (lookup is not null) File.WriteAllText(LookupPath, lookup);
        return new ImportSummary(added, already, skipped);
    }

    public static void DeleteLocalCopy()
    {
        if (File.Exists(BankPath)) File.Delete(BankPath);
        if (File.Exists(LookupPath)) File.Delete(LookupPath);
    }
}

public static class HistoryStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    public static string HistoryPath => Path.Combine(BankStore.DataDir, "history.json");

    public static List<SessionResult> Load()
    {
        try
        {
            if (File.Exists(HistoryPath))
                return JsonSerializer.Deserialize<List<SessionResult>>(File.ReadAllText(HistoryPath), Json) ?? new();
        }
        catch { /* start fresh if the file is damaged */ }
        return new();
    }

    public static void Save(List<SessionResult> all)
    {
        Directory.CreateDirectory(BankStore.DataDir);
        var tmp = HistoryPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(all, Json));
        File.Move(tmp, HistoryPath, overwrite: true);
    }

    public static HashSet<string> SeenIds(IEnumerable<SessionResult> all) =>
        all.SelectMany(s => s.Modules).SelectMany(m => m.Items).Select(i => i.QuestionId).ToHashSet();

    /// Questions whose most recent attempt was wrong or blank.
    public static HashSet<string> MissedIds(IEnumerable<SessionResult> all)
    {
        var last = new Dictionary<string, bool>();
        foreach (var s in all.OrderBy(s => s.Date))
            foreach (var i in s.Modules.SelectMany(m => m.Items))
                last[i.QuestionId] = i.Correct;
        return last.Where(kv => !kv.Value).Select(kv => kv.Key).ToHashSet();
    }
}
