using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.AI;

internal sealed class FileTools
{
    private const int MaxListEntries = 200;
    private const long MaxReadBytes = 512 * 1024;

    private readonly string _rootPath;

    public FileTools(string rootPath)
    {
        _rootPath = NormalizeRoot(rootPath);
    }

    public IList<AITool> CreateTools()
    {
        return
        [
            CreateTool(nameof(ListFiles)),
            CreateTool(nameof(ReadFile)),
            CreateTool(nameof(SearchFiles)),
            CreateTool(nameof(WriteFile)),
            CreateTool(nameof(DeleteFile)),
            CreateTool(nameof(EditFile))
        ];
    }

    public IList<AITool> CreateReadOnlyTools()
    {
        return
        [
            CreateTool(nameof(ListFiles)),
            CreateTool(nameof(ReadFile)),
            CreateTool(nameof(SearchFiles))
        ];
    }

    [Description("Lists files and directories. Absolute paths are allowed; relative paths are resolved from the configured root directory.")]
    public string ListFiles(
        [Description("Directory or file path to list. Defaults to the configured root directory.")] string path = ".",
        [Description("Whether to list nested files recursively.")] bool recursive = false)
    {
        var fullPath = ResolveReadPath(path);
        if (File.Exists(fullPath))
        {
            return FormatEntry(fullPath);
        }

        if (!Directory.Exists(fullPath))
        {
            return $"Error: Path does not exist: {path}";
        }

        var entries = EnumerateEntries(fullPath, recursive)
            .Take(MaxListEntries + 1)
            .ToList();

        if (entries.Count == 0)
        {
            return "No files found.";
        }

        var builder = new StringBuilder();
        foreach (var entry in entries.Take(MaxListEntries))
        {
            builder.AppendLine(FormatEntry(entry));
        }

        if (entries.Count > MaxListEntries)
        {
            builder.AppendLine($"...truncated after {MaxListEntries} entries.");
        }

        return builder.ToString().TrimEnd();
    }

    [Description("Reads a text file. Absolute paths are allowed; relative paths are resolved from the configured root directory. Use startLine and lineCount to read a section of a large file.")]
    public string ReadFile(
        [Description("File path to read.")] string path,
        [Description("1-based line number to start reading from. Defaults to the first line.")] int startLine = 1,
        [Description("Number of lines to read. Use 0 to read to the end, subject to the byte limit.")] int lineCount = 0)
    {
        if (startLine < 1)
        {
            return "Error: startLine must be 1 or greater.";
        }

        if (lineCount < 0)
        {
            return "Error: lineCount must be 0 or greater.";
        }

        var fullPath = ResolveReadPath(path);
        if (!File.Exists(fullPath))
        {
            return $"Error: File does not exist: {path}";
        }

        var info = new FileInfo(fullPath);
        var isSectionRead = startLine > 1 || lineCount > 0;
        if (info.Length > MaxReadBytes)
        {
            if (!isSectionRead)
            {
                return $"Error: File is too large to read all at once ({info.Length} bytes, max {MaxReadBytes} bytes). Use startLine and lineCount to read a section.";
            }

            return ReadFileSection(fullPath, startLine, lineCount);
        }

        if (isSectionRead)
        {
            return ReadFileSection(fullPath, startLine, lineCount);
        }

        return File.ReadAllText(fullPath);
    }

    [Description("Searches file contents using grep. Absolute paths are allowed; relative paths are resolved from the configured root directory.")]
    public string SearchFiles(
        [Description("grep pattern to search for. This is interpreted by grep, not as a shell command.")] string pattern,
        [Description("Directory or file path to search. Defaults to the configured root directory.")] string path = ".",
        [Description("Whether grep should ignore case.")] bool ignoreCase = false,
        [Description("Maximum matching lines to return.")] int maxMatches = 200)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return "Error: pattern must not be empty.";
        }

        if (maxMatches < 1)
        {
            return "Error: maxMatches must be 1 or greater.";
        }

        maxMatches = Math.Min(maxMatches, 1000);

        var fullPath = ResolveReadPath(path);
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            return $"Error: Path does not exist: {path}";
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = "grep",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        if (Directory.Exists(fullPath))
        {
            startInfo.ArgumentList.Add("-R");
        }

        startInfo.ArgumentList.Add("-n");
        startInfo.ArgumentList.Add("-I");
        startInfo.ArgumentList.Add("-H");
        startInfo.ArgumentList.Add("-s");
        startInfo.ArgumentList.Add("-m");
        startInfo.ArgumentList.Add(maxMatches.ToString());

        if (ignoreCase)
        {
            startInfo.ArgumentList.Add("-i");
        }

        startInfo.ArgumentList.Add("--");
        startInfo.ArgumentList.Add(pattern);
        startInfo.ArgumentList.Add(fullPath);

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return "Error: Failed to start grep.";
        }

        var output = process.StandardOutput.ReadToEnd();
        var errorOutput = process.StandardError.ReadToEnd();

        if (!process.WaitForExit(milliseconds: 10_000))
        {
            process.Kill(entireProcessTree: true);
            return "Error: grep timed out after 10 seconds.";
        }

        if (process.ExitCode == 1 && string.IsNullOrWhiteSpace(output))
        {
            return "No matches found.";
        }

        if (process.ExitCode != 0 && string.IsNullOrWhiteSpace(output))
        {
            return string.IsNullOrWhiteSpace(errorOutput)
                ? $"Error: grep exited with code {process.ExitCode}."
                : $"Error: grep exited with code {process.ExitCode}: {errorOutput.Trim()}";
        }

        var lines = output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Take(maxMatches + 1)
            .ToList();

        if (lines.Count > maxMatches)
        {
            lines = lines.Take(maxMatches).ToList();
            lines.Add($"...truncated after {maxMatches} matches.");
        }

        return string.Join(Environment.NewLine, lines);
    }

    [Description("Writes a text file inside the configured root directory, creating parent directories if needed.")]
    public string WriteFile(
        [Description("File path to write. Must stay inside the configured root directory.")] string path,
        [Description("Complete file contents to write.")] string contents)
    {
        if (!TryResolveMutationPath(path, out var fullPath, out var error))
        {
            return error;
        }

        if (Directory.Exists(fullPath))
        {
            return $"Error: Cannot write file because a directory already exists at {path}";
        }

        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(fullPath, contents);
        return $"Wrote {contents.Length} characters to {ToWorkspacePath(fullPath)}.";
    }

    [Description("Deletes a file inside the configured root directory.")]
    public string DeleteFile(
        [Description("File path to delete. Must stay inside the configured root directory.")] string path)
    {
        if (!TryResolveMutationPath(path, out var fullPath, out var error))
        {
            return error;
        }

        if (Directory.Exists(fullPath))
        {
            return $"Error: DeleteFile only deletes files, not directories: {path}";
        }

        if (!File.Exists(fullPath))
        {
            return $"Error: File does not exist: {path}";
        }

        File.Delete(fullPath);
        return $"Deleted {ToWorkspacePath(fullPath)}.";
    }

    [Description("Edits a text file inside the configured root directory by replacing exact text.")]
    public string EditFile(
        [Description("File path to edit. Must stay inside the configured root directory.")] string path,
        [Description("Exact text to find in the file.")] string oldText,
        [Description("Replacement text.")] string newText,
        [Description("Whether to replace every occurrence. Defaults to replacing only the first occurrence.")] bool replaceAll = false)
    {
        if (string.IsNullOrEmpty(oldText))
        {
            return "Error: oldText must not be empty.";
        }

        if (!TryResolveMutationPath(path, out var fullPath, out var error))
        {
            return error;
        }

        if (!File.Exists(fullPath))
        {
            return $"Error: File does not exist: {path}";
        }

        var original = File.ReadAllText(fullPath);
        var occurrenceCount = CountOccurrences(original, oldText);
        if (occurrenceCount == 0)
        {
            return $"Error: Text to replace was not found in {path}.";
        }

        var updated = replaceAll
            ? original.Replace(oldText, newText, StringComparison.Ordinal)
            : ReplaceFirst(original, oldText, newText);

        File.WriteAllText(fullPath, updated);

        var replacements = replaceAll ? occurrenceCount : 1;
        return $"Edited {ToWorkspacePath(fullPath)}. Replaced {replacements} occurrence(s).";
    }

    private AITool CreateTool(string methodName)
    {
        var method = typeof(FileTools).GetMethod(methodName)
            ?? throw new InvalidOperationException($"Could not find file tool method: {methodName}");

        return AIFunctionFactory.Create(method, this);
    }

    private bool TryResolveMutationPath(string path, out string fullPath, out string error)
    {
        try
        {
            fullPath = ResolveMutationPath(path);
            error = string.Empty;
            return true;
        }
        catch (InvalidOperationException exception)
        {
            fullPath = string.Empty;
            error = $"Error: {exception.Message}";
            return false;
        }
    }

    private string ResolveReadPath(string path)
    {
        return ResolvePath(path);
    }

    private string ResolveMutationPath(string path)
    {
        var fullPath = ResolvePath(path);

        if (!IsInsideRoot(fullPath))
        {
            throw new InvalidOperationException($"Path escapes mutation root: {path}");
        }

        return fullPath;
    }

    private string ResolvePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            path = ".";
        }

        var fullPath = Path.IsPathFullyQualified(path)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(_rootPath, path));

        return fullPath;
    }

    private bool IsInsideRoot(string fullPath)
    {
        var rootWithSeparator = _rootPath + Path.DirectorySeparatorChar;

        return string.Equals(fullPath, _rootPath, StringComparison.Ordinal) ||
            fullPath.StartsWith(rootWithSeparator, StringComparison.Ordinal);
    }

    private IEnumerable<string> EnumerateEntries(string directory, bool recursive)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory).OrderBy(entry => entry, StringComparer.OrdinalIgnoreCase))
        {
            yield return entry;

            if (!recursive || !Directory.Exists(entry) || ShouldSkipDirectory(entry) || IsReparsePoint(entry))
            {
                continue;
            }

            foreach (var child in EnumerateEntries(entry, recursive: true))
            {
                yield return child;
            }
        }
    }

    private static bool ShouldSkipDirectory(string path)
    {
        var name = Path.GetFileName(path);

        return name is ".git" or ".idea" or ".vs" or "bin" or "obj" or "packages";
    }

    private static bool IsReparsePoint(string path)
    {
        return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
    }

    private string FormatEntry(string path)
    {
        var prefix = Directory.Exists(path) ? "dir" : "file";
        var suffix = Directory.Exists(path) ? "/" : "";

        return $"{prefix} {ToDisplayPath(path)}{suffix}";
    }

    private string ToWorkspacePath(string fullPath)
    {
        return Path.GetRelativePath(_rootPath, fullPath).Replace(Path.DirectorySeparatorChar, '/');
    }

    private string ToDisplayPath(string fullPath)
    {
        return IsInsideRoot(fullPath)
            ? ToWorkspacePath(fullPath)
            : fullPath;
    }

    private static string ReadFileSection(string fullPath, int startLine, int lineCount)
    {
        using var reader = new StreamReader(fullPath);

        var builder = new StringBuilder();
        var currentLine = 0;
        var includedLines = 0;
        var approximateBytes = 0;
        var truncatedByBytes = false;

        while (reader.ReadLine() is { } line)
        {
            currentLine++;
            if (currentLine < startLine)
            {
                continue;
            }

            if (lineCount > 0 && includedLines >= lineCount)
            {
                break;
            }

            var lineBytes = Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;
            if (approximateBytes + lineBytes > MaxReadBytes)
            {
                truncatedByBytes = true;
                break;
            }

            builder.AppendLine(line);
            approximateBytes += lineBytes;
            includedLines++;
        }

        if (includedLines == 0)
        {
            return $"No content found at or after line {startLine}.";
        }

        if (truncatedByBytes)
        {
            builder.AppendLine($"...truncated after {MaxReadBytes} bytes. Continue from line {startLine + includedLines}.");
        }

        return builder.ToString().TrimEnd();
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;

        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static string ReplaceFirst(string text, string oldText, string newText)
    {
        var index = text.IndexOf(oldText, StringComparison.Ordinal);

        return index < 0
            ? text
            : string.Concat(text.AsSpan(0, index), newText, text.AsSpan(index + oldText.Length));
    }

    private static string NormalizeRoot(string rootPath)
    {
        var fullPath = Path.GetFullPath(rootPath);
        var normalized = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        return string.IsNullOrEmpty(normalized)
            ? fullPath
            : normalized;
    }

}
