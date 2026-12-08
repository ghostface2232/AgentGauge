using Gauge.Models;
using Microsoft.Data.Sqlite;

namespace Gauge.Services;

/// <summary>Receives live snapshots for historical recording.</summary>
public interface IUsageHistoryRecorder
{
    /// <summary>Records every window of a genuinely live snapshot on a worker thread.</summary>
    void Record(UsageSnapshot snapshot);
}

/// <summary>Serves recent recorded samples for trend/ETA computation.</summary>
public interface IUsageHistorySource
{
    /// <summary>
    /// Samples for one window over the trailing <paramref name="lookback"/>, oldest first.
    /// Empty before history is ready or when nothing was recorded.
    /// </summary>
    IReadOnlyList<UsageSample> GetRecent(string toolName, string windowKey, TimeSpan lookback);

    /// <summary>
    /// How one window's consumption has fallen across the local weekdays over the recent
    /// weeks (see <see cref="UsageWeekdayProfile"/>), for the automatic pace model. Null
    /// before history is ready or when nothing was recorded for the window.
    /// </summary>
    UsageWeekdayProfile? GetWeekdayProfile(string toolName, string windowKey) => null;
}

/// <summary>
/// Append-only history of live usage readings, stored as
/// <c>%APPDATA%\Gauge\usage-history.db</c> (SQLite, WAL).
///
/// WHY: every card value today is an instantaneous reading; burn-rate, ETA-to-exhaustion,
/// and any future trend display need the readings over time. This store is purely additive
/// analytics — <see cref="UsageCacheStore"/> remains the single source of truth for the
/// "current" state and rehydration, and a missing or corrupt history DB must never affect
/// startup or refreshes (it is deleted and recreated instead).
///
/// Only values Gauge itself computed are stored; no tokens or credentials ever touch this
/// file. The caller (coordinator) is responsible for recording only genuinely live
/// snapshots — ones whose <see cref="UsageSnapshot.CapturedAt"/> advanced — so a provider
/// re-serving its cached snapshot during a cooldown never produces duplicate rows; the
/// UNIQUE index is a second line of defense.
/// </summary>
public sealed class UsageHistoryStore : IUsageHistoryRecorder, IUsageHistorySource, IDisposable
{
    private const string FileName = "usage-history.db";
    private const int SqliteCorrupt = 11;
    private const int SqliteNotADatabase = 26;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(90);
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(24);

    // A full weekly cycle is needed for daily bar segments. Samples are mirrored in
    // memory and GetRecent never touches the database (it can be called on
    // the UI thread while a refresh is writing on the coordinator thread).
    private static readonly TimeSpan MemoryTailSpan = TimeSpan.FromDays(8);

    // The automatic pace model's weekday profile is folded from this much history at
    // hydration and then kept current from each recorded reading, so — like the tail — it
    // is served from memory. Four weeks sees every weekday four times; the profile's own
    // two-week sufficiency gate decides when it may shape a curve.
    private static readonly TimeSpan ProfileSpan = TimeSpan.FromDays(28);

    // A utilization increase is credited to a weekday only when the previous reading is
    // this recent. Across a longer gap (a laptop asleep over a weekend) the consumption
    // belongs to days that were never observed, and crediting it to the day the machine
    // woke would teach the profile a shape the user never had.
    private static readonly TimeSpan MaximumProfileGap = TimeSpan.FromHours(12);

    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly TimeZoneInfo _zone;
    private readonly Action? _onHydrationRead;
    private readonly object _databaseGate = new();
    // Readers share this lock only with in-memory publication and updates.
    private readonly object _gate = new();
    private readonly HashSet<string> _adoptedCopilotKeys = new();

    private SqliteConnection? _connection;
    private History? _history;
    private DateTimeOffset _lastPrunedAt;
    private bool _disposed;

    /// <summary>Raised once, on the worker that first publishes the history.</summary>
    public event EventHandler? Ready;

    /// <param name="zone">
    /// Zone whose calendar days the weekday profile counts; the machine's local zone by
    /// default, injectable so tests do not depend on where they run.
    /// </param>
    /// <param name="onHydrationRead">Test hook called when a hydration query opens its reader.</param>
    public UsageHistoryStore(string? directory = null, TimeProvider? time = null, TimeZoneInfo? zone = null,
        Action? onHydrationRead = null)
    {
        _path = Path.Combine(directory ?? AppSettingsFile.DefaultDirectory, FileName);
        _time = time ?? TimeProvider.System;
        _zone = zone ?? TimeZoneInfo.Local;
        _onHydrationRead = onHydrationRead;
    }

    public void Record(UsageSnapshot snapshot)
    {
        if (snapshot.Windows.Count == 0)
        {
            return;
        }

        bool becameReady;
        lock (_databaseGate)
        {
            if (_disposed)
            {
                return;
            }
            var adoptedKeys = AdoptCopilotHistory(snapshot);
            // A live reading can arrive before the startup worker. Hydrate under the
            // same database lock as the insert, so only one of them folds the saved rows.
            becameReady = _history is null;
            var adopted = !becameReady && adoptedKeys is not null ? LoadHistory(snapshot.HistoryKey) : null;
            WithConnection(connection =>
            {
                using var transaction = connection.BeginTransaction();
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    """
                    INSERT OR IGNORE INTO samples
                        (tool, window_key, group_label, captured_at, used_ratio,
                         reset_time, used_tokens, limit_tokens, reset_credits, reset_credit_expiry)
                    VALUES ($tool, $key, $group, $captured, $ratio, $reset, $used, $limit, $credits, $expiry)
                    """;
                var tool = command.Parameters.Add("$tool", SqliteType.Text);
                var key = command.Parameters.Add("$key", SqliteType.Text);
                var group = command.Parameters.Add("$group", SqliteType.Text);
                var captured = command.Parameters.Add("$captured", SqliteType.Integer);
                var ratio = command.Parameters.Add("$ratio", SqliteType.Real);
                var reset = command.Parameters.Add("$reset", SqliteType.Integer);
                var used = command.Parameters.Add("$used", SqliteType.Integer);
                var limit = command.Parameters.Add("$limit", SqliteType.Integer);
                var credits = command.Parameters.Add("$credits", SqliteType.Integer);
                var expiry = command.Parameters.Add("$expiry", SqliteType.Integer);

                foreach (var window in snapshot.Windows)
                {
                    tool.Value = snapshot.HistoryKey;
                    key.Value = window.Key;
                    group.Value = (object?)window.GroupLabel ?? DBNull.Value;
                    captured.Value = snapshot.CapturedAt.ToUnixTimeMilliseconds();
                    ratio.Value = window.UsedRatio;
                    reset.Value = (object?)window.ResetTime?.ToUnixTimeMilliseconds() ?? DBNull.Value;
                    used.Value = (object?)window.UsedTokens ?? DBNull.Value;
                    limit.Value = (object?)window.LimitTokens ?? DBNull.Value;
                    credits.Value = (object?)CreditsFor(snapshot, window) ?? DBNull.Value;
                    expiry.Value = (object?)CreditExpiryFor(snapshot, window)?.ToUnixTimeMilliseconds() ?? DBNull.Value;
                    command.ExecuteNonQuery();
                }
                transaction.Commit();
            });

            var loaded = becameReady ? LoadHistory() : null;
            lock (_gate)
            {
                if (loaded is not null)
                {
                    _history = loaded;
                }
                else if (adopted is not null)
                {
                    _history!.ReplaceTools(adoptedKeys!, adopted);
                }
                AppendToTail(_history!, snapshot);
            }
            PruneIfDue();
        }
        if (becameReady) Ready?.Invoke(this, EventArgs.Empty);
    }

    private string?[]? AdoptCopilotHistory(UsageSnapshot snapshot)
    {
        if (snapshot.LegacyCopilotTokenIdentity is not { } tokenIdentity
            || snapshot.HistoryIdentity is not { } loginIdentity || loginIdentity == tokenIdentity) return null;
        var tokenKey = $"{snapshot.ToolName}#{tokenIdentity}";
        if (_adoptedCopilotKeys.Contains(tokenKey)) return null;
        // The released app used the bare tool key for the default account only.
        var legacyKey = snapshot.ToolName == ToolCatalog.GitHubCopilot.DisplayName ? snapshot.ToolName : null;
        var changed = false;
        WithConnection(connection =>
        {
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE OR IGNORE samples SET tool = $target WHERE tool IN ($token, $legacy)";
            command.Parameters.AddWithValue("$target", snapshot.HistoryKey);
            command.Parameters.AddWithValue("$token", tokenKey);
            command.Parameters.AddWithValue("$legacy", (object?)legacyKey ?? DBNull.Value);
            var moved = command.ExecuteNonQuery();
            command.CommandText = "DELETE FROM samples WHERE tool IN ($token, $legacy)";
            var duplicates = command.ExecuteNonQuery();
            transaction.Commit();
            _adoptedCopilotKeys.Add(tokenKey);
            changed = moved > 0 || duplicates > 0;
        });
        return changed ? [snapshot.HistoryKey, tokenKey, legacyKey] : null;
    }

    /// <summary>
    /// Hydrates the memory tail and folds the weekday profiles now. Called once off the UI
    /// thread at startup, so the 28-day fold is not paid by whichever card happens to read
    /// history first on the UI thread. A recording that arrives first can warm the store.
    /// </summary>
    public void Warm()
    {
        lock (_databaseGate)
        {
            if (_disposed || _history is not null) return;
            var loaded = LoadHistory();
            lock (_gate)
            {
                _history = loaded;
            }
        }
        Ready?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<UsageSample> GetRecent(string toolName, string windowKey, TimeSpan lookback)
    {
        var cutoff = _time.GetUtcNow() - lookback;
        lock (_gate)
        {
            if (_disposed || _history is null || !_history.Tail.TryGetValue((toolName, windowKey), out var samples))
            {
                return Array.Empty<UsageSample>();
            }
            return samples.Where(s => s.CapturedAt >= cutoff).ToList();
        }
    }

    public UsageWeekdayProfile? GetWeekdayProfile(string toolName, string windowKey)
    {
        lock (_gate)
        {
            if (_disposed || _history is null)
            {
                return null;
            }
            return _history.Profiles.TryGetValue((toolName, windowKey), out var profile) ? profile.ToProfile() : null;
        }
    }

    /// <summary>
    /// Loads the trailing span from disk once, so later reads are memory-only. The weekday
    /// profiles are folded from the wider <see cref="ProfileSpan"/> in the same pass.
    /// </summary>
    private History LoadHistory(string? tool = null)
    {
        try
        {
            return ReadHistory(tool);
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Write("history", $"Usage history hydration failed: {ex.GetType().Name}");
            return new History();
        }
    }

    private History ReadHistory(string? tool)
    {
        var now = _time.GetUtcNow();
        var since = (now - MemoryTailSpan).ToUnixTimeMilliseconds();
        var profileSince = (now - ProfileSpan).ToUnixTimeMilliseconds();
        History? loaded = null;
        WithConnection(connection =>
        {
            var history = new History();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                SELECT tool, window_key, captured_at, used_ratio, reset_time, reset_credits, reset_credit_expiry FROM samples
                WHERE captured_at >= $since AND ($tool IS NULL OR tool = $tool) ORDER BY tool, window_key, captured_at
                """;
            command.Parameters.AddWithValue("$since", profileSince);
            command.Parameters.AddWithValue("$tool", (object?)tool ?? DBNull.Value);
            using var reader = command.ExecuteReader();
            _onHydrationRead?.Invoke();
            while (reader.Read())
            {
                var key = (reader.GetString(0), reader.GetString(1));
                var sample = ReadSample(reader);
                history.Accumulator(key).Add(sample, _zone);
                if (reader.GetInt64(2) >= since)
                {
                    if (!history.Tail.TryGetValue(key, out var list))
                    {
                        history.Tail[key] = list = new List<UsageSample>();
                    }
                    list.Add(sample);
                }
            }
            loaded = history;
        });
        return loaded ?? new History();
    }

    private static UsageSample ReadSample(SqliteDataReader reader) => new(
        DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)),
        reader.GetDouble(3),
        reader.IsDBNull(4) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)),
        reader.IsDBNull(5) ? null : reader.GetInt32(5),
        reader.IsDBNull(6) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6)));

    private void AppendToTail(History history, UsageSnapshot snapshot)
    {
        var cutoff = _time.GetUtcNow() - MemoryTailSpan;
        foreach (var window in snapshot.Windows)
        {
            var key = (snapshot.HistoryKey, window.Key);
            if (!history.Tail.TryGetValue(key, out var list))
            {
                history.Tail[key] = list = new List<UsageSample>();
            }
            // Mirror the DB's UNIQUE(tool, window_key, captured_at) so a re-recorded
            // snapshot never duplicates the in-memory tail either.
            if (list.Count > 0 && list[^1].CapturedAt.ToUnixTimeMilliseconds() >= snapshot.CapturedAt.ToUnixTimeMilliseconds())
            {
                continue;
            }
            var sample = new UsageSample(snapshot.CapturedAt, window.UsedRatio, window.ResetTime,
                CreditsFor(snapshot, window), CreditExpiryFor(snapshot, window));
            history.Accumulator(key).Add(sample, _zone);
            list.Add(sample);
            list.RemoveAll(s => s.CapturedAt < cutoff);
        }
    }

    private static int? CreditsFor(UsageSnapshot snapshot, UsageWindow window)
        => window.ResetCredits ?? (window.GroupLabel is null ? snapshot.ResetCredits : null);

    private static DateTimeOffset? CreditExpiryFor(UsageSnapshot snapshot, UsageWindow window)
        => snapshot.ResetCreditDeadlines?.Where(deadline => deadline.ExpiresAt > snapshot.CapturedAt
                && (deadline.Scope is null || deadline.Scope == window.GroupLabel))
            .MinBy(deadline => deadline.ExpiresAt)?.ExpiresAt;

    private sealed class History
    {
        public Dictionary<(string Tool, string Key), List<UsageSample>> Tail { get; } = new();
        public Dictionary<(string Tool, string Key), WeekdayAccumulator> Profiles { get; } = new();

        public WeekdayAccumulator Accumulator((string Tool, string Key) key)
        {
            if (!Profiles.TryGetValue(key, out var accumulator))
            {
                Profiles[key] = accumulator = new WeekdayAccumulator();
            }
            return accumulator;
        }

        public void ReplaceTools(string?[] tools, History loaded)
        {
            foreach (var key in Tail.Keys.Where(key => tools.Contains(key.Tool)).ToList()) Tail.Remove(key);
            foreach (var key in Profiles.Keys.Where(key => tools.Contains(key.Tool)).ToList()) Profiles.Remove(key);
            foreach (var (key, samples) in loaded.Tail) Tail[key] = samples;
            foreach (var (key, profile) in loaded.Profiles) Profiles[key] = profile;
        }
    }

    /// <summary>
    /// One window's running weekday profile: the utilization increases per local weekday
    /// and the distinct local dates seen. A decrease is not consumption (a provider
    /// recomputing its headline percent) — except across a reset, where the new reading is
    /// what was used since it. An increase across more than <see cref="MaximumProfileGap"/>
    /// is dropped rather than credited to the day the readings resumed.
    ///
    /// The accumulator keeps its own previous reading, so the hydration fold and the live
    /// path compare against the same one: after a restart the first live reading is paired
    /// with the database's last row, not with whatever the six-hour tail happened to hold.
    /// </summary>
    private sealed class WeekdayAccumulator
    {
        // A reset moves the window's reset time forward by (roughly) its length; providers
        // also jitter it by seconds between polls, which must not read as a reset.
        private static readonly TimeSpan MinimumResetAdvance = TimeSpan.FromHours(1);

        private readonly double[] _weights = new double[7];
        private readonly HashSet<DateOnly> _days = new();
        private UsageSample? _last;

        public void Add(UsageSample current, TimeZoneInfo zone)
        {
            // Readings arrive in capture order; a re-recorded or older one changes nothing.
            if (_last is { } seen && current.CapturedAt <= seen.CapturedAt) return;
            var previous = _last;
            _last = current;

            var local = TimeZoneInfo.ConvertTime(current.CapturedAt, zone);
            _days.Add(DateOnly.FromDateTime(local.Date));
            if (previous is not { } last) return;
            if (current.CapturedAt - last.CapturedAt > MaximumProfileGap
                || current.IsManualResetAfter(last)) return;
            var delta = current.UsedRatio - last.UsedRatio;
            if (delta < 0
                && current.ResetTime is { } reset && last.ResetTime is { } lastReset
                && reset - lastReset >= MinimumResetAdvance)
            {
                // The window rolled over between the readings: everything now shown was
                // used after the reset (a lower bound — use before it is not observable).
                delta = current.UsedRatio;
            }
            if (delta <= 0 || !double.IsFinite(delta)) return;
            _weights[(int)local.DayOfWeek] += delta;
        }

        // The mean per observed occurrence of each weekday, not the raw sum: past the two-week
        // gate the weekdays are rarely seen equally often (day 17 has three Mondays but two
        // Thursdays), and a sum would weight the more-seen days up — an even spender would
        // read as off pace. A weekday never observed stays 0, as before.
        public UsageWeekdayProfile ToProfile()
        {
            var occurrences = new int[7];
            foreach (var day in _days) occurrences[(int)day.DayOfWeek]++;
            var weights = new double[7];
            for (var d = 0; d < 7; d++)
            {
                weights[d] = occurrences[d] > 0 ? _weights[d] / occurrences[d] : 0;
            }
            return new(weights, _days.Count);
        }
    }

    private void PruneIfDue()
    {
        var now = _time.GetUtcNow();
        if (_lastPrunedAt != default && now - _lastPrunedAt < PruneInterval)
        {
            return;
        }
        _lastPrunedAt = now;
        var cutoff = (now - Retention).ToUnixTimeMilliseconds();
        WithConnection(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM samples WHERE captured_at < $cutoff";
            command.Parameters.AddWithValue("$cutoff", cutoff);
            command.ExecuteNonQuery();
        });
    }

    /// <summary>
    /// Runs one operation against the open connection. A corrupt database is deleted and
    /// recreated once (history is expendable analytics); any further failure is swallowed
    /// so recording can never break a refresh cycle.
    /// </summary>
    private void WithConnection(Action<SqliteConnection> action)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                action(EnsureConnection());
                return;
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // Neutral wording on purpose: this runs for every caller — recording,
                // hydrating and pruning — so naming one of them would misdirect triage.
                DiagnosticsLog.Write("history", $"Usage history access failed: {ex.GetType().Name}");
                CloseConnection();
                if (attempt == 0 && ex is SqliteException sqliteError && IsCorruption(sqliteError))
                {
                    TryDeleteDatabase();
                    continue;
                }
                return;
            }
        }
    }

    private SqliteConnection EnsureConnection()
    {
        if (_connection is not null)
        {
            return _connection;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Mode = SqliteOpenMode.ReadWriteCreate,
        }.ToString());
        try
        {
            connection.Open();
            using (var command = connection.CreateCommand())
            {
                command.CommandText =
                    """
                    PRAGMA journal_mode=WAL;
                    CREATE TABLE IF NOT EXISTS samples (
                        tool         TEXT    NOT NULL,
                        window_key   TEXT    NOT NULL,
                        group_label  TEXT    NULL,
                        captured_at  INTEGER NOT NULL,
                        used_ratio   REAL    NOT NULL,
                        reset_time   INTEGER NULL,
                        used_tokens  INTEGER NULL,
                        limit_tokens INTEGER NULL,
                        reset_credits INTEGER NULL,
                        reset_credit_expiry INTEGER NULL
                    );
                    CREATE UNIQUE INDEX IF NOT EXISTS ix_samples_identity
                        ON samples (tool, window_key, captured_at);
                    """;
                command.ExecuteNonQuery();
            }
            foreach (var column in new[] { "reset_credits", "reset_credit_expiry" })
            {
                using var schema = connection.CreateCommand();
                schema.CommandText = "SELECT 1 FROM pragma_table_info('samples') WHERE name = $column";
                schema.Parameters.AddWithValue("$column", column);
                if (schema.ExecuteScalar() is null)
                {
                    schema.CommandText = $"ALTER TABLE samples ADD COLUMN {column} INTEGER NULL";
                    schema.ExecuteNonQuery();
                }
            }
            // Rows are keyed by display name, so a renamed tool carries its history across
            // the rename. OR IGNORE keeps a row already present under the new name; the
            // leftover old-name rows (if any collided) are then dropped.
            foreach (var (oldName, newName) in ToolCatalog.RenamedDisplayNames)
            {
                using var migrate = connection.CreateCommand();
                migrate.CommandText =
                    """
                    UPDATE OR IGNORE samples SET tool = $new WHERE tool = $old;
                    DELETE FROM samples WHERE tool = $old;
                    """;
                migrate.Parameters.AddWithValue("$new", newName);
                migrate.Parameters.AddWithValue("$old", oldName);
                migrate.ExecuteNonQuery();
            }
            _connection = connection;
            return connection;
        }
        catch
        {
            // Ownership transfers to _connection only after initialization succeeds.
            // Until then this local handle must be closed before corrupt-file recovery
            // can delete the database on Windows.
            connection.Dispose();
            throw;
        }
    }

    private static bool IsCorruption(SqliteException error)
        => error.SqliteErrorCode is SqliteCorrupt or SqliteNotADatabase;

    private void CloseConnection()
    {
        try
        {
            _connection?.Dispose();
        }
        catch
        {
            // ignore
        }
        _connection = null;
    }

    private void TryDeleteDatabase()
    {
        // SQLite must not hold the file while it is deleted; pooled handles keep it open.
        SqliteConnection.ClearAllPools();
        foreach (var path in new[] { _path, _path + "-wal", _path + "-shm" })
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DiagnosticsLog.Write("history", $"Usage history reset failed: {ex.GetType().Name}");
            }
        }
    }

    public void Dispose()
    {
        lock (_databaseGate)
        {
            if (_disposed)
            {
                return;
            }
            lock (_gate)
            {
                _disposed = true;
            }
            CloseConnection();
        }
    }
}
