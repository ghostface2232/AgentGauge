using System.Diagnostics;
using Gauge.Models;

namespace Gauge.Services;

/// <summary>
/// Reads the GitHub OAuth token from the gh CLI by running <c>gh auth token</c>. gh owns the
/// token's storage (keyring or hosts.yml) and its refresh, so reading it this way works
/// wherever gh is signed in and can never disturb gh's own login. The token is a secret: it is
/// returned in memory only and never logged. Portable — gh is found via PATH, not a fixed path.
///
/// gh must not be killed after a short wait. Expiring tokens (the default for a new sign-in since
/// gh 2.108) are rotated by this very command: the server retires the old refresh token as soon as
/// it answers, so a gh that dies before storing the new one signs the user out of gh. A slow read
/// therefore stops waiting and leaves gh running (https://github.com/cli/cli/pull/15335).
/// </summary>
public interface IGitHubCliTokenReader
{
    /// <summary>
    /// Returns the gh OAuth token for github.com, or null when gh is not installed or is signed
    /// out. Throws <see cref="GitHubCliReadException"/> when gh could not be asked at all, which
    /// says nothing about the login.
    /// </summary>
    Task<string?> ReadTokenAsync(CancellationToken cancellationToken);
}

/// <summary>gh is present but did not answer: it could not start, or it timed out.</summary>
public sealed class GitHubCliReadException(string message) : Exception(message);

public sealed class GitHubCliTokenReader : IGitHubCliTokenReader
{
    private static readonly TimeSpan DefaultPatience = TimeSpan.FromSeconds(10);

    // gh may wait 60 seconds for its refresh lock and then 2 minutes for the exchange, so a gh
    // still running after this is stuck rather than refreshing.
    private static readonly TimeSpan HardLimit = TimeSpan.FromMinutes(5);

    private readonly ICliLocator _locator;
    private readonly string? _user;
    private readonly TimeSpan _patience;
    private readonly object _sync = new();
    private Task<string?>? _running;

    public GitHubCliTokenReader(ICliLocator? locator = null, string? user = null)
        : this(locator, user, DefaultPatience)
    {
    }

    internal GitHubCliTokenReader(ICliLocator? locator, string? user, TimeSpan patience)
    {
        if (user is not null && !ToolAccount.IsValidLabel(ToolKind.GitHubCopilot, user))
            throw new ArgumentException("Expected a GitHub username.", nameof(user));
        _locator = locator ?? new CliLocator();
        _user = user;
        _patience = patience;
    }

    public async Task<string?> ReadTokenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<string?> run;
        lock (_sync)
        {
            // A gh an earlier read gave up on is joined, so slow reads never pile up processes.
            if (_running is not { IsCompleted: false })
            {
                if (_locator.Find("gh") is not { } executable)
                {
                    return null;
                }
                _running = RunAsync(executable);
                // Nobody may be waiting by the time it fails.
                _ = _running.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            run = _running;
        }

        try
        {
            return await run.WaitAsync(_patience, cancellationToken);
        }
        catch (TimeoutException)
        {
            DiagnosticsLog.Write("auth", "gh auth token timed out");
            throw new GitHubCliReadException("gh timed out.");
        }
    }

    private async Task<string?> RunAsync(string executable)
    {
        var startInfo = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = CliProcessRunner.NeutralWorkingDirectory,
        };

        // Pin github.com and, for an additional account, select a stored user without
        // switching gh's active account. A .cmd/.bat shim
        // can't be started directly once UseShellExecute is false, so route those through
        // cmd.exe (the /s + outer-quote form keeps a quoted path with spaces intact).
        var args = "auth token --hostname github.com";
        if (_user is not null)
        {
            args += $" --user {_user}";
            startInfo.Environment.Remove("GH_TOKEN");
            startInfo.Environment.Remove("GITHUB_TOKEN");
        }
        var extension = Path.GetExtension(executable);
        if (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.FileName = CliProcessRunner.CommandInterpreter;
            startInfo.Arguments = $"/d /s /c \"\"{executable}\" {args}\"";
        }
        else
        {
            startInfo.FileName = executable;
            startInfo.Arguments = args;
        }

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                throw new GitHubCliReadException("gh did not start.");
            }

            using var limit = new CancellationTokenSource(HardLimit);
            // Read stdout (the token) and drain stderr so a full pipe can't deadlock WaitForExit.
            var stdoutTask = process.StandardOutput.ReadToEndAsync(limit.Token);
            var drainErr = process.StandardError.ReadToEndAsync(limit.Token);
            try
            {
                await process.WaitForExitAsync(limit.Token);
                var token = (await stdoutTask).Trim();
                try { await drainErr; } catch { /* stderr discarded */ }
                // Only a clean exit yields a usable token; a non-zero exit means gh is signed out.
                return process.ExitCode == 0 && token.Length > 0 ? token : null;
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                DiagnosticsLog.Write("auth", "gh auth token was stuck and was ended");
                throw new GitHubCliReadException("gh timed out.");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            // Never include the token or gh output in diagnostics; the type name is enough.
            DiagnosticsLog.Write("auth", $"gh auth token failed: {ex.GetType().Name}");
            throw new GitHubCliReadException("gh failed to run.");
        }
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch { }
    }
}
