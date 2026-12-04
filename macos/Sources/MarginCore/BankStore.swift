import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

public struct Bank: Sendable {
    public var questions: [Question] = []
    public var byId: [String: Question] = [:]
    public var unusable = 0
    public var updated: Date?

    public init() {}
    public var isEmpty: Bool { questions.isEmpty }
    public func count(_ s: Subject) -> Int { questions.filter { $0.section == s }.count }

    public mutating func add(_ q: Question) {
        questions.append(q)
        byId[q.id] = q
    }
}

public struct DownloadProgress: Sendable {
    public var stage: String
    public var done: Int
    public var total: Int
    public var failed: Int
}

public struct DownloadSummary: Sendable {
    public var added: Int
    public var failed: Int
    public var total: Int
    /// True when the run stopped because the question bank kept refusing requests.
    public var blocked = false
}

public struct ImportSummary: Sendable, Equatable {
    public var added: Int
    public var alreadyHere: Int
    public var skipped: Int

    public init(added: Int, alreadyHere: Int, skipped: Int) {
        self.added = added; self.alreadyHere = alreadyHere; self.skipped = skipped
    }
}

public struct BankError: LocalizedError {
    public var message: String
    public var errorDescription: String? { message }
}

/// The local copy of the question bank. Raw responses are kept in bank.jsonl (one question per line),
/// so the download can resume where it stopped and parsing can improve without downloading again.
public enum BankStore {
    static let api = "https://qbank-api.collegeboard.org/msreportingquestionbank-prod/questionbank"
    static let disclosed = "https://saic.collegeboard.org/disclosed/"

    public static var dataDir: URL = {
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSTemporaryDirectory())
        return base.appendingPathComponent("Margin", isDirectory: true)
    }()

    public static var bankURL: URL { dataDir.appendingPathComponent("bank.jsonl") }
    public static var lookupURL: URL { dataDir.appendingPathComponent("lookup.json") }

    public static func load() -> Bank {
        var bank = Bank()
        guard let text = try? String(contentsOf: bankURL, encoding: .utf8) else { return bank }
        let live = loadLiveIds()
        var seenKeys = Set<String>()
        for line in text.split(separator: "\n", omittingEmptySubsequences: true) {
            guard let data = line.data(using: .utf8),
                  let node = try? JSONSerialization.jsonObject(with: data),      // skips a line cut short by a crash
                  let q = Normalizer.question(fromLine: node, liveIds: live) else { continue }
            let key = q.externalId ?? q.ibn ?? q.id
            if !seenKeys.insert(key).inserted || bank.byId[q.id] != nil { continue }
            if !q.gradable { bank.unusable += 1; continue }
            bank.add(q)
        }
        bank.updated = (try? FileManager.default.attributesOfItem(atPath: bankURL.path)[.modificationDate]) as? Date
        return bank
    }

    private static func loadLiveIds() -> Set<String> {
        guard let data = try? Data(contentsOf: lookupURL),
              let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return [] }
        var ids = Set<String>()
        for name in ["readingLiveItems", "mathLiveItems"] {
            for case let s as String in (root[name] as? [Any]) ?? [] { ids.insert(s) }
        }
        return ids
    }

    private static func storedIds() -> Set<String> {
        guard let text = try? String(contentsOf: bankURL, encoding: .utf8) else { return [] }
        var ids = Set<String>()
        for line in text.split(separator: "\n", omittingEmptySubsequences: true) {
            guard let data = line.data(using: .utf8),
                  let o = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                  let stub = o["stub"] as? [String: Any], let id = Normalizer.str(stub["questionId"]) else { continue }
            ids.insert(id)
        }
        return ids
    }

    // ---- download ----

    /// Performs one request and returns the body and HTTP status. Replaceable so the downloader can be tested offline.
    public typealias Transport = @Sendable (URLRequest) async throws -> (Data, Int)

    /// How many questions are fetched at the same time, and how many requests may start each second.
    /// The question bank blocks a computer for a while (it answers 403) when questions are requested
    /// too quickly, so the download keeps a steady, modest pace instead of going as fast as it can.
    public static let defaultParallel = 4
    public static var requestsPerSecond = 8.0

    /// Base pauses, in seconds, for retries and for backing off when the server says to slow down.
    /// Tests shorten them.
    public static var retryBaseSeconds = 0.5
    public static var throttleBaseSeconds = 20.0

    static let refusedMessage = "The question bank is refusing requests from this computer for now (error 403). "
        + "It does this for a while after many questions are downloaded quickly. Wait a while, then try again."

    /// A session of its own: the shared one allows only a handful of connections per host,
    /// which would cap the download no matter how many workers run.
    private static let session: URLSession = {
        let config = URLSessionConfiguration.ephemeral
        config.httpMaximumConnectionsPerHost = 8
        config.timeoutIntervalForRequest = 60
        config.requestCachePolicy = .reloadIgnoringLocalCacheData
        config.httpShouldSetCookies = false
        return URLSession(configuration: config)
    }()

    public static let defaultTransport: Transport = { request in
        try await withCheckedThrowingContinuation { (cont: CheckedContinuation<(Data, Int), Error>) in
            let task = session.dataTask(with: request) { data, response, error in
                if let error { cont.resume(throwing: error); return }
                cont.resume(returning: (data ?? Data(), (response as? HTTPURLResponse)?.statusCode ?? 0))
            }
            task.resume()
        }
    }

    /// Paces the requests and handles "slow down" answers (403, 429, 503). When one arrives, every worker
    /// pauses, then continues at half the pace. If the server still refuses after several pauses in a row,
    /// the run gives up for now: what was downloaded is kept and the next run continues from there.
    private actor Throttle {
        private let maxStrikes = 4
        private var interval: Double
        private var nextStart = Date.distantPast
        private var resumeAt = Date.distantPast
        private var strikes = 0
        private(set) var blocked = false

        init(perSecond: Double) {
            interval = perSecond > 0 ? 1 / perSecond : 0
        }

        /// Waits for this request's turn. False means the run has given up and no request should be made.
        func waitTurn() async -> Bool {
            if blocked { return false }
            let now = Date()
            let start = max(now, nextStart, resumeAt)
            nextStart = start.addingTimeInterval(interval)
            let wait = start.timeIntervalSince(now)
            if wait > 0 { try? await Task.sleep(nanoseconds: UInt64(wait * 1_000_000_000)) }
            return !blocked
        }

        /// Returns true when this call started a new pause. `began` is when the refused request was sent:
        /// requests that were already on their way when a pause started belong to the same refusal, however
        /// late their answers arrive, so they are not counted again.
        func slowDown(began: Date) -> Bool {
            let now = Date()
            if began < resumeAt || blocked { return false }
            strikes += 1
            if strikes >= maxStrikes { blocked = true; return false }
            let delay = min(300, BankStore.throttleBaseSeconds * pow(2, Double(strikes - 1)))
            resumeAt = now.addingTimeInterval(delay)
            if interval > 0 { interval = min(1, interval * 2) }
            return true
        }

        func recovered() { strikes = 0 }
    }

    /// Progress that can be reported from any worker.
    private final class ProgressBox: @unchecked Sendable {
        private let lock = NSLock()
        private var done = 0, failed = 0, total = 0
        private var stage = "Downloading questions"
        private let sink: @Sendable (DownloadProgress) -> Void

        init(_ sink: @escaping @Sendable (DownloadProgress) -> Void) { self.sink = sink }

        func start(total: Int) { update { self.total = total } }
        func paused() { update { self.stage = "Paused because the question bank asked to slow down; continuing shortly" } }

        func finished(ok: Bool) {
            lock.lock()
            done += 1
            if ok { stage = "Downloading questions" } else { failed += 1 }
            let report = done % 10 == 0 || done == total
            let snapshot = DownloadProgress(stage: stage, done: done, total: total, failed: failed)
            lock.unlock()
            if report { sink(snapshot) }
        }

        var counts: (done: Int, failed: Int) {
            lock.lock(); defer { lock.unlock() }
            return (done, failed)
        }

        private func update(_ change: () -> Void) {
            lock.lock()
            change()
            let snapshot = DownloadProgress(stage: stage, done: done, total: total, failed: failed)
            lock.unlock()
            sink(snapshot)
        }
    }

    private struct Todo: Sendable {
        var test: Int
        var externalId: String?
        var ibn: String?
        var stubJSON: String
    }

    private static func request(_ url: String, json body: [String: Any]? = nil) throws -> URLRequest {
        guard let u = URL(string: url) else { throw BankError(message: "Bad address: \(url)") }
        var r = URLRequest(url: u, timeoutInterval: 60)
        r.setValue("application/json", forHTTPHeaderField: "Accept")
        r.setValue("Margin/1.0", forHTTPHeaderField: "User-Agent")
        if let body {
            r.httpMethod = "POST"
            r.setValue("application/json", forHTTPHeaderField: "Content-Type")
            r.httpBody = try JSONSerialization.data(withJSONObject: body)
        }
        return r
    }

    /// One question body as compact single-line JSON, or nil if it could not be fetched. Network errors and
    /// server errors are retried a couple of times; "slow down" answers pause every worker and do not count
    /// as a failure; a question that no longer exists gives up at once.
    private static func fetchDetail(_ item: Todo, _ transport: Transport, _ throttle: Throttle, _ box: ProgressBox) async -> String? {
        var attempts = 0
        var throttled = 0
        while attempts < 3 && throttled < 6 {
            guard await throttle.waitTurn() else { return nil }
            if Task.isCancelled { return nil }
            let began = Date()
            do {
                let req: URLRequest
                if let ext = item.externalId {
                    req = try request(api + "/digital/get-question", json: ["external_id": ext])
                } else if let ibn = item.ibn {
                    let safe = ibn.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed) ?? ibn
                    req = try request(disclosed + safe + ".json")
                } else { return nil }
                let (data, status) = try await transport(req)
                if (200..<300).contains(status) {
                    let node = try JSONSerialization.jsonObject(with: data, options: [.fragmentsAllowed])
                    if node is [String: Any] || node is [Any] {
                        let compact = try JSONSerialization.data(withJSONObject: node)
                        if let s = String(data: compact, encoding: .utf8) {
                            await throttle.recovered()
                            return s
                        }
                    }
                } else if status == 403 || status == 429 || status == 503 {
                    throttled += 1
                    if await throttle.slowDown(began: began) { box.paused() }
                    continue
                } else if status == 404 || status == 410 {
                    return nil
                }
            } catch { /* retried below */ }
            attempts += 1
            if attempts < 3 { try? await Task.sleep(nanoseconds: UInt64(retryBaseSeconds * Double(attempts) * 1_000_000_000)) }
        }
        return nil
    }

    private static func saveLookup(_ transport: Transport) async {
        guard let req = try? request(api + "/lookup"), let (data, status) = try? await transport(req),
              (200..<300).contains(status), (try? JSONSerialization.jsonObject(with: data)) is [String: Any] else { return }
        try? data.write(to: lookupURL, options: .atomic)
    }

    private static func questionList(test: Int, domains: String, _ transport: Transport) async throws -> Data {
        let body: [String: Any] = ["asmtEventId": 99, "test": test, "domain": domains]
        let (data, status) = try await transport(try request(api + "/digital/get-questions", json: body))
        if status == 403 || status == 429 { throw BankError(message: refusedMessage) }
        guard (200..<300).contains(status) else { throw BankError(message: "The question bank answered with an error (\(status)).") }
        return data
    }

    /// Downloads every question not yet stored. Safe to cancel and run again.
    public static func download(parallel: Int = defaultParallel,
                                transport: @escaping Transport = defaultTransport,
                                progress: @escaping @Sendable (DownloadProgress) -> Void = { _ in }) async throws -> DownloadSummary {
        try FileManager.default.createDirectory(at: dataDir, withIntermediateDirectories: true)
        progress(DownloadProgress(stage: "Reading the question list", done: 0, total: 0, failed: 0))

        // The practice-test list and the two question lists are independent, so ask for all three at once.
        async let lookupSaved: Void = saveLookup(transport)
        async let rwList = questionList(test: 1, domains: "INI,CAS,EOI,SEC", transport)
        async let mathList = questionList(test: 2, domains: "H,P,Q,S", transport)
        let lists = try await [rwList, mathList]
        await lookupSaved
        try Task.checkCancellation()

        // Each list is kept as raw JSON until here, because parsed JSON cannot cross between tasks.
        var stubs: [(Int, [String: Any])] = []
        for (index, data) in lists.enumerated() {
            guard let list = try JSONSerialization.jsonObject(with: data) as? [Any] else {
                throw BankError(message: "The question list came back in an unexpected format.")
            }
            for case let o as [String: Any] in list { stubs.append((index + 1, o)) }
        }

        let have = storedIds()
        var keys = Set<String>()
        var todo: [Todo] = []
        for (test, stub) in stubs {
            let ext = Normalizer.nonEmpty(Normalizer.str(stub["external_id"]))
            let ibn = Normalizer.nonEmpty(Normalizer.str(stub["ibn"]))
            guard let id = Normalizer.nonEmpty(Normalizer.str(stub["questionId"])), let key = ext ?? ibn else { continue }
            // The same question is occasionally listed twice under different ids.
            if !keys.insert(key).inserted || have.contains(id) { continue }
            guard let data = try? JSONSerialization.data(withJSONObject: stub), let json = String(data: data, encoding: .utf8) else { continue }
            todo.append(Todo(test: test, externalId: ext, ibn: ext == nil ? ibn : nil, stubJSON: json))
        }

        let total = todo.count
        let box = ProgressBox(progress)
        box.start(total: total)
        if total == 0 { return DownloadSummary(added: 0, failed: 0, total: stubs.count) }

        if !FileManager.default.fileExists(atPath: bankURL.path) { FileManager.default.createFile(atPath: bankURL.path, contents: nil) }
        ensureTrailingNewline()
        let handle = try FileHandle(forWritingTo: bankURL)
        defer { try? handle.close() }
        try handle.seekToEnd()

        let throttle = Throttle(perSecond: requestsPerSecond)
        let workers = min(max(1, parallel), 64, total)
        try await withThrowingTaskGroup(of: (Int, String?).self) { group in
            var next = 0
            while next < workers {
                let i = next; let item = todo[i]; next += 1
                group.addTask { (i, await fetchDetail(item, transport, throttle, box)) }
            }
            while let (i, detail) = try await group.next() {
                if let detail {
                    let line = "{\"test\":\(todo[i].test),\"stub\":\(todo[i].stubJSON),\"detail\":\(detail)}\n"
                    try handle.write(contentsOf: Data(line.utf8))
                }
                box.finished(ok: detail != nil)
                try Task.checkCancellation()
                if next < total {
                    let j = next; let item = todo[j]; next += 1
                    group.addTask { (j, await fetchDetail(item, transport, throttle, box)) }
                }
            }
        }
        let failed = box.counts.failed
        return DownloadSummary(added: total - failed, failed: failed, total: stubs.count, blocked: await throttle.blocked)
    }

    // ---- moving the bank between your own computers ----

    public static let exportExtension = "marginbank"

    /// The id of a stored question line, or nil if the line is not one.
    private static func lineId<S: StringProtocol>(_ raw: S) -> String? {
        guard let data = String(raw).data(using: .utf8),
              let o = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              let stub = o["stub"] as? [String: Any],
              o["detail"] is [String: Any] || o["detail"] is [Any],
              let id = stub["questionId"] as? String, !id.isEmpty else { return nil }
        return id
    }

    /// A download cut short by a crash can leave half a line at the end. Start the next write on a fresh line.
    private static func ensureTrailingNewline() {
        guard let handle = try? FileHandle(forUpdating: bankURL) else { return }
        defer { try? handle.close() }
        guard let size = try? handle.seekToEnd(), size > 0 else { return }
        try? handle.seek(toOffset: size - 1)
        if let last = try? handle.read(upToCount: 1), last != Data([0x0A]) {
            _ = try? handle.seekToEnd()
            try? handle.write(contentsOf: Data([0x0A]))
        }
    }

    /// Writes every stored question, plus the practice-test list, to one file. Returns how many questions it holds.
    /// The file is a header line followed by the same one-question-per-line format the app stores.
    public static func exportBank(to url: URL) throws -> Int {
        guard let text = try? String(contentsOf: bankURL, encoding: .utf8) else {
            throw BankError(message: "There are no downloaded questions to export yet.")
        }
        if url.standardizedFileURL.path == bankURL.standardizedFileURL.path {
            throw BankError(message: "Choose a different place to save the export.")
        }
        var ids = Set<String>()
        var lines: [Substring] = []
        for raw in text.split(separator: "\n", omittingEmptySubsequences: true) {
            if let id = lineId(raw), ids.insert(id).inserted { lines.append(raw) }
        }
        if lines.isEmpty { throw BankError(message: "There are no downloaded questions to export yet.") }

        var header: [String: Any] = ["marginBank": 1, "exported": ISO8601DateFormatter().string(from: Date()), "count": lines.count]
        if let data = try? Data(contentsOf: lookupURL), let lookup = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] {
            header["lookup"] = lookup
        }
        var out = try JSONSerialization.data(withJSONObject: header)
        out.append(0x0A)
        for line in lines {
            out.append(contentsOf: line.utf8)
            out.append(0x0A)
        }
        try out.write(to: url, options: .atomic)
        return lines.count
    }

    /// Adds the questions in an exported file (or a raw bank.jsonl) to the local bank.
    /// Questions already stored are left alone, so importing the same file twice is harmless.
    public static func importBank(from url: URL) throws -> ImportSummary {
        if url.standardizedFileURL.path == bankURL.standardizedFileURL.path {
            throw BankError(message: "That is the bank this app is already using.")
        }
        guard let data = try? Data(contentsOf: url) else { throw BankError(message: "That file could not be opened.") }
        guard let text = String(data: data, encoding: .utf8) else { throw BankError(message: "That file does not contain Margin questions.") }
        try FileManager.default.createDirectory(at: dataDir, withIntermediateDirectories: true)

        var have = storedIds()
        var summary = ImportSummary(added: 0, alreadyHere: 0, skipped: 0)
        var lookup: Data?
        var fresh = Data()
        var first = true
        for raw in text.split(separator: "\n", omittingEmptySubsequences: true) {
            if raw.allSatisfy({ $0.isWhitespace }) { continue }
            if first {
                first = false
                if let lineData = String(raw).data(using: .utf8),
                   let head = (try? JSONSerialization.jsonObject(with: lineData)) as? [String: Any], head["marginBank"] != nil {
                    if let l = head["lookup"] as? [String: Any] { lookup = try? JSONSerialization.data(withJSONObject: l) }
                    continue
                }
            }
            guard let id = lineId(raw) else { summary.skipped += 1; continue }
            if !have.insert(id).inserted { summary.alreadyHere += 1; continue }
            fresh.append(contentsOf: raw.utf8)
            fresh.append(0x0A)
            summary.added += 1
        }
        if summary.added == 0 && summary.alreadyHere == 0 { throw BankError(message: "That file does not contain Margin questions.") }

        if !fresh.isEmpty {
            if !FileManager.default.fileExists(atPath: bankURL.path) { FileManager.default.createFile(atPath: bankURL.path, contents: nil) }
            ensureTrailingNewline()
            let handle = try FileHandle(forWritingTo: bankURL)
            defer { try? handle.close() }
            try handle.seekToEnd()
            try handle.write(contentsOf: fresh)
        }
        if let lookup { try? lookup.write(to: lookupURL, options: .atomic) }
        return summary
    }

    public static func deleteLocalCopy() {
        try? FileManager.default.removeItem(at: bankURL)
        try? FileManager.default.removeItem(at: lookupURL)
    }
}

public enum HistoryStore {
    public static var historyURL: URL { BankStore.dataDir.appendingPathComponent("history.json") }

    public static func load() -> [SessionResult] {
        guard let data = try? Data(contentsOf: historyURL) else { return [] }
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        return (try? decoder.decode([SessionResult].self, from: data)) ?? []
    }

    public static func save(_ all: [SessionResult]) throws {
        try FileManager.default.createDirectory(at: BankStore.dataDir, withIntermediateDirectories: true)
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        try encoder.encode(all).write(to: historyURL, options: .atomic)
    }

    public static func seenIds(_ all: [SessionResult]) -> Set<String> {
        Set(all.flatMap { $0.modules }.flatMap { $0.items }.map { $0.questionId })
    }

    /// Questions whose most recent attempt was wrong or blank.
    public static func missedIds(_ all: [SessionResult]) -> Set<String> {
        var last: [String: Bool] = [:]
        for s in all.sorted(by: { $0.date < $1.date }) {
            for i in s.modules.flatMap({ $0.items }) { last[i.questionId] = i.correct }
        }
        return Set(last.filter { !$0.value }.keys)
    }
}
