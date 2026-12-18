using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FolderDiffIL4DotNet.Common;
using FolderDiffIL4DotNet.Core.Common;
using FolderDiffIL4DotNet.Core.Diagnostics;
using FolderDiffIL4DotNet.Core.IO;
using FolderDiffIL4DotNet.Core.Text;

namespace FolderDiffIL4DotNet.Services
{
    /// <summary>
    /// Version/label management, tool fingerprinting, argument construction,
    /// process execution, and disassembler usage recording.
    /// バージョン/ラベル管理、ツールフィンガープリント、引数構築、
    /// プロセス実行、逆アセンブラ使用記録。
    /// </summary>
    public sealed partial class DotNetDisassembleService
    {
        private const string VERSION_LABEL_PREFIX = " (version: ";
        private const string UNKNOWN_VERSION_FINGERPRINT_PREFIX = "unavailable; fingerprint: ";
        private const string RUN_FINGERPRINT_PREFIX = "run:";

        private static bool IsDotnetMuxer(string command) => DisassemblerHelper.IsDotnetMuxer(command);
        private static bool IsIlspyCommand(string command) => DisassemblerHelper.IsIlspyCommand(command);

        /// <summary>
        /// Returns a temp ASCII-path copy when the path contains non-ASCII characters; null otherwise.
        /// パスに非ASCII文字がある場合に ASCII 一時パスへコピーしたファイルのパスを返します。該当しなければ null。
        /// </summary>
        private string? CreateAsciiTempCopyIfNeeded(string dotNetAssemblyFileAbsolutePath)
        {
            string? tempAsciiPath = null;
            try
            {
                if (!string.IsNullOrEmpty(dotNetAssemblyFileAbsolutePath) && TextSanitizer.ContainsNonAscii(dotNetAssemblyFileAbsolutePath))
                {
                    tempAsciiPath = Path.Combine(Path.GetTempPath(), $"ildasm_input_{Guid.NewGuid():N}.dll");
                    File.Copy(dotNetAssemblyFileAbsolutePath, tempAsciiPath, overwrite: true);
                    return tempAsciiPath;
                }
            }
            catch (Exception ex) when (ExceptionFilters.IsPathOrFileIoRecoverable(ex))
            {
                _logger.LogMessage(AppLogLevel.Warning, $"Failed to create ASCII temp copy for '{dotNetAssemblyFileAbsolutePath}' at '{tempAsciiPath ?? "(not allocated)"}' ({PathShapeDiagnostics.DescribeState("Source", dotNetAssemblyFileAbsolutePath)}, {PathShapeDiagnostics.DescribeState("Temp", tempAsciiPath)}, {ex.GetType().Name}): {ex.Message}", shouldOutputMessageToConsole: true, ex);
            }
            return null;
        }

        /// <summary>
        /// Deletes a temporary file or directory (recursively) on a best-effort basis, logging a warning when the path remains or deletion fails.
        /// 一時ファイルまたはディレクトリ（再帰的）をベストエフォートで削除し、パスが残った場合や削除に失敗した場合は警告をログ出力します。
        /// </summary>
        private void CleanupTemporaryPathBestEffort(string? temporaryPath, string purpose)
        {
            if (string.IsNullOrWhiteSpace(temporaryPath))
            {
                return;
            }

            try
            {
                // ilspycmd -o output is a directory; everything else is a single file.
                // ilspycmd の -o 出力先はディレクトリ、それ以外は単一ファイル。
                if (Directory.Exists(temporaryPath))
                {
                    Directory.Delete(temporaryPath, recursive: true);
                }
                else
                {
                    FileSystemUtility.DeleteFileSilent(temporaryPath);
                }
                if (File.Exists(temporaryPath) || Directory.Exists(temporaryPath))
                {
                    _logger.LogMessage(
                        AppLogLevel.Warning,
                        $"Temporary cleanup left a path behind for {purpose}: '{temporaryPath}' ({DescribePathStateForDiagnostics(temporaryPath)}).",
                        shouldOutputMessageToConsole: false);
                }
            }
            catch (Exception ex) when (ExceptionFilters.IsPathOrFileIoRecoverable(ex))
            {
                _logger.LogMessage(
                    AppLogLevel.Warning,
                    $"Temporary cleanup failed for {purpose}: '{temporaryPath}' ({DescribePathStateForDiagnostics(temporaryPath, ex)}, {ex.GetType().Name}): {ex.Message}",
                    shouldOutputMessageToConsole: false,
                    ex);
            }
        }

        private static string BuildStartDisassemblerToolWarning(string candidateDisassembleCommand, Exception exception)
            => $"Failed to start disassembler tool '{candidateDisassembleCommand}' ({PathShapeDiagnostics.DescribeState("Command", candidateDisassembleCommand)}): {exception.Message}. Ensure the tool is installed and its directory is in PATH.";

        private static string DescribePathStateForDiagnostics(string path, Exception? exception = null)
        {
            bool existsAsFile = File.Exists(path);
            bool existsAsDirectory = Directory.Exists(path);
            if (existsAsFile || existsAsDirectory || exception == null)
            {
                return $"{PathShapeDiagnostics.DescribeState("Path", path)}, File={existsAsFile}, Directory={existsAsDirectory}";
            }

            return $"{PathShapeDiagnostics.DescribeState("Path", path)}, File=Unknown, Directory=Unknown";
        }

        /// <summary>
        /// Enumerates argument sets to try, based on the command type.
        /// For ilspycmd, <c>tempOutDirectory</c> is the <c>-o</c> output directory (ilspycmd treats <c>-o</c> as a directory and writes <c>&lt;name&gt;.il</c> inside it).
        /// コマンド種別に応じた試行用の引数セットを列挙します。
        /// ilspycmd の <c>tempOutDirectory</c> は <c>-o</c> の出力ディレクトリです（ilspycmd は <c>-o</c> をディレクトリとして扱い、その中に <c>&lt;name&gt;.il</c> を書き出します）。
        /// </summary>
        private static IEnumerable<(string workingDirectory, string[] args, string? tempOutDirectory)> BuildArgSets(string disassembleCommand, string disassemblerFileAbsolutePath, string? tempAsciiPath)
        {
            var disassemblerFileDirectoryAbsolutePath = Path.GetDirectoryName(disassemblerFileAbsolutePath) ?? Environment.CurrentDirectory;
            var disassemblerFileNameOnly = Path.GetFileName(disassemblerFileAbsolutePath);
            var isDotnetMuxer = IsDotnetMuxer(disassembleCommand);
            var isIlspy = IsIlspyCommand(disassembleCommand);

            var argSets = new List<(string workingDirectory, string[] args, string? tempOutDirectory)>();
            if (!isIlspy)
            {
                argSets.Add((disassemblerFileDirectoryAbsolutePath, isDotnetMuxer ? [Constants.ILDASM_LABEL, disassemblerFileNameOnly] : [disassemblerFileNameOnly], null));
                argSets.Add((Environment.CurrentDirectory, isDotnetMuxer ? [Constants.ILDASM_LABEL, disassemblerFileAbsolutePath] : [disassemblerFileAbsolutePath], null));
                if (!string.IsNullOrEmpty(tempAsciiPath))
                {
                    argSets.Add((Environment.CurrentDirectory, isDotnetMuxer ? [Constants.ILDASM_LABEL, tempAsciiPath] : [tempAsciiPath], null));
                }
            }
            else
            {
                argSets.Add((disassemblerFileDirectoryAbsolutePath, [ILSPY_FLAG_IL, disassemblerFileNameOnly], null));
                argSets.Add((Environment.CurrentDirectory, [ILSPY_FLAG_IL, disassemblerFileAbsolutePath], null));
                if (!string.IsNullOrEmpty(tempAsciiPath))
                {
                    argSets.Add((Environment.CurrentDirectory, [ILSPY_FLAG_IL, tempAsciiPath], null));
                }
                static string MakeTempOutDirectory() => Path.Combine(Path.GetTempPath(), $"ilspy_out_{Guid.NewGuid():N}");
                var out1 = MakeTempOutDirectory();
                argSets.Add((disassemblerFileDirectoryAbsolutePath, [ILSPY_FLAG_IL, ILSPY_FLAG_OUTPUT, out1, disassemblerFileNameOnly], out1));
                var out2 = MakeTempOutDirectory();
                argSets.Add((Environment.CurrentDirectory, [ILSPY_FLAG_IL, ILSPY_FLAG_OUTPUT, out2, disassemblerFileAbsolutePath], out2));
                if (!string.IsNullOrEmpty(tempAsciiPath))
                {
                    var out3 = MakeTempOutDirectory();
                    argSets.Add((Environment.CurrentDirectory, [ILSPY_FLAG_IL, ILSPY_FLAG_OUTPUT, out3, tempAsciiPath], out3));
                }
            }
            return argSets;
        }

        /// <summary>
        /// Returns the IL file ilspycmd writes into its <c>-o</c> output directory, <c>&lt;input file name without extension&gt;.il</c>, or null when it does not exist.
        /// ilspycmd が <c>-o</c> の出力ディレクトリに書き出す IL ファイル <c>&lt;入力ファイル名（拡張子なし）&gt;.il</c> を返し、存在しない場合は null を返します。
        /// </summary>
        private static string? ResolveIlspyOutputFile(string outputDirectoryAbsolutePath, string inputAssemblyPath)
        {
            var outputFileAbsolutePath = Path.Combine(outputDirectoryAbsolutePath, Path.GetFileNameWithoutExtension(inputAssemblyPath) + ".il");
            return File.Exists(outputFileAbsolutePath) ? outputFileAbsolutePath : null;
        }

        /// <summary>
        /// Appends the tool version to the base label. Returns the base label as-is on failure.
        /// ベースラベルにツールバージョンを付加して返します。取得失敗時はそのまま返します。
        /// </summary>
        private async Task<string> GetDisassembleCommandAndItsVersionWithArgumentsAsync(string disassembleCommandWithArguments)
        {
            try
            {
                var disassemblerVersion = await _dotNetDisassemblerCache.GetDisassemblerVersionAsync(disassembleCommandWithArguments);
                var disassemblerVersionOneLine = disassemblerVersion.Replace("\r", " ").Replace("\n", " ").Trim();
                return string.IsNullOrEmpty(disassemblerVersionOneLine) ? disassembleCommandWithArguments : $"{disassembleCommandWithArguments} (version: {disassemblerVersionOneLine})";
            }
            catch (InvalidOperationException)
            {
                var fingerprint = BuildToolFingerprint(disassembleCommandWithArguments);
                return $"{disassembleCommandWithArguments} (version: {UNKNOWN_VERSION_FINGERPRINT_PREFIX}{fingerprint})";
            }
        }

        /// <summary>
        /// Builds a fingerprint for the disassembler binary from the command string.
        /// Falls back to the per-run identifier when no binary can be resolved.
        /// コマンド文字列から逆アセンブラ実体のフィンガープリントを構築します。
        /// 取得できる実体がない場合は実行単位識別子を返します。
        /// </summary>
        private static string BuildToolFingerprint(string disassembleCommandWithArguments)
        {
            var tokens = ProcessHelper.TokenizeCommand(disassembleCommandWithArguments);
            if (tokens.Count == 0)
            {
                return RUN_FINGERPRINT_PREFIX + _runFingerprint;
            }

            var executableCandidates = new List<string>();
            var head = Path.GetFileName(tokens[0]) ?? tokens[0];
            if (string.Equals(head, Constants.DOTNET_MUXER, StringComparison.OrdinalIgnoreCase) &&
                tokens.Count >= 2 &&
                string.Equals(tokens[1], Constants.ILDASM_LABEL, StringComparison.OrdinalIgnoreCase))
            {
                executableCandidates.Add(tokens[0]);
                executableCandidates.Add(Constants.DOTNET_ILDASM);
                executableCandidates.Add(Path.Combine(UserDotnetToolsDirectory, Constants.DOTNET_ILDASM));
            }
            else
            {
                executableCandidates.Add(tokens[0]);
            }

            var fingerprints = new List<string>();
            foreach (var executableCandidate in executableCandidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var resolved = ResolveExecutablePath(executableCandidate);
                if (string.IsNullOrWhiteSpace(resolved) || !File.Exists(resolved))
                {
                    continue;
                }

                var fileInfo = new FileInfo(resolved);
                fingerprints.Add($"{Path.GetFileName(resolved)}@{fileInfo.Length}:{fileInfo.LastWriteTimeUtc.Ticks}");
            }

            if (fingerprints.Count == 0)
            {
                return RUN_FINGERPRINT_PREFIX + _runFingerprint;
            }

            return string.Join("|", fingerprints.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
        }

        private static string? ResolveExecutablePath(string command) => DisassemblerHelper.ResolveExecutablePath(command);

        /// <summary>
        /// Launches the command, waits for exit, and returns exit code / stdout / stderr.
        /// Returns the exception instead of throwing when the process cannot start.
        /// When <paramref name="timeoutSeconds"/> is positive and the process exceeds it, the process is killed
        /// and a <see cref="TimeoutException"/> is returned.
        /// 指定コマンドを起動して終了を待ち、終了コードと標準出力/標準エラーを返します。
        /// 起動失敗時は例外をタプルに含めて返します。
        /// <paramref name="timeoutSeconds"/> が正の値でプロセスが制限時間を超えた場合、プロセスを強制終了し
        /// <see cref="TimeoutException"/> を返します。
        /// </summary>
        private static async Task<(int ExitCode, string? Stdout, string? Stderr, Exception? Error)> RunProcessAsync(string disassembleCommand, string workingDirectoryAbsolutePath, string[] args, int timeoutSeconds = 0)
        {
            try
            {
                var processStartInfo = new ProcessStartInfo
                {
                    FileName = DisassemblerHelper.ResolveLaunchFileName(disassembleCommand),
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = workingDirectoryAbsolutePath
                };
                foreach (var arg in args)
                {
                    processStartInfo.ArgumentList.Add(arg);
                }

                using var process = new Process { StartInfo = processStartInfo };
                process.Start();
                var outTask = process.StandardOutput.ReadToEndAsync();
                var errTask = process.StandardError.ReadToEndAsync();

                if (timeoutSeconds > 0)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
                    try
                    {
                        await process.WaitForExitAsync(cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        // Timeout — kill the process / タイムアウト — プロセスを強制終了
#pragma warning disable CA1031 // best-effort process kill / ベストエフォートのプロセス強制終了
                        try { process.Kill(entireProcessTree: true); } catch { /* best effort / ベストエフォート */ }
#pragma warning restore CA1031
                        return (ExitCode: int.MinValue, Stdout: null, Stderr: null,
                            Error: new TimeoutException($"Disassembler process '{disassembleCommand}' timed out after {timeoutSeconds} seconds. To increase the limit, set DisassemblerTimeoutSeconds in config.json (current: {timeoutSeconds})."));
                    }
                }
                else
                {
                    await process.WaitForExitAsync();
                }

                await Task.WhenAll(outTask, errTask);
                var stdOutput = outTask.Result;
                var errorOutput = errTask.Result;
                return (ExitCode: process.ExitCode, Stdout: stdOutput, Stderr: errorOutput, Error: null);
            }
            catch (Exception ex) when (ExceptionFilters.IsProcessExecutionRecoverable(ex))
            {
                return (ExitCode: int.MinValue, Stdout: null, Stderr: null, Error: ex);
            }
        }

        private static string UserDotnetToolsDirectory => DisassemblerHelper.UserDotnetToolsDirectory;

        private void RecordDisassemblerUsage(string disassembleCommand, string disassembleCommandAndItsVersionWithArguments, bool fromCache = false)
        {
            if (string.IsNullOrWhiteSpace(disassembleCommandAndItsVersionWithArguments))
            {
                return;
            }

            var toolName = NormalizeDisassemblerName(disassembleCommand);
            var version = ExtractVersionFromLabel(disassembleCommandAndItsVersionWithArguments);
            _fileDiffResultLists.RecordDisassemblerToolVersion(toolName, version, fromCache);
        }

        private static string NormalizeDisassemblerName(string disassembleCommand)
        {
            if (string.IsNullOrWhiteSpace(disassembleCommand))
            {
                return disassembleCommand;
            }

            var fileName = Path.GetFileName(disassembleCommand);
            if (string.Equals(fileName, Constants.DOTNET_MUXER, StringComparison.OrdinalIgnoreCase))
            {
                return Constants.DOTNET_ILDASM;
            }
            if (string.Equals(fileName, Constants.DOTNET_ILDASM, StringComparison.OrdinalIgnoreCase))
            {
                return Constants.DOTNET_ILDASM;
            }
            if (string.Equals(fileName, Constants.ILSPY_CMD, StringComparison.OrdinalIgnoreCase))
            {
                return Constants.ILSPY_CMD;
            }
            if (string.Equals(fileName, Constants.ILDASM_LABEL, StringComparison.OrdinalIgnoreCase))
            {
                return Constants.ILDASM_LABEL;
            }
            return fileName ?? disassembleCommand;
        }

        private static string? ExtractVersionFromLabel(string disassembleCommandAndItsVersionWithArguments)
        {
            if (string.IsNullOrWhiteSpace(disassembleCommandAndItsVersionWithArguments))
            {
                return null;
            }

            if (!disassembleCommandAndItsVersionWithArguments.EndsWith(")", StringComparison.Ordinal))
            {
                return null;
            }

            var prefixIndex = disassembleCommandAndItsVersionWithArguments.LastIndexOf(VERSION_LABEL_PREFIX, StringComparison.Ordinal);
            if (prefixIndex < 0)
            {
                return null;
            }

            var start = prefixIndex + VERSION_LABEL_PREFIX.Length;
            var end = disassembleCommandAndItsVersionWithArguments.Length - 1;
            if (start >= end)
            {
                return null;
            }

            return disassembleCommandAndItsVersionWithArguments.Substring(start, end - start).Trim();
        }

        private static bool AreSameDisassemblerVersion(string oldLabel, string newLabel)
        {
            var oldVersion = ExtractVersionFromLabel(oldLabel) ?? string.Empty;
            var newVersion = ExtractVersionFromLabel(newLabel) ?? string.Empty;
            return string.Equals(oldVersion, newVersion, StringComparison.OrdinalIgnoreCase);
        }
    }
}
