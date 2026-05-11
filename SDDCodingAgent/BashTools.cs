using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.AI;

internal sealed class BashTools
{
    private const int DefaultTimeoutSeconds = 30;
    private const int MaxTimeoutSeconds = 120;
    private const int DefaultBackgroundStartupSeconds = 2;
    private const int MaxBackgroundStartupSeconds = 15;
    private const int MaxOutputCharacters = 20_000;
    private const int PipeDrainTimeoutMilliseconds = 250;

    private readonly object _backgroundProcessLock = new();
    private readonly Dictionary<int, BackgroundBashProcess> _backgroundProcesses = [];
    private readonly string _rootPath;
    private int _nextBackgroundProcessId;

    public BashTools(string rootPath)
    {
        _rootPath = Path.GetFullPath(rootPath);
    }

    public IList<AITool> CreateTools()
    {
        return
        [
            CreateTool(nameof(Bash)),
            CreateTool(nameof(ListBashProcesses)),
            CreateTool(nameof(ReadBashProcess)),
            CreateTool(nameof(StopBashProcess))
        ];
    }

    [Description("Runs a bash command. Commands start in the configured root directory unless workingDirectory is provided.")]
    public async Task<string> Bash(
        [Description("The bash command to run.")] string command,
        [Description("Optional working directory. Relative paths are resolved from the configured root directory.")] string? workingDirectory = null,
        [Description("Maximum seconds to allow a foreground command to run.")] int timeoutSeconds = DefaultTimeoutSeconds,
        [Description("Set true for commands expected to keep running, such as dotnet run, dev servers, and watchers.")] bool runInBackground = false,
        [Description("Seconds to wait for startup output before returning from a background command.")] int backgroundStartupSeconds = DefaultBackgroundStartupSeconds)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return "Error: command must not be empty.";
        }

        if (timeoutSeconds < 1)
        {
            return "Error: timeoutSeconds must be 1 or greater.";
        }

        if (backgroundStartupSeconds < 0)
        {
            return "Error: backgroundStartupSeconds must be 0 or greater.";
        }

        timeoutSeconds = Math.Min(timeoutSeconds, MaxTimeoutSeconds);
        backgroundStartupSeconds = Math.Min(backgroundStartupSeconds, MaxBackgroundStartupSeconds);

        var fullWorkingDirectory = ResolveWorkingDirectory(workingDirectory);
        if (!Directory.Exists(fullWorkingDirectory))
        {
            return $"Error: Working directory does not exist: {workingDirectory}";
        }

        return runInBackground
            ? await RunBackgroundAsync(command, fullWorkingDirectory, backgroundStartupSeconds)
            : await RunForegroundAsync(command, fullWorkingDirectory, timeoutSeconds);
    }

    [Description("Lists bash processes that are still tracked by the agent.")]
    public string ListBashProcesses()
    {
        var processes = GetBackgroundProcesses();
        if (processes.Count == 0)
        {
            return "No bash processes are currently tracked.";
        }

        var builder = new StringBuilder();
        foreach (var process in processes)
        {
            builder.AppendLine(FormatProcessSummary(process));
        }

        return builder.ToString().TrimEnd();
    }

    [Description("Reads output and status for a tracked bash process.")]
    public string ReadBashProcess([Description("Tracked process id returned by Bash.")] int processId)
    {
        if (!TryGetBackgroundProcess(processId, out var process))
        {
            return $"Error: No tracked bash process found with id {processId}.";
        }

        return FormatBackgroundProcess(
            process,
            GetProcessStatus(process),
            "Bash process output",
            includeManagementHint: !HasExited(process.Process));
    }

    [Description("Stops a tracked bash process.")]
    public string StopBashProcess([Description("Tracked process id returned by Bash.")] int processId)
    {
        if (!TryRemoveBackgroundProcess(processId, out var process))
        {
            return $"Error: No tracked bash process found with id {processId}.";
        }

        if (!HasExited(process.Process))
        {
            process.Process.Kill(entireProcessTree: true);
            process.Process.WaitForExit(milliseconds: 2_000);
        }

        var result = FormatBackgroundProcess(process, GetProcessStatus(process), "Stopped bash process", includeManagementHint: false);
        process.Process.Dispose();
        DeleteProcessFiles(process);
        return result;
    }

    private async Task<string> RunForegroundAsync(string command, string workingDirectory, int timeoutSeconds)
    {
        var output = CommandOutputFiles.Create();
        try
        {
            using var process = StartBashProcess(command, workingDirectory, output);
            if (process is null)
            {
                return "Error: Failed to start bash.";
            }

            var wrapperStdoutTask = process.StandardOutput.ReadToEndAsync();
            var wrapperStderrTask = process.StandardError.ReadToEndAsync();

            if (!await WaitForExitAsync(process, TimeSpan.FromSeconds(timeoutSeconds)))
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();

                return FormatResult(
                    ReadExitCode(output.ExitCodePath) ?? process.ExitCode,
                    await ReadCombinedOutputAsync(output.StdoutPath, wrapperStdoutTask),
                    await ReadCombinedOutputAsync(output.StderrPath, wrapperStderrTask),
                    $"Error: bash command timed out after {timeoutSeconds} seconds and was stopped.");
            }

            return FormatResult(
                ReadExitCode(output.ExitCodePath) ?? process.ExitCode,
                await ReadCombinedOutputAsync(output.StdoutPath, wrapperStdoutTask),
                await ReadCombinedOutputAsync(output.StderrPath, wrapperStderrTask));
        }
        finally
        {
            output.Delete();
        }
    }

    private async Task<string> RunBackgroundAsync(
        string command,
        string workingDirectory,
        int startupSeconds)
    {
        var output = CommandOutputFiles.Create();
        var process = StartBashProcess(command, workingDirectory, output);
        if (process is null)
        {
            output.Delete();
            return "Error: Failed to start bash.";
        }

        var wrapperStdoutTask = process.StandardOutput.ReadToEndAsync();
        var wrapperStderrTask = process.StandardError.ReadToEndAsync();

        if (await WaitForExitAsync(process, TimeSpan.FromSeconds(startupSeconds)))
        {
            var result = FormatResult(
                ReadExitCode(output.ExitCodePath) ?? process.ExitCode,
                await ReadCombinedOutputAsync(output.StdoutPath, wrapperStdoutTask),
                await ReadCombinedOutputAsync(output.StderrPath, wrapperStderrTask));

            process.Dispose();
            output.Delete();
            return result;
        }

        var backgroundProcess = TrackBackgroundProcess(command, workingDirectory, process, output);
        return FormatBackgroundProcess(
            backgroundProcess,
            "running",
            "Started bash command in the background",
            includeManagementHint: true);
    }

    private static Process? StartBashProcess(string command, string workingDirectory, CommandOutputFiles output)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = File.Exists("/bin/bash") ? "/bin/bash" : "bash",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = workingDirectory
        };
        startInfo.Environment["SDD_BASH_STDOUT"] = output.StdoutPath;
        startInfo.Environment["SDD_BASH_STDERR"] = output.StderrPath;
        startInfo.Environment["SDD_BASH_EXIT_CODE"] = output.ExitCodePath;
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(WrapCommand(command));

        return Process.Start(startInfo);
    }

    private static async Task<bool> WaitForExitAsync(Process process, TimeSpan timeout)
    {
        var waitTask = process.WaitForExitAsync();
        var completedTask = await Task.WhenAny(waitTask, Task.Delay(timeout));
        if (completedTask != waitTask)
        {
            return false;
        }

        await waitTask;
        return true;
    }

    private string ResolveWorkingDirectory(string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return _rootPath;
        }

        return Path.GetFullPath(Path.IsPathRooted(workingDirectory)
            ? workingDirectory
            : Path.Combine(_rootPath, workingDirectory));
    }

    private BackgroundBashProcess TrackBackgroundProcess(
        string command,
        string workingDirectory,
        Process process,
        CommandOutputFiles output)
    {
        lock (_backgroundProcessLock)
        {
            var processId = ++_nextBackgroundProcessId;
            var tracked = new BackgroundBashProcess(
                processId,
                command,
                workingDirectory,
                process,
                output.StdoutPath,
                output.StderrPath,
                output.ExitCodePath,
                DateTimeOffset.Now);

            _backgroundProcesses.Add(processId, tracked);
            return tracked;
        }
    }

    private IReadOnlyList<BackgroundBashProcess> GetBackgroundProcesses()
    {
        lock (_backgroundProcessLock)
        {
            return _backgroundProcesses.Values.OrderBy(process => process.Id).ToList();
        }
    }

    private bool TryGetBackgroundProcess(int processId, out BackgroundBashProcess process)
    {
        lock (_backgroundProcessLock)
        {
            return _backgroundProcesses.TryGetValue(processId, out process!);
        }
    }

    private bool TryRemoveBackgroundProcess(int processId, out BackgroundBashProcess process)
    {
        lock (_backgroundProcessLock)
        {
            if (!_backgroundProcesses.Remove(processId, out process!))
            {
                return false;
            }
        }

        return true;
    }

    private static string WrapCommand(string command)
    {
        return $"""
        (
        {command}
        ) > "$SDD_BASH_STDOUT" 2> "$SDD_BASH_STDERR"
        printf '%s' "$?" > "$SDD_BASH_EXIT_CODE"
        """;
    }

    private static string FormatProcessSummary(BackgroundBashProcess process)
    {
        return $"[{process.Id}] {GetProcessStatus(process)} pid={process.Process.Id} cwd=\"{process.WorkingDirectory}\" command=\"{process.Command}\"";
    }

    private static void DeleteProcessFiles(BackgroundBashProcess process)
    {
        new CommandOutputFiles(process.StdoutPath, process.StderrPath, process.ExitCodePath).Delete();
    }

    private static string FormatBackgroundProcess(
        BackgroundBashProcess process,
        string status,
        string heading,
        bool includeManagementHint)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"{heading}: {process.Id}");
        builder.AppendLine($"Status: {status}");
        builder.AppendLine($"PID: {process.Process.Id}");
        builder.AppendLine($"Started: {process.StartedAt:O}");
        builder.AppendLine($"Working directory: {process.WorkingDirectory}");
        builder.AppendLine($"Command: {process.Command}");

        if (includeManagementHint)
        {
            builder.AppendLine($"Use ReadBashProcess(processId: {process.Id}) to inspect output.");
            builder.AppendLine($"Use StopBashProcess(processId: {process.Id}) to stop it.");
        }

        AppendOutput(builder, ReadFileIfExists(process.StdoutPath), ReadFileIfExists(process.StderrPath));
        return Truncate(builder.ToString().TrimEnd());
    }

    private static string GetProcessStatus(BackgroundBashProcess process)
    {
        return HasExited(process.Process)
            ? $"exited ({ReadExitCode(process.ExitCodePath) ?? process.Process.ExitCode})"
            : "running";
    }

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static async Task<string> ReadCombinedOutputAsync(string path, Task<string> pipeReadTask)
    {
        var output = ReadFileIfExists(path);
        var pipeOutput = await ReadPipeOutputAsync(pipeReadTask);
        return CombineOutput(output, pipeOutput);
    }

    private static string ReadFileIfExists(string path)
    {
        return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
    }

    private static int? ReadExitCode(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        return int.TryParse(File.ReadAllText(path), out var exitCode)
            ? exitCode
            : null;
    }

    private static async Task<string> ReadPipeOutputAsync(Task<string> readTask)
    {
        try
        {
            return await readTask.WaitAsync(TimeSpan.FromMilliseconds(PipeDrainTimeoutMilliseconds));
        }
        catch (TimeoutException)
        {
            return string.Empty;
        }
    }

    private static string CombineOutput(string primary, string fallback)
    {
        if (string.IsNullOrWhiteSpace(fallback))
        {
            return primary;
        }

        return string.IsNullOrWhiteSpace(primary)
            ? fallback
            : primary.TrimEnd() + Environment.NewLine + fallback;
    }

    private static string FormatResult(int exitCode, string stdout, string stderr, string? prefix = null)
    {
        var builder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(prefix))
        {
            builder.AppendLine(prefix);
        }

        builder.AppendLine($"Exit code: {exitCode}");
        AppendOutput(builder, stdout, stderr);
        return Truncate(builder.ToString().TrimEnd());
    }

    private static void AppendOutput(StringBuilder builder, string stdout, string stderr)
    {
        if (!string.IsNullOrWhiteSpace(stdout))
        {
            builder.AppendLine();
            builder.AppendLine("stdout:");
            builder.AppendLine(stdout.TrimEnd());
        }

        if (!string.IsNullOrWhiteSpace(stderr))
        {
            builder.AppendLine();
            builder.AppendLine("stderr:");
            builder.AppendLine(stderr.TrimEnd());
        }
    }

    private static string Truncate(string result)
    {
        return result.Length <= MaxOutputCharacters
            ? result
            : result[..MaxOutputCharacters] + Environment.NewLine + $"...truncated after {MaxOutputCharacters} characters.";
    }

    private AITool CreateTool(string methodName)
    {
        var method = GetType().GetMethod(methodName)
            ?? throw new InvalidOperationException($"Missing bash tool method: {methodName}");

        return AIFunctionFactory.Create(method, this);
    }

    private sealed record BackgroundBashProcess(
        int Id,
        string Command,
        string WorkingDirectory,
        Process Process,
        string StdoutPath,
        string StderrPath,
        string ExitCodePath,
        DateTimeOffset StartedAt);

    private sealed record CommandOutputFiles(string StdoutPath, string StderrPath, string ExitCodePath)
    {
        public static CommandOutputFiles Create()
        {
            return new CommandOutputFiles(CreateTempFilePath(), CreateTempFilePath(), CreateTempFilePath());
        }

        public void Delete()
        {
            DeleteIfExists(StdoutPath);
            DeleteIfExists(StderrPath);
            DeleteIfExists(ExitCodePath);
        }

        private static string CreateTempFilePath()
        {
            return Path.Combine(Path.GetTempPath(), $"sdd-agent-bash-{Guid.NewGuid():N}.tmp");
        }

        private static void DeleteIfExists(string path)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }
}
