import Foundation

public protocol GitHubTokenReading: Sendable {
    /// The gh CLI's OAuth token for github.com, or nil when gh is missing or signed out. Throws
    /// when gh could not answer, which says nothing about the login.
    func token() async throws -> String?
}

/// Reads the token with `gh auth token`. gh owns the token's storage (its keychain item or
/// hosts.yml) and its refresh, so this works wherever gh is signed in and cannot disturb
/// gh's own login. The output is the secret itself: kept in memory only, never logged.
///
/// gh must not be killed after a short wait. Expiring tokens (the default for a new sign-in
/// since gh 2.108) are rotated by this very command: the server retires the old refresh token
/// as soon as it answers, so a gh that dies before storing the new one signs the user out of
/// gh. A slow read therefore stops waiting and leaves gh running
/// (https://github.com/cli/cli/pull/15335).
public actor GitHubCLITokenReader: GitHubTokenReading {
    static let defaultPatience: TimeInterval = 10
    /// gh may wait 60 seconds for its refresh lock and then 2 minutes for the exchange, so a
    /// gh still running after this is stuck rather than refreshing.
    static let hardLimit: TimeInterval = 5 * 60

    private let locator: any CLILocating
    private let runner: any ProcessRunning
    private let username: String?
    private let patience: TimeInterval
    private var running: Task<ProcessResult, Never>?

    public init(locator: any CLILocating, runner: any ProcessRunning, username: String? = nil) {
        self.init(locator: locator, runner: runner, username: username, patience: Self.defaultPatience)
    }

    init(locator: any CLILocating, runner: any ProcessRunning, username: String?, patience: TimeInterval) {
        self.locator = locator
        self.runner = runner
        self.username = username
        self.patience = patience
    }

    public func token() async throws -> String? {
        guard let executable = await locator.locate("gh") else { return nil }
        var environment = await locator.environment(for: executable)
        var arguments = ["auth", "token", "--hostname", "github.com"]
        if let username {
            arguments += ["--user", username]
            environment.removeValue(forKey: "GH_TOKEN")
            environment.removeValue(forKey: "GITHUB_TOKEN")
        }
        // A gh an earlier read gave up on is joined, so slow reads never pile up processes.
        let run = running ?? start(executable, arguments: arguments, environment: environment)
        guard let result = await wait(for: run), result.launched, !result.timedOut else {
            Log.write("auth", "gh auth token did not answer")
            throw ReadError.unavailable
        }
        // Only a clean exit yields a token; a non-zero exit means gh is signed out.
        guard result.exitCode == 0, let output = result.output else { return nil }
        return ProviderText.normalize(String(data: output, encoding: .utf8))
    }

    private func start(_ executable: URL, arguments: [String],
                       environment: [String: String]) -> Task<ProcessResult, Never> {
        let run = Task { [runner] in
            let result = await runner.run(
                executable, arguments: arguments,
                environment: environment, timeout: Self.hardLimit, captureOutput: true)
            self.running = nil
            return result
        }
        running = run
        return run
    }

    /// The run's result, or nil once patience runs out or the caller is cancelled. Neither
    /// ends the run itself: a task group would, as it waits for every child.
    private func wait(for run: Task<ProcessResult, Never>) async -> ProcessResult? {
        let (results, continuation) = AsyncStream<ProcessResult?>.makeStream()
        Task { continuation.yield(await run.value) }
        let timer = Task { [patience] in
            try? await Task.sleep(for: .seconds(patience))
            continuation.yield(nil)
        }
        defer { timer.cancel() }
        for await result in results { return result }
        return nil
    }

    private enum ReadError: Error { case unavailable }
}

/// Copilot's GitHub OAuth token has no single fixed home, so the sources a Copilot user is
/// likely to have are tried in order: (1) the gh CLI, which also backs the standalone
/// Copilot CLI; (2) a `github-copilot` `apps.json`/`hosts.json` (`oauth_token`) under
/// `$XDG_CONFIG_HOME` or `~/.config`, written by copilot.vim/Neovim and older editor
/// extensions. A setup that keeps the token only in an editor's encrypted secret store
/// exposes none and reads as signed out. Read-only and in memory; never written or refreshed.
public struct GitHubCopilotCredentialSource: CredentialSource {
    let tokenReader: any GitHubTokenReading
    let configDirectories: [URL]

    public init(
        tokenReader: any GitHubTokenReading,
        environment: [String: String] = ProcessInfo.processInfo.environment,
        homeDirectory: URL = FileManager.default.homeDirectoryForCurrentUser,
        useLocalFiles: Bool = true
    ) {
        self.tokenReader = tokenReader
        guard useLocalFiles else {
            configDirectories = []
            return
        }
        var directories: [URL] = []
        if let xdg = ProviderText.normalize(environment["XDG_CONFIG_HOME"]) {
            directories.append(URL(fileURLWithPath: xdg, isDirectory: true).appending(path: "github-copilot", directoryHint: .isDirectory))
        }
        directories.append(homeDirectory.appending(path: ".config/github-copilot", directoryHint: .isDirectory))
        var seen = Set<String>()
        configDirectories = directories.filter { seen.insert($0.standardizedFileURL.path).inserted }
    }

    public func read(interactive: Bool) async -> CredentialRead {
        var ghFailed = false
        do {
            if let token = try await tokenReader.token() {
                return .available(ToolCredential(accessToken: token))
            }
        } catch {
            ghFailed = true
        }
        if let token = tokenFromFiles() {
            return .available(ToolCredential(accessToken: token))
        }
        // gh failing to answer is not a logout, so the last good values stay on screen.
        return ghFailed ? .invalid(.temporarilyUnavailable) : .missing
    }

    private func tokenFromFiles() -> String? {
        // apps.json is the current name, hosts.json the legacy one; both share the schema.
        for directory in configDirectories {
            for name in ["apps.json", "hosts.json"] {
                let url = directory.appending(path: name)
                guard FileManager.default.fileExists(atPath: url.path) else { continue }
                do {
                    if let token = Self.oauthToken(in: try Data(contentsOf: url)) { return token }
                } catch {
                    // Never log the file contents or the token; the type is enough.
                    Log.write("auth", "Copilot token file read failed: \(type(of: error))")
                }
            }
        }
        return nil
    }

    /// The file maps an app/host key (e.g. `"github.com:Iv1.abc"`) to an object carrying an
    /// `oauth_token`. Only an entry whose host is exactly github.com qualifies: the token is sent
    /// to api.github.com, and one issued for an Enterprise host must not leave for another server.
    static func oauthToken(in data: Data) -> String? {
        guard let root = try? JSONObject.parse(data) else { return nil }
        for key in root.storage.keys.sorted() where key.split(separator: ":").first?.lowercased() == "github.com" {
            if let token = ProviderText.normalize(root.object(key)?.string("oauth_token")) { return token }
        }
        return nil
    }
}
