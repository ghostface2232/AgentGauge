using Gauge.Services;

namespace Gauge.Tests;

/// <summary>
/// gh rotates an expiring token inside <c>gh auth token</c>, so a read that gives up must leave
/// the process running. These run a real child process standing in for gh.
/// </summary>
public sealed class GitHubCliTokenReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gauge-test-" + Guid.NewGuid().ToString("N"));

    public GitHubCliTokenReaderTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task ASlowGhIsNotAnAnswerAndIsLeftToFinish()
    {
        var reader = new GitHubCliTokenReader(WriteGh(waitSeconds: 2), null, TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAsync<GitHubCliReadException>(() => reader.ReadTokenAsync(default));

        for (var attempt = 0; attempt < 150 && !File.Exists(Finished); attempt++)
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
        Assert.True(File.Exists(Finished));
    }

    [Fact]
    public async Task ACancelledReadLeavesGhRunningForTheNextReadToJoin()
    {
        var reader = new GitHubCliTokenReader(WriteGh(waitSeconds: 4), null, TimeSpan.FromSeconds(30));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadTokenAsync(cancellation.Token));

        Assert.Equal("gho_slow", await reader.ReadTokenAsync(default));
        Assert.Single(File.ReadAllLines(Started));
    }

    [Fact]
    public async Task EachReadAfterAFinishedOneAsksGhAgain()
    {
        var reader = new GitHubCliTokenReader(WriteGh(waitSeconds: 0), null, TimeSpan.FromSeconds(30));

        Assert.Equal("gho_slow", await reader.ReadTokenAsync(default));
        Assert.Equal("gho_slow", await reader.ReadTokenAsync(default));

        Assert.Equal(2, File.ReadAllLines(Started).Length);
    }

    [Fact]
    public async Task AFailingGhIsASignOut()
    {
        var path = Path.Combine(_root, "gh.cmd");
        File.WriteAllText(path, "@exit /b 1\r\n");

        Assert.Null(await new GitHubCliTokenReader(new FixedLocator(path)).ReadTokenAsync(default));
        Assert.Null(await new GitHubCliTokenReader(new FixedLocator(null)).ReadTokenAsync(default));
    }

    private string Started => Path.Combine(_root, "started.txt");
    private string Finished => Path.Combine(_root, "finished.txt");

    private FixedLocator WriteGh(int waitSeconds)
    {
        var path = Path.Combine(_root, "gh.cmd");
        // ping -n N waits N-1 seconds; `timeout` refuses to run without a console.
        File.WriteAllText(path, $"""
            @echo off
            echo run>>"%~dp0started.txt"
            ping -n {waitSeconds + 1} 127.0.0.1 >nul
            echo done>"%~dp0finished.txt"
            echo gho_slow

            """.ReplaceLineEndings("\r\n"));
        return new FixedLocator(path);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private sealed class FixedLocator(string? path) : ICliLocator
    {
        public string? Find(string commandName) => path;
    }
}
