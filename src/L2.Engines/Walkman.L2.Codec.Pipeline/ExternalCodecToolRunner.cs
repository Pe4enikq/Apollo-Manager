using System.ComponentModel;
using System.Diagnostics;

namespace Walkman.L2.Codec.Pipeline;

/// <summary>
/// Isolated out-of-process runner for external LGPL/ISC codec CLIs (atracdenc.exe, vgmstream-cli.exe).
/// </summary>
internal static class ExternalCodecToolRunner
{
    public static string ResolveToolExecutable(string toolSubFolder, string executableName)
    {
        string[] searchRoots =
        [
            AppContext.BaseDirectory,
            Directory.GetCurrentDirectory()
        ];

        foreach (var start in searchRoots)
        {
            var current = new DirectoryInfo(start);
            while (current is not null)
            {
                string directTool = Path.Combine(current.FullName, "tools", toolSubFolder, executableName);
                if (File.Exists(directTool))
                {
                    return directTool;
                }

                current = current.Parent;
            }
        }

        throw new FileNotFoundException(
            $"External codec tool '{executableName}' was not found under /tools/{toolSubFolder}/.");
    }

    public static async Task RunProcessAsync(string exePath, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        using var process = StartBelowNormalProcess(exePath, arguments);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(5));
        CancellationToken effectiveCt = timeoutCts.Token;

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(effectiveCt);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(effectiveCt);

        try
        {
            await process.WaitForExitAsync(effectiveCt).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"External tool '{Path.GetFileName(exePath)}' exited with code {process.ExitCode}. Stderr: {stderr} Stdout: {stdout}");
            }
        }
        finally
        {
            TerminateProcessTreeBestEffort(process);
        }
    }

    public static async Task<byte[]> RunProcessStdoutBytesAsync(string exePath, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        using var process = StartBelowNormalProcess(exePath, arguments);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(5));
        CancellationToken effectiveCt = timeoutCts.Token;

        using var stdoutMs = new MemoryStream(capacity: 262144);
        Task copyStdoutTask = process.StandardOutput.BaseStream.CopyToAsync(stdoutMs, bufferSize: 65536, effectiveCt);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(effectiveCt);

        try
        {
            await Task.WhenAll(copyStdoutTask, stderrTask).ConfigureAwait(false);
            await process.WaitForExitAsync(effectiveCt).ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"External tool '{Path.GetFileName(exePath)}' exited with code {process.ExitCode}. Stderr: {stderr}");
            }

            return stdoutMs.ToArray();
        }
        finally
        {
            TerminateProcessTreeBestEffort(process);
        }
    }

    private static Process StartBelowNormalProcess(string exePath, IReadOnlyList<string> arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (string arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to launch external codec process '{exePath}'.");

        // Keep external codec CLIs (vgmstream-cli.exe, atracdenc.exe) at BelowNormal so UI, audio playback,
        // and USB transfers remain responsive even under multi-worker saturation.
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (InvalidOperationException)
        {
            // Process may exit before priority adjustment completes.
        }
        catch (Win32Exception)
        {
            // Best-effort OS priority lowering; ignore exit/access races.
        }

        return process;
    }

    private static void TerminateProcessTreeBestEffort(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3000);
            }
        }
        catch
        {
            // Best-effort process tree termination on cancellation, timeout, or exception.
        }
    }
}
