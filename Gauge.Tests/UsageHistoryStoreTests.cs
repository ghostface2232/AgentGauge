using Gauge.Models;
using Gauge.Services;
using Microsoft.Data.Sqlite;

namespace Gauge.Tests;

/// <summary>
/// The append-only usage history: recording, duplicate suppression, lookback reads,
/// retention pruning, and corrupt-database self-healing.
/// </summary>
public sealed class UsageHistoryStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "GaugeHistoryTest_" + Guid.NewGuid().ToString("N"));
    private readonly MutableTime _time = new(new DateTimeOffset(2026, 8, 3, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public void ReadsBeforeWarmDoNotQueryOrCreateTheDatabase()
    {
        var queries = 0;
        using var store = new UsageHistoryStore(_dir, _time, onHydrationRead: () => queries++);
        var window = UsageWindowType.FiveHour.ToString();

        Assert.Empty(store.GetRecent("Codex", window, TimeSpan.FromHours(1)));
        Assert.Null(store.GetWeekdayProfile("Codex", window));
        Assert.Equal(0, queries);
        Assert.False(Directory.Exists(_dir));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedHydrationPublishesOnceAndKeepsRecording(bool warmFirst)
    {
        var queries = 0;
        var ready = 0;
        var window = UsageWindowType.FiveHour.ToString();
        var lookback = TimeSpan.FromHours(1);
        using var store = new UsageHistoryStore(_dir, _time, onHydrationRead: () =>
        {
            queries++;
            throw new OverflowException();
        });
        store.Ready += (_, _) => ready++;

        if (warmFirst)
        {
            store.Warm();
            Assert.Equal(1, ready);
            Assert.Empty(store.GetRecent("Codex", window, lookback));
            Assert.Null(store.GetWeekdayProfile("Codex", window));
        }
        else
        {
            store.Record(Snapshot("Codex", .2, _time.Now.AddMinutes(-10)));
            Assert.Equal(1, ready);
        }

        store.Record(Snapshot("Codex", .4, _time.Now));
        store.Warm();

        Assert.Equal(1, queries);
        Assert.Equal(1, ready);
        Assert.Equal(warmFirst ? new[] { .4 } : new[] { .2, .4 },
            store.GetRecent("Codex", window, lookback).Select(sample => sample.UsedRatio));
    }

    [Fact]
    public async Task ReadsReturnWhileWarmIsPausedAndConcurrentRecordIsAppliedOnce()
    {
        using (var seed = new UsageHistoryStore(_dir, _time))
        {
            seed.Record(Snapshot("Codex", .2, _time.Now.AddMinutes(-10)));
        }
        var hydrationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeHydration = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recordStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var store = new UsageHistoryStore(_dir, _time, TimeZoneInfo.Utc, onHydrationRead: () =>
        {
            hydrationStarted.SetResult();
            resumeHydration.Task.GetAwaiter().GetResult();
        });
        var ready = 0;
        store.Ready += (_, _) => Interlocked.Increment(ref ready);
        var window = UsageWindowType.FiveHour.ToString();
        var lookback = TimeSpan.FromHours(1);
        var warm = Task.Run(store.Warm);
        var record = Task.CompletedTask;
        try
        {
            await hydrationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            record = Task.Run(() =>
            {
                recordStarted.SetResult();
                store.Record(Snapshot("Codex", .4, _time.Now));
            });
            await recordStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var result = await Task.Run(() =>
                (store.GetRecent("Codex", window, lookback), store.GetWeekdayProfile("Codex", window)))
                .WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Empty(result.Item1);
            Assert.Null(result.Item2);
            Assert.Equal(0, Volatile.Read(ref ready));
        }
        finally
        {
            resumeHydration.SetResult();
            await Task.WhenAll(warm, record);
        }

        Assert.Equal(new[] { .2, .4 }, store.GetRecent("Codex", window, lookback).Select(s => s.UsedRatio));
        AssertWeights(Assert.IsType<UsageWeekdayProfile>(store.GetWeekdayProfile("Codex", window)), monday: .2);
        Assert.Equal(1, ready);
    }

    [Fact]
    public void WarmLoadsTheTailAndWeekdayProfilesInOneQuery()
    {
        using (var seed = new UsageHistoryStore(_dir, _time))
        {
            foreach (var age in new[] { 27, 9, 7, 1 })
            {
                var day = _time.Now.AddDays(-age);
                RecordBothWindows(day, .1, .2);
                RecordBothWindows(day.AddHours(1), .3, .6);
            }

            void RecordBothWindows(DateTimeOffset capturedAt, double fiveHour, double weekly)
            {
                var snapshot = Snapshot("Codex", fiveHour, capturedAt);
                seed.Record(snapshot with
                {
                    Windows =
                    [
                        snapshot.Windows[0],
                        new UsageWindow { Type = UsageWindowType.Weekly, Label = "Weekly", UsedRatio = weekly },
                    ],
                });
            }
        }

        var queries = 0;
        var ready = 0;
        using var store = new UsageHistoryStore(_dir, _time, TimeZoneInfo.Utc, onHydrationRead: () => queries++);
        store.Ready += (_, _) => ready++;
        store.Warm();
        store.Warm();

        Assert.Equal(1, queries);
        Assert.Equal(1, ready);
        var expectedTimes = new[] { _time.Now.AddDays(-7), _time.Now.AddDays(-1) }
            .SelectMany(day => new[] { day, day.AddHours(1) });
        CheckWindow(UsageWindowType.FiveHour, .1, .3, .2);
        CheckWindow(UsageWindowType.Weekly, .2, .6, .4);

        void CheckWindow(UsageWindowType type, double first, double second, double delta)
        {
            var tail = store.GetRecent("Codex", type.ToString(), TimeSpan.FromDays(28));
            Assert.Equal(expectedTimes, tail.Select(s => s.CapturedAt));
            Assert.Equal(new[] { first, second, first, second }, tail.Select(s => s.UsedRatio));
            var profile = Assert.IsType<UsageWeekdayProfile>(store.GetWeekdayProfile("Codex", type.ToString()));
            Assert.Equal(4, profile.DaysObserved);
            AssertWeights(profile, sunday: delta, monday: delta, tuesday: delta, saturday: delta);
        }
    }

    [Fact]
    public void RecordBeforeWarmPublishesOnceAndIncludesTheSampleOnce()
    {
        using (var seed = new UsageHistoryStore(_dir, _time))
        {
            seed.Record(Snapshot("Codex", .2, _time.Now.AddMinutes(-10)));
        }
        var queries = 0;
        var ready = 0;
        var window = UsageWindowType.FiveHour.ToString();
        var lookback = TimeSpan.FromHours(1);
        using var store = new UsageHistoryStore(_dir, _time, TimeZoneInfo.Utc, onHydrationRead: () => queries++);
        store.Ready += (_, _) =>
        {
            ready++;
            Assert.Equal(new[] { .2, .4 }, store.GetRecent("Codex", window, lookback).Select(s => s.UsedRatio));
        };

        // SQLite stores milliseconds, so a capture with finer precision must also deduplicate.
        store.Record(Snapshot("Codex", .4, _time.Now.AddTicks(1)));
        store.Warm();

        Assert.Equal(1, ready);
        Assert.Equal(1, queries);
        Assert.Equal(2, CountRows());
        Assert.Equal(new[] { .2, .4 }, store.GetRecent("Codex", window, lookback).Select(s => s.UsedRatio));
        var profile = Assert.IsType<UsageWeekdayProfile>(store.GetWeekdayProfile("Codex", window));
        Assert.Equal(1, profile.DaysObserved);
        AssertWeights(profile, monday: .2);
    }

    [Fact]
    public void DifferentLoginsInTheSameProfileKeepSeparateHistoryAfterReopening()
    {
        var alice = Snapshot("Codex#profile", .2, _time.Now) with { HistoryIdentity = "alice" };
        var bob = Snapshot("Codex#profile", .8, _time.Now) with { HistoryIdentity = "bob" };
        using (var store = new UsageHistoryStore(_dir, _time))
        {
            store.Record(alice);
            store.Record(bob);
        }
        using var reopened = new UsageHistoryStore(_dir, _time);
        reopened.Warm();
        var window = UsageWindowType.FiveHour.ToString();
        Assert.Equal(.2, Assert.Single(reopened.GetRecent(alice.HistoryKey, window, TimeSpan.FromHours(1))).UsedRatio);
        Assert.Equal(.8, Assert.Single(reopened.GetRecent(bob.HistoryKey, window, TimeSpan.FromHours(1))).UsedRatio);
    }

    [Fact]
    public void CopilotAdoptsLegacyAndMatchingTokenRowsOnlyOnce()
    {
        var legacy = Snapshot(ToolCatalog.GitHubCopilot.DisplayName, .1, _time.Now.AddMinutes(-10));
        var token = Snapshot(legacy.ToolName, .2, _time.Now.AddMinutes(-5)) with { HistoryIdentity = "old-token" };
        var current = Snapshot(legacy.ToolName, .3, _time.Now) with
        {
            HistoryIdentity = "first-login", LegacyCopilotTokenIdentity = "old-token",
        };
        var switched = current with { HistoryIdentity = "second-login", LegacyCopilotTokenIdentity = "other-token" };
        var window = UsageWindowType.FiveHour.ToString();
        var lookback = TimeSpan.FromHours(1);
        using (var store = new UsageHistoryStore(_dir, _time))
        {
            store.Record(legacy);
            store.Record(token);
            store.Warm();
            store.Record(current);
            Assert.Equal(new[] { .1, .2, .3 }, store.GetRecent(current.HistoryKey, window, lookback).Select(s => s.UsedRatio));
            store.Record(switched);
        }
        using var reopened = new UsageHistoryStore(_dir, _time);
        reopened.Warm();
        Assert.Equal(new[] { .1, .2, .3 }, reopened.GetRecent(current.HistoryKey, window, lookback).Select(s => s.UsedRatio));
        Assert.Equal(.3, Assert.Single(reopened.GetRecent(switched.HistoryKey, window, lookback)).UsedRatio);
        Assert.Empty(reopened.GetRecent(legacy.HistoryKey, window, lookback));
        Assert.Empty(reopened.GetRecent(token.HistoryKey, window, lookback));
    }

    [Fact]
    public void RecordThenGetRecentReturnsSamplesOldestFirst()
    {
        using var store = new UsageHistoryStore(_dir, _time);
        store.Record(Snapshot("Codex", 0.10, _time.Now.AddMinutes(-10)));
        store.Record(Snapshot("Codex", 0.20, _time.Now.AddMinutes(-5)));
        store.Record(Snapshot("Codex", 0.30, _time.Now));

        var samples = store.GetRecent("Codex", UsageWindowType.FiveHour.ToString(), TimeSpan.FromHours(1));

        Assert.Equal(new[] { 0.10, 0.20, 0.30 }, samples.Select(s => s.UsedRatio));
        Assert.True(samples[0].CapturedAt < samples[^1].CapturedAt);
    }

    [Fact]
    public void DuplicateCaptureTimeIsRecordedOnce()
    {
        using var store = new UsageHistoryStore(_dir, _time);
        var snapshot = Snapshot("Codex", 0.10, _time.Now);
        store.Record(snapshot);
        store.Record(snapshot);

        var samples = store.GetRecent("Codex", UsageWindowType.FiveHour.ToString(), TimeSpan.FromHours(1));
        Assert.Single(samples);
        Assert.Equal(1, CountRows());
    }

    [Fact]
    public void GetRecentFiltersByLookbackAndKey()
    {
        using var store = new UsageHistoryStore(_dir, _time);
        store.Record(Snapshot("Codex", 0.10, _time.Now.AddHours(-3)));
        store.Record(Snapshot("Codex", 0.20, _time.Now));
        store.Record(Snapshot("Claude", 0.90, _time.Now));

        var samples = store.GetRecent("Codex", UsageWindowType.FiveHour.ToString(), TimeSpan.FromHours(1));
        var ratio = Assert.Single(samples).UsedRatio;
        Assert.Equal(0.20, ratio, 3);
        Assert.Empty(store.GetRecent("Codex", "SomethingElse", TimeSpan.FromHours(1)));
    }

    [Fact]
    public void RecentSamplesSurviveReopen()
    {
        using (var store = new UsageHistoryStore(_dir, _time))
        {
            store.Record(Snapshot("Codex", 0.40, _time.Now.AddMinutes(-2)));
        }

        using var reopened = new UsageHistoryStore(_dir, _time);
        reopened.Warm();
        var samples = reopened.GetRecent("Codex", UsageWindowType.FiveHour.ToString(), TimeSpan.FromHours(1));
        var ratio = Assert.Single(samples).UsedRatio;
        Assert.Equal(0.40, ratio, 3);
    }

    [Fact]
    public void SamplesCarryTheReportedResetTime()
    {
        // Cycle-boundary detection reads this off the samples, so it has to survive both
        // the in-memory tail and the hydration a later session starts from.
        var captured = _time.Now.AddMinutes(-2);
        using (var store = new UsageHistoryStore(_dir, _time))
        {
            store.Record(Snapshot("Codex", 0.40, captured));
            Assert.Equal(captured.AddHours(2), Recent(store));
        }

        using var reopened = new UsageHistoryStore(_dir, _time);
        reopened.Warm();
        Assert.Equal(captured.AddHours(2), Recent(reopened));

        static DateTimeOffset? Recent(UsageHistoryStore store) => Assert.Single(
            store.GetRecent("Codex", UsageWindowType.FiveHour.ToString(), TimeSpan.FromHours(1))).ResetTime;
    }

    [Fact]
    public void SamplesOlderThanRetentionArePrunedOnLaterRecord()
    {
        using var store = new UsageHistoryStore(_dir, _time);
        var old = _time.Now;
        store.Record(Snapshot("Codex", 0.50, old));

        // 100 days later the next record triggers the daily prune, which drops the old row.
        _time.Now = old.AddDays(100);
        store.Record(Snapshot("Codex", 0.10, _time.Now));

        Assert.Equal(1, CountRows());
    }

    [Fact]
    public void CorruptDatabaseIsRecreatedAndRecordingContinues()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "usage-history.db"), "this is not a sqlite file");

        using (var store = new UsageHistoryStore(_dir, _time))
        {
            store.Record(Snapshot("Codex", 0.25, _time.Now));
        }

        // Reopen so this assertion is backed by the recreated SQLite file rather than
        // the first store's in-memory tail, which is populated even when disk writes fail.
        using var reopened = new UsageHistoryStore(_dir, _time);
        reopened.Warm();
        var samples = reopened.GetRecent("Codex", UsageWindowType.FiveHour.ToString(), TimeSpan.FromHours(1));
        var ratio = Assert.Single(samples).UsedRatio;
        Assert.Equal(0.25, ratio, 3);
        Assert.Equal(1, CountRows());
    }

    [Fact]
    public void NonCorruptionSqliteFailureDoesNotDeleteHistory()
    {
        using (var store = new UsageHistoryStore(_dir, _time))
        {
            store.Record(Snapshot("Codex", 0.10, _time.Now.AddMinutes(-5)));
        }

        using (var connection = OpenDatabase())
        {
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                CREATE TABLE sentinel (value TEXT NOT NULL);
                INSERT INTO sentinel VALUES ('keep');
                CREATE TRIGGER reject_sample BEFORE INSERT ON samples
                BEGIN
                    SELECT RAISE(ABORT, 'expected test constraint');
                END;
                """;
            command.ExecuteNonQuery();
        }

        using (var store = new UsageHistoryStore(_dir, _time))
        {
            store.Record(Snapshot("Codex", 0.20, _time.Now));
        }

        using var verify = OpenDatabase();
        using var countSentinel = verify.CreateCommand();
        countSentinel.CommandText = "SELECT COUNT(*) FROM sentinel WHERE value = 'keep'";
        Assert.Equal(1L, (long)countSentinel.ExecuteScalar()!);

        using var countSamples = verify.CreateCommand();
        countSamples.CommandText = "SELECT COUNT(*) FROM samples";
        Assert.Equal(1L, (long)countSamples.ExecuteScalar()!);
    }

    private long CountRows()
    {
        using var connection = OpenDatabase(SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM samples";
        return (long)command.ExecuteScalar()!;
    }

    private SqliteConnection OpenDatabase(SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_dir, "usage-history.db"),
            Mode = mode,
        }.ToString());
        connection.Open();
        return connection;
    }

    private static UsageSnapshot Snapshot(string tool, double ratio, DateTimeOffset capturedAt) => new()
    {
        ToolName = tool,
        CapturedAt = capturedAt,
        Windows = new[]
        {
            new UsageWindow
            {
                Type = UsageWindowType.FiveHour,
                Label = "5h",
                UsedRatio = ratio,
                ResetTime = capturedAt.AddHours(2),
            },
        },
    };

    // ── Weekday profile (automatic pace model) ──────────────────────────────────

    [Fact]
    public void WeekdayProfileCreditsIncreasesToTheLocalWeekdayAndIgnoresDecreases()
    {
        using var store = new UsageHistoryStore(_dir, _time, TimeZoneInfo.Utc);
        var monday = new DateTimeOffset(2026, 8, 3, 10, 0, 0, TimeSpan.Zero);
        RecordAt(store, monday, 0.10);
        RecordAt(store, monday.AddHours(2), 0.30);                  // +0.20 Monday
        RecordAt(store, monday.AddDays(1), 0.30);                   // Tuesday, no change
        RecordAt(store, monday.AddDays(1).AddHours(2), 0.40);       // +0.10 Tuesday
        RecordAt(store, monday.AddDays(2), 0.20);                   // Wednesday: a reset, not consumption
        RecordAt(store, monday.AddDays(2).AddHours(2), 0.50);       // +0.30 Wednesday

        var profile = store.GetWeekdayProfile("Codex", UsageWindowType.FiveHour.ToString());

        Assert.NotNull(profile);
        Assert.Equal(3, profile!.DaysObserved);
        AssertWeights(profile, monday: 0.20, tuesday: 0.10, wednesday: 0.30);
        Assert.False(profile.IsSufficient);
        Assert.Null(store.GetWeekdayProfile("Codex", "SomethingElse"));
        Assert.Null(store.GetWeekdayProfile("Claude", UsageWindowType.FiveHour.ToString()));
    }

    [Fact]
    public void WeekdayProfileDropsAnIncreaseAcrossALongGap()
    {
        // A day of readings missing (the machine asleep): the consumption happened on days
        // never observed, so it is not credited to the day the readings resumed.
        using var store = new UsageHistoryStore(_dir, _time, TimeZoneInfo.Utc);
        var thursday = new DateTimeOffset(2026, 8, 6, 8, 0, 0, TimeSpan.Zero);
        RecordAt(store, thursday, 0.50);
        RecordAt(store, thursday.AddHours(11), 0.55);   // +0.05 Thursday (inside the gap)
        RecordAt(store, thursday.AddHours(36), 0.90);   // Friday 20:00, 25h later: dropped

        var profile = store.GetWeekdayProfile("Codex", UsageWindowType.FiveHour.ToString())!;
        Assert.Equal(2, profile.DaysObserved);
        AssertWeights(profile, thursday: 0.05);
    }

    [Fact]
    public void WeekdayProfileSurvivesReopenWithoutDoubleCounting()
    {
        var monday = new DateTimeOffset(2026, 8, 3, 10, 0, 0, TimeSpan.Zero);
        using (var store = new UsageHistoryStore(_dir, _time, TimeZoneInfo.Utc))
        {
            RecordAt(store, monday, 0.10);
            RecordAt(store, monday.AddHours(1), 0.30);              // +0.20 Monday
            RecordAt(store, monday.AddDays(1), 0.35);               // Tuesday, 23h gap: dropped
            RecordAt(store, monday.AddDays(1).AddHours(1), 0.45);   // +0.10 Tuesday
        }

        using (var store = new UsageHistoryStore(_dir, _time, TimeZoneInfo.Utc))
        {
            // Hydrated from the database: the same shape as before the restart.
            store.Warm();
            var hydrated = store.GetWeekdayProfile("Codex", UsageWindowType.FiveHour.ToString())!;
            Assert.Equal(2, hydrated.DaysObserved);
            AssertWeights(hydrated, monday: 0.20, tuesday: 0.10);

            // A reading recorded after hydration adds exactly its own increase — the delta
            // to the tail's last sample — never re-folding what the database already gave.
            RecordAt(store, monday.AddDays(1).AddHours(2), 0.50);  // +0.05 Tuesday
            var updated = store.GetWeekdayProfile("Codex", UsageWindowType.FiveHour.ToString())!;
            Assert.Equal(2, updated.DaysObserved);
            AssertWeights(updated, monday: 0.20, tuesday: 0.15);
        }
    }

    [Fact]
    public void WeekdayProfileAveragesEachWeekdayOverTheTimesItWasSeen()
    {
        // The same 0.10 every day, but Monday observed twice and Tuesday once: a raw sum
        // would give Monday double weight and make an even spender look off pace.
        using var store = new UsageHistoryStore(_dir, _time, TimeZoneInfo.Utc);
        var monday = new DateTimeOffset(2026, 8, 3, 10, 0, 0, TimeSpan.Zero);
        foreach (var day in new[] { monday, monday.AddDays(1), monday.AddDays(7) })
        {
            RecordAt(store, day, 0.10);
            RecordAt(store, day.AddHours(1), 0.20);
        }

        var profile = store.GetWeekdayProfile("Codex", UsageWindowType.FiveHour.ToString())!;
        Assert.Equal(3, profile.DaysObserved);
        AssertWeights(profile, monday: 0.10, tuesday: 0.10);
    }

    [Fact]
    public void WeekdayProfileCreditsUseAfterAResetButNotAJitteredRecompute()
    {
        using var store = new UsageHistoryStore(_dir, _time, TimeZoneInfo.Utc);
        var monday = new DateTimeOffset(2026, 8, 3, 10, 0, 0, TimeSpan.Zero);
        var firstReset = monday.AddHours(1);
        RecordAt(store, monday, 0.80, firstReset);
        // Same window, reset time jittered by seconds, percent recomputed down: not a reset.
        RecordAt(store, monday.AddMinutes(30), 0.75, firstReset.AddSeconds(20));
        // Past the reset: the window rolled over, and the 0.05 shown was used since it.
        RecordAt(store, monday.AddHours(2), 0.05, firstReset.AddHours(5));

        var profile = store.GetWeekdayProfile("Codex", UsageWindowType.FiveHour.ToString())!;
        AssertWeights(profile, monday: 0.05);
    }

    [Theory]
    [InlineData(1, 0.15)]
    [InlineData(2, 0.25)]
    public void WeekdayProfileSkipsOnlyTheManualResetIntervalAcrossReopen(int balanceAfterDrop, double expected)
    {
        var start = _time.Now;
        var reset = start.AddHours(2);
        var window = UsageWindowType.FiveHour.ToString();
        using (var store = new UsageHistoryStore(_dir, _time, TimeZoneInfo.Utc))
        {
            RecordAt(store, start, .70, reset, credits: 2);
            RecordAt(store, start.AddMinutes(15), .80, reset, credits: 2);
            RecordAt(store, start.AddMinutes(30), .10, reset.AddHours(1), credits: balanceAfterDrop);
            RecordAt(store, start.AddMinutes(45), .15, reset.AddHours(1), credits: balanceAfterDrop);
            AssertWeights(store.GetWeekdayProfile("Codex", window)!, monday: expected);
        }

        using var reopened = new UsageHistoryStore(_dir, _time, TimeZoneInfo.Utc);
        reopened.Warm();
        Assert.Equal(new int?[] { 2, 2, balanceAfterDrop, balanceAfterDrop },
            reopened.GetRecent("Codex", window, TimeSpan.FromHours(1)).Select(s => s.ResetCredits));
        AssertWeights(reopened.GetWeekdayProfile("Codex", window)!, monday: expected);
    }

    [Fact]
    public void WeekdayProfilePairsTheFirstReadingAfterRestartWithTheLastStoredOne()
    {
        // Closed for eight hours — past the six-hour memory tail but inside the twelve-hour
        // gap — the first reading after reopening still credits its increase, exactly as
        // the next launch's fold of the same rows would.
        var monday = new DateTimeOffset(2026, 8, 3, 8, 0, 0, TimeSpan.Zero);
        using (var store = new UsageHistoryStore(_dir, _time, TimeZoneInfo.Utc))
        {
            RecordAt(store, monday, 0.10);
        }

        using (var store = new UsageHistoryStore(_dir, _time, TimeZoneInfo.Utc))
        {
            RecordAt(store, monday.AddHours(8), 0.30);
            var profile = store.GetWeekdayProfile("Codex", UsageWindowType.FiveHour.ToString())!;
            AssertWeights(profile, monday: 0.20);
        }
    }

    [Fact]
    public void WeekdayProfileCountsDaysInTheGivenZone()
    {
        // 23:30 UTC on Monday is Tuesday 08:30 in Seoul, so the increase lands on Tuesday
        // there and on Monday in UTC.
        var seoul = TimeZoneInfo.CreateCustomTimeZone("KST", TimeSpan.FromHours(9), "KST", "KST");
        var lateMondayUtc = new DateTimeOffset(2026, 8, 3, 23, 0, 0, TimeSpan.Zero);
        using var store = new UsageHistoryStore(_dir, _time, seoul);
        RecordAt(store, lateMondayUtc, 0.10);
        RecordAt(store, lateMondayUtc.AddMinutes(30), 0.20);

        var profile = store.GetWeekdayProfile("Codex", UsageWindowType.FiveHour.ToString())!;
        AssertWeights(profile, tuesday: 0.10);
        Assert.Equal(1, profile.DaysObserved);
    }

    private void RecordAt(UsageHistoryStore store, DateTimeOffset capturedAt, double ratio,
        DateTimeOffset? resetTime = null, int? credits = null)
    {
        _time.Now = capturedAt;
        var snapshot = Snapshot("Codex", ratio, capturedAt) with { ResetCredits = credits };
        if (resetTime is { } reset)
        {
            snapshot = snapshot with { Windows = [snapshot.Windows[0] with { ResetTime = reset }] };
        }
        store.Record(snapshot);
    }

    private static void AssertWeights(UsageWeekdayProfile profile,
        double sunday = 0, double monday = 0, double tuesday = 0, double wednesday = 0,
        double thursday = 0, double friday = 0, double saturday = 0)
    {
        var expected = new[] { sunday, monday, tuesday, wednesday, thursday, friday, saturday };
        Assert.Equal(7, profile.Weights.Count);
        for (var day = 0; day < 7; day++)
        {
            Assert.Equal(expected[day], profile.Weights[day], 6);
        }
    }

    private sealed class MutableTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch { /* best effort */ }
    }
}
