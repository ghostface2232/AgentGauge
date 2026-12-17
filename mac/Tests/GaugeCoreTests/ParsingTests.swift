import Foundation
import XCTest
@testable import GaugeCore

final class TimestampTests: XCTestCase {
    func testOffsetKeepsInstant() {
        let date = Timestamp.parse("2026-10-19T09:00:00+09:00")
        XCTAssertEqual(date, Date(timeIntervalSince1970: 1_792_368_000))
    }

    func testMissingOffsetIsUTC() {
        XCTAssertEqual(Timestamp.parse("2026-10-19T00:00:00"), Date(timeIntervalSince1970: 1_792_368_000))
        XCTAssertEqual(Timestamp.parse("2026-10-19"), Date(timeIntervalSince1970: 1_792_368_000))
    }

    func testMicrosecondFraction() throws {
        let date = try XCTUnwrap(Timestamp.parse("2026-10-19T00:00:00.250000Z"))
        XCTAssertEqual(date.timeIntervalSince1970, 1_792_368_000.25, accuracy: 0.0001)
    }

    func testRejectsMalformed() {
        XCTAssertNil(Timestamp.parse("2026-02-30"))
        XCTAssertNil(Timestamp.parse("not a date"))
        XCTAssertNil(Timestamp.parse("2026-10-19T25:00:00Z"))
    }
}

final class ClaudeParserTests: XCTestCase {
    func testLegacyWindowsAndScopedWeekly() throws {
        let json = """
        {
          "five_hour": { "utilization": 42.5, "resets_at": "2026-10-19T05:00:00+00:00" },
          "seven_day": { "utilization": 10, "resets_at": "2026-10-22T00:00:00Z" },
          "seven_day_opus": null,
          "limits": [
            { "kind": "session", "group": "session", "percent": 42.5 },
            { "kind": "weekly_scoped", "group": "weekly", "percent": 61, "is_active": false,
              "resets_at": "2026-10-22T00:00:00Z",
              "scope": { "model": { "id": "fable", "display_name": "Fable" } } },
            { "kind": "weekly_scoped", "group": "weekly", "percent": 5,
              "scope": { "model": { "id": "all-models", "display_name": "All models" } } }
          ]
        }
        """
        let windows = try ClaudeUsageParser.windows(from: Data(json.utf8))
        XCTAssertEqual(windows.map(\.id), ["fiveHour", "weekly", "claude-weekly-scoped-fable"])
        XCTAssertEqual(windows[0].usedRatio, 0.425, accuracy: 0.0001)
        XCTAssertEqual(windows[0].duration, 5 * 3600)
        XCTAssertEqual(windows[2].groupLabel, "Fable")
        XCTAssertEqual(windows[2].usedRatio, 0.61, accuracy: 0.0001)
    }

    func testFableGrantDeadlineIsSeparateFromWindowResetAndBalanceIsScoped() throws {
        let data = Data("""
        {
          "seven_day": {"utilization": 10},
          "limits": [{"kind":"weekly_scoped","group":"weekly","percent":50,
            "scope":{"model":{"display_name":"Fable"}}}],
          "cedar_ember": {"eligible":true,"grants":[
            {"resets_left":1,"paused":false,"starts_at":"2026-11-09T18:00:00Z",
              "ends_at":"2027-03-09T07:59:00Z","clears":["seven_day_overage_included"]},
            {"resets_left":0,"paused":false,"starts_at":"2026-11-09T18:00:00Z",
              "ends_at":"2027-03-09T07:59:00Z","clears":["seven_day_overage_included"]}
          ]}
        }
        """.utf8)
        let now = try XCTUnwrap(Timestamp.parse("2027-03-08T00:00:00Z"))
        let payload = try ClaudeUsageParser.payload(from: data, now: now)
        let deadline = try XCTUnwrap(ResetCreditDeadline.upcoming(payload.resetCreditDeadlines, now: now))
        XCTAssertEqual(deadline.scope, "Fable")
        XCTAssertEqual(deadline.count, 1)
        XCTAssertEqual(deadline.expiresAt, Timestamp.parse("2027-03-09T07:59:00Z"))
        XCTAssertEqual(payload.windows.map(\.resetCredits), [0, 1])
    }

    func testNullUtilizationOmitsWindow() throws {
        let windows = try ClaudeUsageParser.windows(from: Data(#"{"five_hour":{"utilization":null},"seven_day":{"utilization":3}}"#.utf8))
        XCTAssertEqual(windows.map(\.type), [.weekly])
    }
}

final class CodexParserTests: XCTestCase {
    func testWrongTypesForKnownFieldsFailWhileNullRemainsEmpty() throws {
        for json in [#"{"rate_limit":"unexpected"}"#, #"{"rate_limit":{"primary_window":[]}}"#,
                     #"{"rate_limit":null,"additional_rate_limits":{}}"#] {
            XCTAssertThrowsError(try CodexUsageParser.payload(from: Data(json.utf8))) {
                XCTAssertEqual($0 as? UsageFetchError, .invalidResponse)
            }
        }
        let empty = #"{"rate_limit":{"primary_window":null},"additional_rate_limits":null}"#
        XCTAssertTrue(try CodexUsageParser.payload(from: Data(empty.utf8)).windows.isEmpty)
    }

    func testNamedOnlyAppServerQuotaIsNotDuplicatedAsAccountWide() throws {
        let reply = """
        {"id":2,"result":{
          "rateLimits":{"limitId":"gpt_reserve","planType":"pro","primary":{"usedPercent":45,"windowDurationMins":300}},
          "rateLimitsByLimitId":{"gpt_reserve":{"limitName":"GPT Reserve","primary":{"usedPercent":45,"windowDurationMins":300}}}
        }}
        """
        let payload = try XCTUnwrap(CodexUsageParser.appServerPayload(from: Data(reply.utf8)))
        XCTAssertEqual(payload.plan, "Pro 200")
        XCTAssertEqual(payload.windows.map(\.id), ["codex-additional-gpt-reserve-18000"])
        XCTAssertEqual(payload.windows.first?.groupLabel, "Luna Reserve")
    }

    func testCreditDetailsOnlyIncludeAvailableDatedCredits() throws {
        let data = Data("""
        {"credits":[
          {"status":"available","expires_at":"2027-03-09T07:59:00Z"},
          {"status":"redeemed","expires_at":"2027-03-08T07:59:00Z"},
          {"status":"available","expires_at":null}
        ]}
        """.utf8)
        let deadlines = try XCTUnwrap(CodexUsageParser.resetCreditDeadlines(from: data))
        XCTAssertEqual(deadlines.map(\.expiresAt), [Timestamp.parse("2027-03-09T07:59:00Z")!])
    }

    func testMalformedCreditDetailsCannotReplaceKnownDeadlines() throws {
        let malformed = Data(#"{"credits":[{"status":"available","expires_at":42}]}"#.utf8)
        XCTAssertNil(try CodexUsageParser.resetCreditDeadlines(from: malformed))
    }

    func testWeeklyOnlyPrimaryIsClassifiedByDuration() throws {
        let json = """
        { "plan_type": "plus",
          "rate_limit": {
            "primary_window": { "used_percent": 30, "reset_at": 1792368000, "limit_window_seconds": 604800 },
            "secondary_window": null } }
        """
        let payload = try CodexUsageParser.payload(from: Data(json.utf8))
        XCTAssertEqual(payload.plan, "Plus")
        XCTAssertEqual(payload.windows.map(\.type), [.weekly])
        XCTAssertEqual(payload.windows[0].duration, 604_800)
        XCTAssertNil(payload.resetCredits)
    }

    func testFreePlanThirtyDayWindowIsABillingCycle() throws {
        let json = """
        { "plan_type": "free",
          "rate_limit": {
            "primary_window": { "used_percent": 11, "reset_at": 1795536525, "limit_window_seconds": 2592000 },
            "secondary_window": null } }
        """
        let payload = try CodexUsageParser.payload(from: Data(json.utf8))
        XCTAssertEqual(payload.plan, "Free")
        XCTAssertEqual(payload.windows.map(\.type), [.billingCycle])
        XCTAssertEqual(payload.windows[0].duration, 2_592_000)

        let reply = #"{"id":2,"result":{"rateLimits":{"planType":"free","primary":{"usedPercent":11,"windowDurationMins":43200}}}}"#
        let appServer = try XCTUnwrap(CodexUsageParser.appServerPayload(from: Data(reply.utf8)))
        XCTAssertEqual(appServer.windows.map(\.type), [.billingCycle])
    }

    func testCodexProTiersUseMarketedNames() throws {
        let cases = ["prolite": "Pro 100", "pro": "Pro 200", "promax": "Pro 500", "PROMAX": "Pro 500", "plus": "Plus"]
        for (raw, expected) in cases {
            let payload = try CodexUsageParser.payload(from: Data(#"{ "plan_type": "\#(raw)", "rate_limit": {} }"#.utf8))
            XCTAssertEqual(payload.plan, expected, raw)
        }
    }

    func testBothWindowsAdditionalLimitsAndCredits() throws {
        let json = """
        { "plan_type": "pro",
          "rate_limit": {
            "primary_window": { "used_percent": 12, "reset_at": 1792368000, "limit_window_seconds": 18000 },
            "secondary_window": { "used_percent": 55, "reset_at": 1792800000, "limit_window_seconds": 604800 } },
          "additional_rate_limits": [
            { "limit_name": "GPT Reserve", "metered_feature": "gpt_reserve",
              "rate_limit": { "primary_window": { "used_percent": 80, "reset_at": 1792368000, "limit_window_seconds": 18000 } } },
            { "limit_name": "", "rate_limit": {} } ],
          "rate_limit_reset_credits": { "available_count": 2, "applicable_available_count": 0 } }
        """
        let payload = try CodexUsageParser.payload(from: Data(json.utf8))
        XCTAssertEqual(payload.plan, "Pro 200")
        XCTAssertEqual(payload.windows.map(\.id), ["fiveHour", "weekly", "codex-additional-gpt-reserve-18000"])
        XCTAssertEqual(payload.windows[2].groupLabel, "Luna Reserve")
        XCTAssertEqual(payload.resetCredits, 2)
    }

    func testUnreadableReportedWindowFailsTheRead() throws {
        let json = #"""
        {"rate_limit":{"primary_window":{"used_percent":5,"limit_window_seconds":18000},
                       "secondary_window":{"used_percent":25,"limit_window_seconds":3600}}}
        """#
        XCTAssertThrowsError(try CodexUsageParser.payload(from: Data(json.utf8))) {
            XCTAssertEqual($0 as? UsageFetchError, .invalidResponse)
        }
    }

    func testAppServerRejectsUnreadableAccountWindowEvenWithNamedLimit() throws {
        let reply = #"""
        {"id":2,"result":{"rateLimitsByLimitId":{
          "codex":{"primary":{"windowDurationMins":10080}},
          "gpt_reserve":{"primary":{"usedPercent":45,"windowDurationMins":300}}
        }}}
        """#
        XCTAssertNil(try CodexUsageParser.appServerPayload(from: Data(reply.utf8)))
    }

    func testAppServerNormalizesWeeklyAndScopedLimits() throws {
        let reply = Data("""
        {"id":2,"result":{"accountId":"test-account",
          "rateLimits":{"planType":"pro","primary":{"usedPercent":29,"windowDurationMins":10080,"resetsAt":1800000000}},
          "rateLimitResetCredits":{"availableCount":1,"credits":[{"status":"available","expiresAt":1800000100}]},
          "rateLimitsByLimitId":{
            "codex":{"primary":{"usedPercent":29,"windowDurationMins":10080}},
            "gpt_reserve":{"limitName":"GPT Reserve","primary":{"usedPercent":45,"windowDurationMins":300}},
            "unknown":{"primary":{"usedPercent":45,"windowDurationMins":60}}
          }
        }}
        """.utf8)
        let payload = try XCTUnwrap(CodexUsageParser.appServerPayload(from: reply, accountID: "test-account"))
        XCTAssertEqual(payload.plan, "Pro 200")
        XCTAssertEqual(payload.windows.map(\.id), ["weekly", "codex-additional-gpt-reserve-18000"])
        XCTAssertEqual(payload.windows.last?.groupLabel, "Luna Reserve")
        XCTAssertEqual(payload.resetCredits, 1)
        XCTAssertEqual(payload.resetCreditDeadlines?.first?.expiresAt, Date(timeIntervalSince1970: 1_800_000_100))
        XCTAssertNil(try CodexUsageParser.appServerPayload(from: reply, accountID: "another-account"))
    }

    func testLegacyPositionalShapeHasNoDuration() throws {
        let json = #"{"rate_limit":{"primary_window":{"used_percent":5},"secondary_window":{"used_percent":7}}}"#
        let windows = try CodexUsageParser.payload(from: Data(json.utf8)).windows
        XCTAssertEqual(windows.map(\.type), [.fiveHour, .weekly])
        XCTAssertNil(windows[0].duration)
    }
}

final class CredentialParsingTests: XCTestCase {
    let now = Date(timeIntervalSince1970: 1_792_368_000)

    func testClaudeDocument() {
        let json = #"{"claudeAiOauth":{"accessToken":"tok","expiresAt":1892368000000,"subscriptionType":"max","rateLimitTier":"default_claude_max_20x"}}"#
        guard case .available(let credential) = CredentialParsing.claude(from: Data(json.utf8), now: now) else {
            return XCTFail("expected a credential")
        }
        XCTAssertEqual(credential.accessToken, "tok")
        XCTAssertEqual(credential.plan, "Ultra")
    }

    func testClaudeExpiredAndMalformed() {
        let expired = #"{"claudeAiOauth":{"accessToken":"tok","refreshToken":"r","expiresAt":1000,"scopes":["user:profile","user:inference"]}}"#
        XCTAssertEqual(CredentialParsing.claude(from: Data(expired.utf8), now: now), .invalid(.expired))
        XCTAssertEqual(CredentialParsing.claude(from: Data("{".utf8), now: now), .invalid(.unreadable))
        XCTAssertEqual(CredentialParsing.claude(from: Data(#"{"claudeAiOauth":{"accessToken":""}}"#.utf8), now: now), .invalid(.expiredUnrefreshable))
        let blankToken = #"{"claudeAiOauth":{"accessToken":"","refreshToken":"r","subscriptionType":"max"}}"#
        XCTAssertEqual(CredentialParsing.claude(from: Data(blankToken.utf8), now: now), .invalid(.noToken))
        // A dead login as Claude Code leaves it: the plan stays, both tokens are blanked.
        let dead = #"{"claudeAiOauth":{"accessToken":"","refreshToken":"","expiresAt":0,"scopes":["user:inference"],"subscriptionType":"max"}}"#
        XCTAssertEqual(CredentialParsing.claude(from: Data(dead.utf8), now: now), .invalid(.expiredUnrefreshable))
    }

    func testSignedOutDocumentsReadAsMissing() {
        // `claude /logout` drops `claudeAiOauth` but keeps the item for MCP logins.
        let claude = #"{"mcpOAuth":{"server":{"accessToken":""}}}"#
        XCTAssertEqual(CredentialParsing.claude(from: Data(claude.utf8), now: now), .missing)
        XCTAssertEqual(CredentialParsing.claude(from: Data("{}".utf8), now: now), .missing)
        XCTAssertEqual(CredentialParsing.codex(from: Data(#"{"auth_mode":"apikey","tokens":null}"#.utf8), now: now), .missing)
    }

    func testClaudeExpiredRefreshabilityMirrorsTheCLI() {
        func read(_ oauth: String) -> CredentialRead {
            let json = #"{"claudeAiOauth":{"accessToken":"tok","expiresAt":1000,"# + oauth + "}}"
            return CredentialParsing.claude(from: Data(json.utf8), now: now)
        }
        XCTAssertEqual(read(#""refreshToken":"r","subscriptionType":"max""#), .invalid(.expired))
        // The stripped document observed in the keychain item: Claude Code refuses to refresh it.
        XCTAssertEqual(read(#""refreshToken":"r""#), .invalid(.expiredUnrefreshable))
        XCTAssertEqual(read(#""refreshToken":"r","scopes":["user:profile"]"#), .invalid(.expiredUnrefreshable))
        XCTAssertEqual(read(#""subscriptionType":"max""#), .invalid(.expiredUnrefreshable))
        XCTAssertEqual(read(#""refreshToken":"","subscriptionType":"max""#), .invalid(.expiredUnrefreshable))
    }

    func testCodexJWTExpiry() {
        // Payload {"exp":1000} (already expired).
        let token = "eyJhbGciOiJub25lIn0.eyJleHAiOjEwMDB9.sig"
        XCTAssertEqual(CredentialParsing.jwtExpiry(token), Date(timeIntervalSince1970: 1000))
        let json = "{\"tokens\":{\"access_token\":\"\(token)\",\"account_id\":\"acct\"}}"
        XCTAssertEqual(CredentialParsing.codex(from: Data(json.utf8), now: now), .invalid(.expired))
        XCTAssertNil(CredentialParsing.jwtExpiry("opaque-token"))
    }

    func testPlanMapping() {
        XCTAssertEqual(CredentialParsing.claudePlan(subscriptionType: "max", rateLimitTier: "x_max_5x"), "Max 5x")
        XCTAssertEqual(CredentialParsing.claudePlan(subscriptionType: "pro", rateLimitTier: nil), "Pro")
        XCTAssertEqual(CredentialParsing.claudePlan(subscriptionType: "custom", rateLimitTier: nil), "Custom")
        XCTAssertNil(CredentialParsing.claudePlan(subscriptionType: " ", rateLimitTier: nil))
    }
}

final class PresentationTests: XCTestCase {
    func testPaceCaption() {
        let now = Date(timeIntervalSince1970: 1_000_000)
        // Half the week gone, 30% used: 20 points in reserve.
        let window = UsageWindow(type: .weekly, usedRatio: 0.30, resetTime: now.addingTimeInterval(3.5 * 86_400), duration: 7 * 86_400)
        XCTAssertEqual(PaceClassifier.caption(for: window, now: now), "+20% · 여유 있음")

        var early = window
        early.resetTime = now.addingTimeInterval(7 * 86_400 - 60)
        XCTAssertNil(PaceClassifier.caption(for: early, now: now))

        var exhausted = window
        exhausted.usedRatio = 1
        XCTAssertNil(PaceClassifier.caption(for: exhausted, now: now))
    }

    func testResetRowPhrasing() {
        let now = Date(timeIntervalSince1970: 1_000_000)
        XCTAssertEqual(ResetTimeFormatter.row(now.addingTimeInterval(2 * 3600 + 5 * 60), now: now), "2시간 5분 후 초기화")
        XCTAssertEqual(ResetTimeFormatter.row(now.addingTimeInterval(-1), now: now), "초기화됨")
        XCTAssertEqual(ResetTimeFormatter.row(nil, now: now), "")
    }

    func testGroupingPutsAccountWideFirstAndFiveHourBeforeWeekly() {
        let windows = [
            UsageWindow(type: .weekly, providerID: "fable", groupLabel: "Fable", usedRatio: 0.1),
            UsageWindow(type: .weekly, usedRatio: 0.2),
            UsageWindow(type: .fiveHour, usedRatio: 0.3),
        ]
        let groups = WindowGrouping.groups(windows)
        XCTAssertEqual(groups.map(\.label), [nil, "Fable"])
        XCTAssertEqual(groups[0].windows.map(\.type), [.fiveHour, .weekly])
    }

    func testGaugeRowsFillAcrossGroups() {
        let weekly = UsageWindow(type: .weekly, usedRatio: 0.05)
        let fable = UsageWindow(type: .weekly, providerID: "fable", groupLabel: "Fable", usedRatio: 0)
        let rows = GaugeLayout.rows(WindowGrouping.groups([weekly, fable]), columns: 2)
        XCTAssertEqual(rows.count, 1)
        XCTAssertEqual(rows[0].windows.count, 2)
        XCTAssertTrue(rows[0].hasGroupHeading)
        XCTAssertFalse(rows[0].showsDivider)

        let five = UsageWindow(type: .fiveHour, usedRatio: 0.1)
        let split = GaugeLayout.rows(WindowGrouping.groups([five, weekly, fable]), columns: 2)
        XCTAssertEqual(split.map(\.windows.count), [2, 1])
        XCTAssertEqual(split.map(\.showsDivider), [false, true])
    }

    func testDisplayBasis() {
        XCTAssertEqual(DisplayBasis.used.percent(for: 0.42), 42)
        XCTAssertEqual(DisplayBasis.remaining.percent(for: 0.42), 58)
        XCTAssertEqual(DisplayBasis.remaining.percent(for: 1.3), 0)
    }

    func testRemainingPercentIsTheComplementOfTheRoundedUsedPercent() {
        XCTAssertEqual(DisplayBasis.used.percent(for: 0.995), 100)
        XCTAssertEqual(DisplayBasis.remaining.percent(for: 0.995), 0, "never 100% used and 1% left")
        XCTAssertEqual(DisplayBasis.remaining.percent(for: 0.004), 100)
        XCTAssertEqual(DisplayBasis.remaining.percent(for: -0.2), 100)
        for thousandths in 0...1000 {
            let ratio = Double(thousandths) / 1000
            XCTAssertEqual(DisplayBasis.used.percent(for: ratio) + DisplayBasis.remaining.percent(for: ratio), 100)
        }
    }

    func testHeldResetCountUsesTheAccountBalanceElseTheValidGrantCounts() {
        let now = Date()
        let grants = [ResetCreditDeadline(expiresAt: now + 86_400 * 30, count: 1),
                      ResetCreditDeadline(expiresAt: now + 86_400 * 90, scope: "Fable", count: 1),
                      ResetCreditDeadline(expiresAt: now - 86_400, count: 5)]
        XCTAssertEqual(ResetCreditDeadline.availableCount(balance: nil, deadlines: grants, now: now), 2)
        XCTAssertEqual(ResetCreditDeadline.availableCount(balance: 3, deadlines: grants, now: now), 3)
        XCTAssertEqual(ResetCreditDeadline.availableCount(balance: 0, deadlines: grants, now: now), 0)
        XCTAssertEqual(ResetCreditDeadline.availableCount(balance: nil, deadlines: nil, now: now), 0)
    }

    func testAccountBalanceBecomesUnconfirmedWhenAnExpiryCrosses() {
        let now = Date()
        let deadlines = [ResetCreditDeadline(expiresAt: now - 60)]
        XCTAssertTrue(ResetCreditDeadline.isBalanceUnconfirmed(balance: 1, deadlines: deadlines, capturedAt: now - 120, now: now))
        XCTAssertFalse(ResetCreditDeadline.isBalanceUnconfirmed(balance: 1, deadlines: deadlines, capturedAt: now, now: now))
        XCTAssertFalse(ResetCreditDeadline.isBalanceUnconfirmed(balance: nil, deadlines: deadlines, capturedAt: now - 120, now: now))
    }
}
