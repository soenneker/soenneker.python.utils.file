using Microsoft.Extensions.Logging;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Python.Utils.File.Abstract;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Python.Utils.File;

/// <inheritdoc cref="IPythonFileUtil" />
public sealed class PythonFileUtil : IPythonFileUtil
{
    private readonly ILogger<PythonFileUtil> _logger;
    private readonly IFileUtil _fileUtil;
    private readonly IDirectoryUtil _directoryUtil;

    private static readonly Regex _pythonIdentifierRegex = new(
        "^[A-Za-z_][A-Za-z0-9_]*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public PythonFileUtil(ILogger<PythonFileUtil> logger, IFileUtil fileUtil, IDirectoryUtil directoryUtil)
    {
        _logger = logger;
        _fileUtil = fileUtil;
        _directoryUtil = directoryUtil;
    }

    public async ValueTask ConvertRelativeImports(string directory, CancellationToken cancellationToken = default)
    {
        if (!(await _directoryUtil.Exists(directory, cancellationToken)))
        {
            _logger.LogError("Directory {Directory} does not exist.", directory);
            throw new DirectoryNotFoundException($"Directory {directory} does not exist.");
        }

        // Only operate on actual package folders
        string initPath = Path.Combine(directory, "__init__.py");

        if (!await _fileUtil.Exists(initPath, cancellationToken).NoSync())
        {
            _logger.LogWarning("Skipping {Directory} (no __init__.py found).", directory);
            return;
        }

        string root = Path.GetFullPath(directory);
        string rootPackageName = new DirectoryInfo(root).Name;

        if (!_pythonIdentifierRegex.IsMatch(rootPackageName))
            throw new InvalidOperationException($"Package directory '{rootPackageName}' is not a valid Python identifier.");

        List<string> pythonFiles = await _directoryUtil.GetFilesByExtension(root, "py", true, cancellationToken);

        foreach (string scriptPath in pythonFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string? packageName = await ResolveContainingPackage(root, rootPackageName, scriptPath, cancellationToken).NoSync();
            if (packageName is null)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug("Skipping {ScriptPath} because it is not inside a Python package.", scriptPath);
                continue;
            }

            List<string> lines = await _fileUtil.ReadAsLines(scriptPath, true, cancellationToken).NoSync();
            var modified = false;

            for (int i = 0; i < lines.Count; i++)
            {
                string originalLine = lines[i];

                if (!TryRewriteRelativeImportLine(originalLine, packageName, out string rewritten) || rewritten.Equals(originalLine, StringComparison.Ordinal))
                    continue;

                lines[i] = rewritten;
                modified = true;
            }

            if (modified)
                await _fileUtil.WriteAllLines(scriptPath, lines, true, cancellationToken).NoSync();
        }
    }

    private async ValueTask<string?> ResolveContainingPackage(string root, string rootPackageName, string scriptPath, CancellationToken cancellationToken)
    {
        string fullScriptPath = Path.GetFullPath(scriptPath);
        string? scriptDirectory = Path.GetDirectoryName(fullScriptPath);

        if (scriptDirectory is null)
            throw new InvalidOperationException($"Could not determine the containing directory for '{scriptPath}'.");

        string relativeDirectory = Path.GetRelativePath(root, scriptDirectory);

        if (Path.IsPathRooted(relativeDirectory) || relativeDirectory.StartsWith("..", StringComparison.Ordinal))
            throw new InvalidOperationException($"Refusing to modify a Python file outside '{root}'.");

        if (relativeDirectory == ".")
            return rootPackageName;

        int start = 0;
        while (start < relativeDirectory.Length)
        {
            int separator = relativeDirectory.AsSpan(start).IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            int end = separator < 0 ? relativeDirectory.Length : start + separator;
            if (!_pythonIdentifierRegex.IsMatch(relativeDirectory.AsSpan(start, end - start)))
                return null;

            string initPath = Path.Join(root, relativeDirectory.AsSpan(0, end), "__init__.py");
            if (!await _fileUtil.Exists(initPath, cancellationToken).NoSync())
                return null;

            start = end + 1;
        }

        return string.Create(rootPackageName.Length + 1 + relativeDirectory.Length, (rootPackageName, relativeDirectory), static (output, state) =>
        {
            state.rootPackageName.CopyTo(output);
            output[state.rootPackageName.Length] = '.';
            Span<char> path = output[(state.rootPackageName.Length + 1)..];
            state.relativeDirectory.CopyTo(path);
            path.Replace(Path.DirectorySeparatorChar, '.');
            if (Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar)
                path.Replace(Path.AltDirectorySeparatorChar, '.');
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool TryRewriteRelativeImportLine(string line, string packageName, out string rewritten)
    {
        rewritten = line;

        // Skip obvious multi-line/continuation patterns (don’t risk corrupting them)
        ReadOnlySpan<char> trimmed = line.AsSpan().TrimStart();
        if (!trimmed.StartsWith("from .", StringComparison.Ordinal) || (trimmed.Length > 6 && trimmed[6] == '.'))
            return false;

        if (line.Contains('\\') || line.Contains("import (") || trimmed[^1] == '(')
            return false;

        // The prefix check already consumed "from ." and excluded parent imports.
        int end = 6;
        if (end < trimmed.Length && (char.IsAsciiLetter(trimmed[end]) || trimmed[end] == '_'))
        {
            do
            {
                end++;
            } while (end < trimmed.Length && (char.IsAsciiLetterOrDigit(trimmed[end]) || trimmed[end] is '_' or '.'));
        }

        if (end == trimmed.Length || !char.IsWhiteSpace(trimmed[end]))
            return false;

        ReadOnlySpan<char> keyword = trimmed[end..].TrimStart();
        if (keyword.Length <= 6 || !keyword.StartsWith("import", StringComparison.Ordinal) || !char.IsWhiteSpace(keyword[6]))
            return false;

        ReadOnlySpan<char> payload = keyword[6..].TrimStart();
        if (payload.IsEmpty || payload[0] == '#')
            return false;

        // Comments retain their original spacing, including any trailing whitespace.
        int payloadStart = trimmed.Length - payload.Length;
        if (!payload.Contains('#'))
            payload = payload.TrimEnd();

        ReadOnlySpan<char> prefix = line.AsSpan(0, line.Length - trimmed.Length + 5);
        ReadOnlySpan<char> module = end == 6 ? default : trimmed[5..end];
        // With ordinary spacing the original suffix can be copied as a single span.
        if (payloadStart - end == " import ".Length && trimmed[end] == ' ' && keyword[6] == ' ')
        {
            int suffixStart = module.IsEmpty ? end : 5;
            rewritten = string.Concat(prefix, packageName, trimmed[suffixStart..(payloadStart + payload.Length)]);
        }
        else
            rewritten = $"{prefix}{packageName}{module} import {payload}";

        return true;
    }
}
