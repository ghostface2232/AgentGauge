import CryptoKit
import Foundation

/// A local history partition. Provider IDs and credentials stay in memory.
enum UsageIdentity {
    static func hash(subject: String?, token: String) -> String {
        let value = subject.map { "account\0\($0)" } ?? "token\0\(token)"
        return SHA256.hash(data: Data(value.utf8)).map { String(format: "%02x", Int($0)) }.joined()
    }

    static func forGitHubLogin(_ login: String?) -> String? {
        guard let login, let validated = ToolAccount.validatedLabel(login, for: .githubCopilot) else { return nil }
        return hash(subject: "github.com\0\(validated.lowercased())", token: "")
    }
}

/// A CLI-owned OAuth credential, held in memory only. AgentGauge never writes, refreshes,
/// or logs these; rotation stays with the official CLI.
public struct ToolCredential: Sendable, Equatable {
    public var accessToken: String
    public var accountID: String?
    var accountIdentity: String?
    var verifiedPlan: String?
    var historyIdentity: String?
    public var expiresAt: Date?
    public var plan: String?

    public init(accessToken: String, accountID: String? = nil, expiresAt: Date? = nil, plan: String? = nil) {
        self.accessToken = accessToken
        self.accountID = accountID
        self.expiresAt = expiresAt
        self.plan = plan
    }
}

public enum CredentialProblem: Sendable, Equatable {
    case expired
    /// Expired or blanked, and the CLI would refuse to refresh it (see
    /// `CredentialParsing.claude`), so only a new sign-in helps.
    case expiredUnrefreshable
    case noToken
    case unreadable
    case keychainDenied
    /// The source did not answer (a slow `gh`), which says nothing about the login.
    case temporarilyUnavailable

    /// Whether running the CLI's own bootstrap could fix it. A denied keychain prompt or an
    /// unreadable file is not something a token refresh repairs.
    var isRefreshable: Bool { self == .expired || self == .noToken }

    /// Whether the card should ask the user to sign in again.
    var requiresSignIn: Bool { isRefreshable || self == .expiredUnrefreshable }
}

public enum CredentialRead: Sendable, Equatable {
    case available(ToolCredential)
    /// Never signed in on this Mac: a clean "no data" state, not a failure.
    case missing
    case invalid(CredentialProblem)

    /// The credential could not be seen at all, so nothing is known about whose it is, or
    /// whether it changed. Every other outcome read the source and can be judged.
    var leavesAccountUnknown: Bool {
        self == .invalid(.unreadable) || self == .invalid(.keychainDenied) || self == .invalid(.temporarilyUnavailable)
    }
}

public protocol CredentialSource: Sendable {
    /// `interactive` is true for a user-initiated read, which may show the keychain prompt
    /// again after an earlier denial; background reads never re-ask.
    func read(interactive: Bool) async -> CredentialRead
}

/// Pure parsing of the CLIs' credential documents, shared by every source and the tests.
public enum CredentialParsing {
    /// Claude Code's document — the same JSON whether it sits in the macOS keychain item
    /// "Claude Code-credentials" or in `~/.claude/.credentials.json`:
    /// `{ "claudeAiOauth": { "accessToken", "expiresAt" (ms), "subscriptionType", "rateLimitTier" } }`.
    public static func claude(from data: Data, now: Date) -> CredentialRead {
        guard let root = try? JSONObject.parse(data) else { return .invalid(.unreadable) }
        // Signing out removes only this object: the document (the keychain item, or the file)
        // stays behind holding other logins such as `mcpOAuth`, so its absence means signed out.
        guard let oauth = root.object("claudeAiOauth") else { return .missing }
        guard let token = oauth.string("accessToken"), !token.isEmpty else {
            return .invalid(isClaudeRefreshable(oauth) ? .noToken : .expiredUnrefreshable)
        }
        let expiresAt = oauth.int64("expiresAt").map { Date(timeIntervalSince1970: TimeInterval($0) / 1000) }
        if let expiresAt, expiresAt <= now {
            return .invalid(isClaudeRefreshable(oauth) ? .expired : .expiredUnrefreshable)
        }
        return .available(ToolCredential(
            accessToken: token,
            expiresAt: expiresAt,
            plan: claudePlan(subscriptionType: oauth.string("subscriptionType"), rateLimitTier: oauth.string("rateLimitTier"))))
    }

    /// Mirrors Claude Code's own refresh precondition (2.1.288, `checkAndRefreshOAuthTokenIfNeeded`):
    /// it returns "not_refreshable" unless the document has a refresh token and either a
    /// `scopes` array containing `user:inference` or a `subscriptionType`. A stripped
    /// three-field document (`accessToken`/`refreshToken`/`expiresAt`) has been observed in the
    /// keychain item; for it every CLI command, even the forced 401 path, declines to refresh,
    /// so delegating to the CLI would only spawn it to no effect. A dead login has also been
    /// observed (2.1.348 on Windows) with its plan fields kept, `accessToken` and `refreshToken`
    /// blanked and `expiresAt` 0, which the CLI reports as signed out.
    static func isClaudeRefreshable(_ oauth: JSONObject) -> Bool {
        guard let refreshToken = oauth.string("refreshToken"), !refreshToken.isEmpty else { return false }
        let scopes = (oauth.storage["scopes"] as? [Any])?.compactMap { $0 as? String } ?? []
        return scopes.contains("user:inference") || ProviderText.normalize(oauth.string("subscriptionType")) != nil
    }

    /// Codex's `auth.json`: `{ "tokens": { "access_token", "account_id" } }`. There is no
    /// expiry field, so expiry comes from the access token's own JWT `exp` claim.
    public static func codex(from data: Data, now: Date, scopeHistory: Bool = false) -> CredentialRead {
        guard let root = try? JSONObject.parse(data) else { return .invalid(.unreadable) }
        // No ChatGPT login in the file (signed out, or an API-key-only setup).
        guard let tokens = root.object("tokens") else { return .missing }
        guard let token = tokens.string("access_token"), !token.isEmpty else { return .invalid(.noToken) }
        let expiresAt = jwtExpiry(token)
        if let expiresAt, expiresAt <= now { return .invalid(.expired) }
        let accountID = tokens.string("account_id")
        var credential = ToolCredential(accessToken: token, accountID: accountID, expiresAt: expiresAt)
        let authClaim = "https://api.openai.com/auth"
        let identity = tokens.string("id_token").flatMap(jwtClaims)
        let access = jwtClaims(token)
        let identityAuth = identity?.object(authClaim)
        let accessAuth = access?.object(authClaim)
        // A workspace ID alone does not distinguish members of that workspace.
        let user = accessAuth?.string("chatgpt_user_id") ?? identityAuth?.string("chatgpt_user_id")
            ?? identity?.string("sub") ?? access?.string("sub")
        let workspace = accountID ?? accessAuth?.string("chatgpt_account_id") ?? identityAuth?.string("chatgpt_account_id")
        let subject = ProviderText.normalize(user).map { "\($0)\0\(workspace ?? "")" }
        if let subject, !subject.hasSuffix("\0") {
            credential.accountIdentity = UsageIdentity.hash(subject: subject, token: token)
        }
        if scopeHistory { credential.historyIdentity = UsageIdentity.hash(subject: subject, token: token) }
        return .available(credential)
    }

    /// Re-checks a cached credential's expiry without re-reading its source.
    static func revalidated(_ credential: ToolCredential, now: Date) -> CredentialRead {
        if let expiresAt = credential.expiresAt, expiresAt <= now { return .invalid(.expired) }
        return .available(credential)
    }

    /// The `exp` claim of a JWT payload, read without validating the signature — only the
    /// expiry is needed, not trust in the token. Nil when the value is not a decodable JWT.
    public static func jwtExpiry(_ jwt: String) -> Date? {
        guard let seconds = jwtClaims(jwt)?.int64("exp") else { return nil }
        return Date(timeIntervalSince1970: TimeInterval(seconds))
    }

    /// The decoded (unverified) payload of a JWT, or nil when it is not one.
    static func jwtClaims(_ jwt: String) -> JSONObject? {
        let parts = jwt.split(separator: ".", omittingEmptySubsequences: false)
        guard parts.count >= 2 else { return nil }
        var base64 = parts[1].replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        base64 += String(repeating: "=", count: (4 - base64.count % 4) % 4)
        guard let payload = Data(base64Encoded: base64) else { return nil }
        return try? JSONObject.parse(payload)
    }

    /// Cursor's session JWT (`cursorAuth/accessToken`). The `sub` claim's last `|`-segment is
    /// the user id that completes the web-session cookie (`auth0|user_x` → `user_x`), so a
    /// token without a usable one cannot authenticate and reads as unreadable. Cursor
    /// refreshes this token itself while it runs; an expired one needs the Cursor app.
    public static func cursor(accessToken: String?, now: Date) -> CredentialRead {
        guard let token = ProviderText.normalize(accessToken) else { return .missing }
        guard let claims = jwtClaims(token), let subject = claims.string("sub") else { return .invalid(.unreadable) }
        let userID = subject.split(separator: "|").last.map(String.init) ?? subject
        guard !userID.isEmpty, userID.allSatisfy({ $0.isASCII && ($0.isLetter || $0.isNumber || "._-".contains($0)) }) else {
            return .invalid(.unreadable)
        }
        let expiresAt = claims.int64("exp").map { Date(timeIntervalSince1970: TimeInterval($0)) }
        if let expiresAt, expiresAt <= now { return .invalid(.expired) }
        var credential = ToolCredential(accessToken: token, accountID: userID, expiresAt: expiresAt)
        credential.accountIdentity = UsageIdentity.hash(subject: userID, token: token)
        return .available(credential)
    }

    /// The plan from the profile Claude Code caches in `~/.claude.json` (`oauthAccount`).
    /// The credential document only rewrites `subscriptionType`/`rateLimitTier` when the access
    /// token next rotates, so after a plan change it keeps naming the old plan for hours while
    /// the usage windows already follow the new one; the profile is refetched from the server
    /// and moves first. Only personal Max/Pro accounts are read, and anything else (or an
    /// unreadable document) returns nil so the caller keeps the credential's own plan.
    public static func claudeProfilePlan(from data: Data) -> String? {
        claudeProfile(from: data).plan
    }

    static func claudeProfile(from data: Data) -> (plan: String?, subject: String?) {
        guard let root = try? JSONObject.parse(data),
              let account = root.object("oauthAccount") else { return (nil, nil) }
        let subject = ProviderText.normalize(account.string("accountUuid"))
            .map { "\($0)\0\(account.string("organizationUuid") ?? "")" }
        guard let type = account.string("organizationType")?.lowercased(),
              type.hasPrefix("claude_") else { return (nil, subject) }
        let subscription = String(type.dropFirst("claude_".count))
        guard subscription == "max" || subscription == "pro" else { return (nil, subject) }
        return (claudePlan(subscriptionType: subscription, rateLimitTier: account.string("organizationRateLimitTier")), subject)
    }

    public static func claudePlan(subscriptionType: String?, rateLimitTier: String?) -> String? {
        guard let type = ProviderText.normalize(subscriptionType)?.lowercased() else { return nil }
        let tier = rateLimitTier?.lowercased() ?? ""
        switch type {
        // Anthropic folded the 20x Max tier into Ultra, which has no 5-hour window.
        case "max" where tier.contains("20x") || tier.contains("ultra"): return "Ultra"
        case "max" where tier.contains("5x"): return "Max 5x"
        case "max": return "Max"
        case "pro": return "Pro"
        case "free": return "Free"
        case "team": return "Team"
        case "enterprise": return "Enterprise"
        default: return type.prefix(1).uppercased() + type.dropFirst()
        }
    }
}

/// Reads a CLI's credential file, retrying briefly on a failure that looks like the CLI
/// rewriting it. Reads are uncoordinated, so one can land inside the CLI's own token
/// rotation and see a half-written file — indistinguishable from corruption on a single
/// attempt. Absence is decided once up front: only a file that was never there is "not
/// signed in", because that empty state overwrites the last good snapshot.
struct CredentialFileReader: Sendable {
    static let attempts = 3

    func read(_ url: URL, parse: @Sendable (Data) -> CredentialRead) async -> CredentialRead {
        guard FileManager.default.fileExists(atPath: url.path) else { return .missing }
        for attempt in 1...Self.attempts {
            do {
                let result = parse(try Data(contentsOf: url))
                if result == .invalid(.unreadable), attempt < Self.attempts {
                    try? await Task.sleep(for: .milliseconds(60))
                    continue
                }
                return result
            } catch let error as CocoaError where error.code == .fileReadNoPermission {
                // Permissions are not transient; no wait fixes them.
                Log.write("auth", "Credential file not readable: permission denied")
                return .invalid(.unreadable)
            } catch {
                if attempt < Self.attempts {
                    try? await Task.sleep(for: .milliseconds(60))
                    continue
                }
                Log.write("auth", "Credential read failed after \(attempt) attempt(s): \(type(of: error))")
            }
        }
        return .invalid(.unreadable)
    }
}

/// Codex keeps its OAuth tokens in `$CODEX_HOME/auth.json` (default `~/.codex`).
public struct CodexCredentialSource: CredentialSource {
    let fileURL: URL
    let now: @Sendable () -> Date
    let scopeHistory: Bool

    public init(
        environment: [String: String] = ProcessInfo.processInfo.environment,
        homeDirectory: URL = FileManager.default.homeDirectoryForCurrentUser,
        now: @escaping @Sendable () -> Date = { Date() },
        scopeHistory: Bool = false
    ) {
        let home = ProviderText.normalize(environment["CODEX_HOME"])
            .map { URL(fileURLWithPath: $0, isDirectory: true) }
            ?? homeDirectory.appending(path: ".codex", directoryHint: .isDirectory)
        fileURL = home.appending(path: "auth.json")
        self.now = now
        self.scopeHistory = scopeHistory
    }

    public func read(interactive: Bool) async -> CredentialRead {
        let now = self.now
        return await CredentialFileReader().read(fileURL) {
            CredentialParsing.codex(from: $0, now: now(), scopeHistory: scopeHistory)
        }
    }
}
