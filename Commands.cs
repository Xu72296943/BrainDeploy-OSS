using System.Diagnostics;
using System.IO;
using System.Text;

namespace BrainDeploy;

internal sealed record CommandResult(int ExitCode, string RawOutput, string RawError)
{
    public string Output => RawOutput.Trim();
    public string Error => RawError.Trim();
    public string Text => string.Join(Environment.NewLine, new[] { Output, Error }.Where(s => s.Length != 0));

    public void RequireSuccess(string action)
    {
        if (ExitCode != 0)
            throw new InvalidOperationException(Localization.Text("{0}失败（退出码 {1}）。\n{2}", action, ExitCode, Text));
    }
}

internal sealed class Commands(DeploymentSettings settings, ToolPaths? activePaths = null)
{
    private readonly ToolPaths tools = activePaths ?? new(settings);

    public string WithGitPath(string? path, string? gitExecutable = null) =>
        Path.GetDirectoryName(gitExecutable ?? tools.Git.Git) + ";" + path;

    public async Task<CommandResult> RunAsync(
        string executable, IEnumerable<string> arguments, string? workingDirectory = null,
        TimeSpan? timeout = null, CancellationToken cancellation = default,
        Stream? input = null, bool discardOutput = false, string? gitExecutable = null, Stream? outputStream = null)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory ?? Environment.SystemDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = input is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (input is not null)
            start.StandardInputEncoding = new UTF8Encoding(false);
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);

        // A shell or editor may inject transient Git configuration into its children.
        foreach (string name in start.Environment.Keys.Where(name =>
            name.StartsWith("GIT_CONFIG", StringComparison.OrdinalIgnoreCase) ||
            name is "GIT_DIR" or "GIT_WORK_TREE" or "GIT_INDEX_FILE" or "GIT_COMMON_DIR" or
                "GIT_SSH" or "GIT_SSH_COMMAND" or "GIT_SSH_VARIANT" or "GIT_EXEC_PATH").ToArray())
            start.Environment.Remove(name);
        start.Environment.TryGetValue("PATH", out string? path);
        start.Environment["PATH"] = WithGitPath(path, gitExecutable);
        start.Environment["HOME"] = settings.Home;
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_PAGER"] = "cat";
        start.Environment["LC_ALL"] = "C";

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException(Localization.Text("无法启动 {0}。", Path.GetFileName(executable)));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));
        Task<string> output = ReadOutputAsync(process, discardOutput, outputStream, limit.Token);
        Task<string> error = process.StandardError.ReadToEndAsync(limit.Token);
        try
        {
            if (input is not null)
            {
                using var stdin = process.StandardInput;
                try { await input.CopyToAsync(stdin.BaseStream, limit.Token); }
                catch (IOException) when (process.HasExited) { }
            }
            await process.WaitForExitAsync(limit.Token);
            return new(process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
            await process.WaitForExitAsync();
            cancellation.ThrowIfCancellationRequested();
            throw new TimeoutException(Localization.Text("{0} 未在规定时间内完成。请检查网络或本机环境后重试。", Path.GetFileName(executable)));
        }
    }

    private static async Task<string> ReadOutputAsync(Process process, bool discard, Stream? outputStream, CancellationToken cancellation)
    {
        if (!discard && outputStream is null)
            return await process.StandardOutput.ReadToEndAsync(cancellation);
        await process.StandardOutput.BaseStream.CopyToAsync(outputStream ?? Stream.Null, cancellation);
        return "";
    }

    public string GitExecutable => tools.Git.Git;
    public Task<CommandResult> GitAsync(params string[] arguments) => RunAsync(GitExecutable, arguments);
}
