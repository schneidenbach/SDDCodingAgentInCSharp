using System.Diagnostics;
using Xunit;

public sealed class BashToolsTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly BashTools _bashTools;

    public BashToolsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sdd-agent-bash-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _bashTools = new BashTools(_tempRoot);
    }

    [Fact]
    public async Task Bash_RunsCommandInRootDirectory()
    {
        var result = await _bashTools.Bash("pwd");

        Assert.Contains("Exit code: 0", result);
        Assert.Contains(_tempRoot, result);
    }

    [Fact]
    public async Task Bash_ReturnsNonZeroExitCode()
    {
        var result = await _bashTools.Bash("exit 7");

        Assert.Contains("Exit code: 7", result);
    }

    [Fact]
    public async Task Bash_ReturnsAfterBackgroundCommandStarts()
    {
        var stopwatch = Stopwatch.StartNew();

        var result = await _bashTools.Bash("sleep 3 & echo started", timeoutSeconds: 5);

        Assert.Contains("Exit code: 0", result);
        Assert.Contains("started", result);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2.5));
    }

    [Fact]
    public async Task Bash_WithRunInBackground_ReturnsTrackedProcess()
    {
        var stopwatch = Stopwatch.StartNew();

        var result = await _bashTools.Bash(
            "echo ready; while true; do sleep 1; done",
            runInBackground: true,
            backgroundStartupSeconds: 1);

        try
        {
            Assert.Contains("Started bash command in the background: 1", result);
            Assert.Contains("Status: running", result);
            Assert.Contains("ready", result);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2.5));

            var readResult = _bashTools.ReadBashProcess(1);
            Assert.Contains("Bash process output: 1", readResult);
            Assert.Contains("ready", readResult);
        }
        finally
        {
            _bashTools.StopBashProcess(1);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
