using System.Diagnostics;
using System.Text;

namespace PcAgent;

public sealed class TerminalService
{
    public string WorkingDirectory { get; private set; } =
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public bool SetWorkingDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var full = Path.GetFullPath(path);
        if (!Directory.Exists(full)) return false;
        WorkingDirectory = full;
        return true;
    }

    public async Task<TerminalResult> ExecuteAsync(string shell, string command, CancellationToken ct)
    {
        var trimmed = command.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return new TerminalResult("", "", 0, WorkingDirectory);

        // Handle simple 'cd <dir>' directly so directory persists across commands
        if (trimmed.StartsWith("cd ", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.Contains("&&") && !trimmed.Contains(";"))
        {
            var target = trimmed[3..].Trim().Trim('"');
            var resolved = Path.IsPathRooted(target) ? target : Path.GetFullPath(Path.Combine(WorkingDirectory, target));
            if (Directory.Exists(resolved))
            {
                WorkingDirectory = resolved;
                return new TerminalResult("", "", 0, WorkingDirectory);
            }
            return new TerminalResult("", $"Directory not found: {resolved}", 1, WorkingDirectory);
        }

        var isPs = string.Equals(shell, "ps", StringComparison.OrdinalIgnoreCase);
        var psi = new ProcessStartInfo
        {
            FileName = isPs ? "powershell.exe" : "cmd.exe",
            Arguments = isPs
                ? $"-NoProfile -NonInteractive -Command \"{trimmed.Replace("\"", "\\\"")}\""
                : $"/c {trimmed}",
            WorkingDirectory = WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = Process.Start(psi);
        if (proc is null)
            return new TerminalResult("", "Failed to start shell.", 1, WorkingDirectory);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        try
        {
            var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);

            var stdout = Truncate(await outTask, 24_000);
            var stderr = Truncate(await errTask, 8_000);
            return new TerminalResult(stdout, stderr, proc.ExitCode, WorkingDirectory);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return new TerminalResult("", "Command timed out after 15s.", -1, WorkingDirectory);
        }
    }

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..max] + "\n...[truncated]";
}

public sealed record TerminalResult(string Stdout, string Stderr, int ExitCode, string Cwd);
