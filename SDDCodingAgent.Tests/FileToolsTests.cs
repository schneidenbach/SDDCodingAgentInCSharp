using Microsoft.Extensions.AI;
using Xunit;

public sealed class FileToolsTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _mutationRoot;
    private readonly FileTools _fileTools;

    public FileToolsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sdd-agent-tests-{Guid.NewGuid():N}");
        _mutationRoot = Path.Combine(_tempRoot, "root");
        Directory.CreateDirectory(_mutationRoot);
        _fileTools = new FileTools(_mutationRoot);
    }

    [Fact]
    public void WriteFile_AllowsRelativePathInsideMutationRoot()
    {
        var result = _fileTools.WriteFile("src/demo.txt", "hello");

        Assert.StartsWith("Wrote 5 characters", result);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(_mutationRoot, "src", "demo.txt")));
    }

    [Fact]
    public void WriteFile_AllowsAbsolutePathInsideMutationRoot()
    {
        var path = Path.Combine(_mutationRoot, "absolute.txt");

        var result = _fileTools.WriteFile(path, "hello");

        Assert.StartsWith("Wrote 5 characters", result);
        Assert.Equal("hello", File.ReadAllText(path));
    }

    [Fact]
    public void WriteFile_RejectsRelativePathOutsideMutationRoot()
    {
        var outsidePath = Path.Combine(_tempRoot, "outside.txt");

        var result = _fileTools.WriteFile("../outside.txt", "nope");

        Assert.StartsWith("Error: Path escapes mutation root:", result);
        Assert.False(File.Exists(outsidePath));
    }

    [Fact]
    public void WriteFile_RejectsAbsolutePathOutsideMutationRoot()
    {
        var outsidePath = Path.Combine(_tempRoot, "outside.txt");

        var result = _fileTools.WriteFile(outsidePath, "nope");

        Assert.StartsWith("Error: Path escapes mutation root:", result);
        Assert.False(File.Exists(outsidePath));
    }

    [Fact]
    public void WriteFile_RejectsSiblingDirectoryWithSamePrefix()
    {
        var siblingRoot = _mutationRoot + "-sibling";
        var siblingPath = Path.Combine(siblingRoot, "outside.txt");

        var result = _fileTools.WriteFile(siblingPath, "nope");

        Assert.StartsWith("Error: Path escapes mutation root:", result);
        Assert.False(File.Exists(siblingPath));
    }

    [Fact]
    public void EditFile_RejectsAbsolutePathOutsideMutationRoot()
    {
        var outsidePath = Path.Combine(_tempRoot, "outside.txt");
        File.WriteAllText(outsidePath, "original");

        var result = _fileTools.EditFile(outsidePath, "original", "changed");

        Assert.StartsWith("Error: Path escapes mutation root:", result);
        Assert.Equal("original", File.ReadAllText(outsidePath));
    }

    [Fact]
    public void DeleteFile_RejectsAbsolutePathOutsideMutationRoot()
    {
        var outsidePath = Path.Combine(_tempRoot, "outside.txt");
        File.WriteAllText(outsidePath, "original");

        var result = _fileTools.DeleteFile(outsidePath);

        Assert.StartsWith("Error: Path escapes mutation root:", result);
        Assert.True(File.Exists(outsidePath));
    }

    [Fact]
    public void SearchFiles_AllowsAbsolutePathOutsideMutationRoot()
    {
        var outsidePath = Path.Combine(_tempRoot, "outside.txt");
        File.WriteAllText(outsidePath, "find this needle");

        var result = _fileTools.SearchFiles("needle", outsidePath);

        Assert.Contains("needle", result);
        Assert.Contains(outsidePath, result);
    }

    [Fact]
    public void CreateReadOnlyTools_ExcludesMutationTools()
    {
        var toolNames = _fileTools.CreateReadOnlyTools()
            .Cast<AIFunction>()
            .Select(tool => tool.Name)
            .ToList();

        Assert.Equal(
            [nameof(FileTools.ListFiles), nameof(FileTools.ReadFile), nameof(FileTools.SearchFiles)],
            toolNames);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
