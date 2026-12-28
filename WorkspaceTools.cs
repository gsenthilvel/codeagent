using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace CodeAgent;

/// <summary>
/// Filesystem tools the model can call. Every path is resolved under the workspace root.
/// </summary>
public sealed class WorkspaceTools
{
    private const int MaxListedFiles = 400;
    private const int MaxReadLines = 400;
    private const int MaxSearchHits = 40;
    private const int MaxFileBytes = 1_000_000;

    private static readonly HashSet<string> SkipDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", ".vs", "node_modules", ".idea"
    };

    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".exe", ".pdb", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico",
        ".zip", ".nupkg", ".snupkg", ".woff", ".woff2", ".pdf", ".cache"
    };

    public WorkspaceTools(string workspaceRoot)
    {
        Root = Path.GetFullPath(workspaceRoot);
        if (!Directory.Exists(Root))
            throw new DirectoryNotFoundException($"Workspace does not exist: {Root}");
    }

    public string Root { get; }

    [Description("Lists text files under a workspace directory. Call this before reading or editing so paths are real.")]
    public string ListFiles(
        [Description("Directory relative to the workspace root. Use an empty string for the workspace root.")] string relativeDirectory = "",
        [Description("Optional file-name glob such as *.cs. Empty lists every text file.")] string namePattern = "")
    {
        if (!TryResolve(relativeDirectory, out var directory, out var error))
            return error;
        if (!Directory.Exists(directory))
            return $"Directory not found: {Display(directory)}";

        var files = new List<string>();
        var truncated = false;
        foreach (var path in EnumerateTextFiles(directory))
        {
            if (!NameMatches(Path.GetFileName(path), namePattern))
                continue;

            files.Add(Display(path));
            if (files.Count >= MaxListedFiles)
            {
                truncated = true;
                break;
            }
        }

        files.Sort(StringComparer.OrdinalIgnoreCase);
        if (files.Count == 0)
            return "No matching files.";

        var location = directory.Equals(Root, StringComparison.OrdinalIgnoreCase)
            ? "the workspace"
            : Display(directory);
        var builder = new StringBuilder();
        builder.AppendLine($"{files.Count} file(s) under {location}:");
        foreach (var file in files)
            builder.AppendLine(file);
        if (truncated)
            builder.AppendLine($"Listing stopped at {MaxListedFiles} files. Pass a narrower directory or namePattern.");
        return builder.ToString().TrimEnd();
    }

    [Description("Reads a text file and returns 1-based line numbers formatted as N|. The N| prefix is not part of the file. Omit it when editing.")]
    public string ReadFile(
        [Description("Path relative to the workspace root.")] string path,
        [Description("1-based first line to return. Values below 1 start at the beginning.")] int startLine = 1,
        [Description("1-based last line to return, inclusive. 0 reads through the end of the window.")] int endLine = 0)
    {
        if (!TryResolve(path, out var full, out var error))
            return error;
        if (IsBlocked(full))
            return $"Refusing to read a generated or VCS path: {Display(full)}";
        if (!File.Exists(full))
            return $"File not found: {Display(full)}";

        var info = new FileInfo(full);
        if (info.Length > MaxFileBytes)
            return $"File is {info.Length} bytes, over the {MaxFileBytes} byte read limit: {Display(full)}";

        var lines = File.ReadAllLines(full);
        if (lines.Length == 0)
            return $"{Display(full)} is empty.";

        var start = Math.Max(1, startLine);
        var requestedEnd = endLine <= 0 ? lines.Length : endLine;
        var end = Math.Min(lines.Length, requestedEnd);
        if (start > lines.Length)
            return $"{Display(full)} has {lines.Length} lines; startLine {start} is past the end.";

        var windowEnd = Math.Min(end, start + MaxReadLines - 1);
        var builder = new StringBuilder();
        builder.AppendLine($"{Display(full)} lines {start}-{windowEnd} of {lines.Length}:");
        for (var number = start; number <= windowEnd; number++)
            builder.AppendLine($"{number}|{lines[number - 1]}");
        if (windowEnd < end)
            builder.AppendLine($"Read window stopped after {MaxReadLines} lines. Call read_file again with startLine={windowEnd + 1}.");
        if (!IsFixedName(full))
            builder.AppendLine($"This file stays unchanged. Edits are written to {Display(FixedPath(full))}.");
        return builder.ToString().TrimEnd();
    }

    [Description("Searches file contents for a literal string. Returns path, 1-based line number, and the matching line.")]
    public string Search(
        [Description("Literal text to find. This is not a regular expression.")] string query,
        [Description("Optional file-name glob such as *.cs. Empty searches every text file.")] string namePattern = "",
        [Description("True to ignore case. Default is a case-sensitive search.")] bool ignoreCase = false)
    {
        if (string.IsNullOrEmpty(query))
            return "Search query is empty.";

        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var hits = new List<string>();
        var truncated = false;

        foreach (var path in EnumerateTextFiles(Root))
        {
            if (!NameMatches(Path.GetFileName(path), namePattern))
                continue;

            var info = new FileInfo(path);
            if (info.Length > MaxFileBytes)
                continue;

            var lines = File.ReadAllLines(path);
            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Contains(query, comparison))
                    continue;

                hits.Add($"{Display(path)}:{i + 1}: {lines[i].Trim()}");
                if (hits.Count >= MaxSearchHits)
                {
                    truncated = true;
                    break;
                }
            }

            if (truncated)
                break;
        }

        if (hits.Count == 0)
            return $"No matches for \"{query}\".";

        var builder = new StringBuilder();
        foreach (var hit in hits)
            builder.AppendLine(hit);
        if (truncated)
            builder.AppendLine($"Search stopped at {MaxSearchHits} matches. Narrow the query or namePattern.");
        return builder.ToString().TrimEnd();
    }

    [Description("Writes a changed copy next to the original. samples/BuggyCalculator.cs is left untouched and the edit is saved as samples/BuggyCalculator.fixed.cs. oldText must match the copy, including whitespace, and must not include N| prefixes. Fails when oldText is missing or appears more than once.")]
    public string ReplaceInFile(
        [Description("Path of the original file, relative to the workspace root. The tool writes the .fixed sibling; it does not modify this file.")] string path,
        [Description("Exact existing text to replace. Copy it from read_file without the N| prefixes.")] string oldText,
        [Description("Replacement text. An empty string deletes oldText.")] string newText)
    {
        if (string.IsNullOrEmpty(oldText))
            return "oldText is empty. Read the file and pass the exact snippet to replace.";

        if (!TryResolveEdit(path, out var source, out var target, out var error))
            return error;

        if (!File.Exists(target))
        {
            if (!File.Exists(source))
                return $"File not found: {Display(source)}";
            File.Copy(source, target);
        }

        var full = target;
        var original = File.ReadAllText(full);
        var newline = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var normalized = original.Replace("\r\n", "\n", StringComparison.Ordinal);
        var oldNorm = oldText.Replace("\r\n", "\n", StringComparison.Ordinal);
        var newNorm = newText.Replace("\r\n", "\n", StringComparison.Ordinal);

        var count = CountOccurrences(normalized, oldNorm);
        if (count == 0 && !oldNorm.EndsWith('\n'))
        {
            var withNewline = oldNorm + "\n";
            if (CountOccurrences(normalized, withNewline) == 1)
            {
                oldNorm = withNewline;
                if (newNorm.Length > 0 && !newNorm.EndsWith('\n'))
                    newNorm += "\n";
                count = 1;
            }
        }

        if (count == 0)
            return $"oldText was not found in {Display(full)}. Read the file again and copy the snippet exactly, without N| prefixes.";
        if (count > 1)
            return $"oldText appears {count} times in {Display(full)}. Include more surrounding lines so the match is unique.";
        if (oldNorm == newNorm)
            return "oldText and newText are the same, so no edit was made.";

        var index = normalized.IndexOf(oldNorm, StringComparison.Ordinal);
        var line = normalized.Take(index).Count(ch => ch == '\n') + 1;
        var updated = string.Concat(normalized.AsSpan(0, index), newNorm, normalized.AsSpan(index + oldNorm.Length));
        if (newline == "\r\n")
            updated = updated.Replace("\n", "\r\n", StringComparison.Ordinal);

        File.WriteAllText(full, updated);

        return $"""
            Updated {Display(target)} at line {line}.
            Left {Display(source)} unchanged.
            --- old
            {Preview(oldNorm)}
            +++ new
            {Preview(newNorm)}
            """;
    }

    [Description("Creates the .fixed copy of a file, or replaces that copy entirely. Does not modify the original file. Prefer replace_in_file when changing an existing file.")]
    public string WriteFile(
        [Description("Path of the original file, relative to the workspace root. The tool writes the .fixed sibling.")] string path,
        [Description("Full new contents of the .fixed file.")] string content)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "path is empty.";

        if (!TryResolveEdit(path, out var source, out var full, out var error))
            return error;
        if (content.Length > MaxFileBytes)
            return $"Refusing to write {content.Length} characters. The limit is {MaxFileBytes}.";

        var parent = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        var existed = File.Exists(full);
        File.WriteAllText(full, content);
        var action = existed ? "Overwrote" : "Created";
        return $"{action} {Display(full)} ({content.Length} characters). Left {Display(source)} unchanged.";
    }

    [Description("Compiles the workspace with dotnet build. Takes no path; it always builds the whole workspace. Call it only after every requested edit is done.")]
    public async Task<string> BuildAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));

        // Write to a separate folder. A normal build copies CodeAgent.exe over the
        // process that is running this agent, and that file lock is not a code error.
        var outputDir = Path.Combine(Path.GetTempPath(), "CodeAgent", "verify-build");
        Directory.CreateDirectory(outputDir);

        var start = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"build --nologo -v q -o \"{outputDir}\"",
            WorkingDirectory = Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = Process.Start(start);
        if (process is null)
            return "Failed to start dotnet build.";

        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            return "dotnet build timed out after 3 minutes.";
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        var output = string.Concat(stdout, stderr).Trim();
        if (output.Length > 12_000)
            output = output[^12_000..];

        if (process.ExitCode == 0)
            return "dotnet build succeeded.\n" + output;

        if (IsRunningAgentLock(output) && !HasCompilerError(output))
        {
            return """
                dotnet build produced no C# errors. The only failure is that the running CodeAgent executable is locked. That is not a code error. Do not tell the user to kill CodeAgent, clean bin or obj, or change file permissions. Finish any remaining edits and summarize the code changes.
                """ + "\n" + output;
        }

        return $"dotnet build failed with exit code {process.ExitCode}.\n{output}";
    }

    private static bool IsRunningAgentLock(string output) =>
        output.Contains("MSB3026", StringComparison.Ordinal)
        || output.Contains("MSB3027", StringComparison.Ordinal)
        || output.Contains("being used by another process", StringComparison.OrdinalIgnoreCase);

    private static bool HasCompilerError(string output) =>
        output.Contains(": error ", StringComparison.Ordinal);

    private IEnumerable<string> EnumerateTextFiles(string directory)
    {
        var pending = new Stack<string>();
        pending.Push(directory);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateFileSystemEntries(current);
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in children)
            {
                if (Directory.Exists(entry))
                {
                    if (!SkipDirectories.Contains(Path.GetFileName(entry)))
                        pending.Push(entry);
                    continue;
                }

                if (BinaryExtensions.Contains(Path.GetExtension(entry)))
                    continue;
                if (IsBlocked(entry))
                    continue;

                yield return entry;
            }
        }
    }

    private bool TryResolve(string relative, out string full, out string error)
    {
        full = "";
        error = "";
        try
        {
            var combined = string.IsNullOrWhiteSpace(relative)
                ? Root
                : Path.IsPathRooted(relative) ? relative : Path.Combine(Root, relative);
            full = Path.GetFullPath(combined);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Invalid path: {ex.Message}";
            return false;
        }

        var rootWithSeparator = Root.EndsWith(Path.DirectorySeparatorChar)
            ? Root
            : Root + Path.DirectorySeparatorChar;

        if (!full.Equals(Root, StringComparison.OrdinalIgnoreCase)
            && !full.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Path is outside the workspace: {relative}";
            return false;
        }

        return true;
    }

    private bool TryResolveEdit(string path, out string source, out string target, out string error)
    {
        source = "";
        target = "";
        if (!TryResolve(path, out var full, out error))
            return false;
        if (IsBlocked(full))
        {
            error = $"Refusing to edit a generated or VCS path: {Display(full)}";
            return false;
        }

        if (IsFixedName(full))
        {
            target = full;
            source = UnfixedPath(full);
        }
        else
        {
            source = full;
            target = FixedPath(full);
        }

        if (IsBlocked(target))
        {
            error = $"Refusing to edit a generated or VCS path: {Display(target)}";
            return false;
        }

        return true;
    }

    private static bool IsFixedName(string fullPath) =>
        Path.GetFileNameWithoutExtension(fullPath).EndsWith(".fixed", StringComparison.OrdinalIgnoreCase);

    private static string FixedPath(string fullPath)
    {
        if (IsFixedName(fullPath))
            return fullPath;

        var directory = Path.GetDirectoryName(fullPath) ?? "";
        var name = Path.GetFileNameWithoutExtension(fullPath);
        return Path.Combine(directory, name + ".fixed" + Path.GetExtension(fullPath));
    }

    private static string UnfixedPath(string fullPath)
    {
        if (!IsFixedName(fullPath))
            return fullPath;

        var directory = Path.GetDirectoryName(fullPath) ?? "";
        var name = Path.GetFileNameWithoutExtension(fullPath);
        var original = name[..^".fixed".Length];
        return Path.Combine(directory, original + Path.GetExtension(fullPath));
    }

    private bool IsBlocked(string fullPath)
    {
        var relative = Path.GetRelativePath(Root, fullPath);
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (SkipDirectories.Contains(segment))
                return true;
        }

        return false;
    }

    private string Display(string fullPath)
    {
        var relative = Path.GetRelativePath(Root, fullPath);
        return relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    private static bool NameMatches(string fileName, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern == "*")
            return true;

        var regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal) + "$";
        return Regex.IsMatch(fileName, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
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

    private static string Preview(string text)
    {
        const int maxLines = 30;
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length <= maxLines)
            return text.TrimEnd();

        return string.Join('\n', lines.Take(maxLines)) + $"\n... {lines.Length - maxLines} more lines";
    }
}
