using System.Globalization;
using System.IO;

namespace BrainDeploy;

internal enum SyncOutcome { Current, Updated, LocalAhead, Diverged, UpdateBlocked, FetchFailed }

internal sealed record VaultCommit(string Hash, string Date, string Subject)
{
    public string Display => $"{Hash[..12]}  {Date}  {Subject}";
}

internal sealed record SyncReport(SyncOutcome Outcome, VaultCommit Local, VaultCommit? Remote,
    int? Ahead, int? Behind, IReadOnlyList<string> Changes, string Recent, string? Reason)
{
    public bool PrivateDirectoryLocked { get; init; }
    public bool NeedsRetry => Outcome is SyncOutcome.Diverged or SyncOutcome.UpdateBlocked or SyncOutcome.FetchFailed;

    public string Headline => Outcome switch
    {
        SyncOutcome.Current or SyncOutcome.Updated => Localization.Text("已拉取到 GitHub 的最新提交。"),
        SyncOutcome.LocalAhead => Localization.Text("本机已包含 GitHub 最新提交，还有本机提交待推送。"),
        SyncOutcome.Diverged => Localization.Text("本机与 GitHub 各自有新提交，已保留本机内容。"),
        SyncOutcome.UpdateBlocked => Localization.Text("Git 未能完成工作副本更新，请查看原因。"),
        _ => Localization.Text("未能获取 GitHub 的最新状态。")
    };

    public string Describe()
    {
        string source = Outcome == SyncOutcome.FetchFailed ? Localization.Text("上次记录的云端提交") : Localization.Text("本次获取的云端最新提交");
        string counts = Ahead is not null
            ? Localization.Text("待推送提交：{0}　待拉取提交：{1}", Ahead, Behind)
            : Localization.Text("待推送和待拉取的提交数暂不可用。");
        string worktree = Changes.Count == 0 ? Localization.Text("工作区干净") : string.Join(Environment.NewLine, Changes);
        return Localization.Text("{0}\n{1}\n\n本机提交\n{2}\n\n{3}\n未提交的变更：{4}\n{5}\n\n本机最近提交\n{6}", source, Remote?.Display ?? Localization.Text("暂无记录"), Local.Display, counts, Changes.Count, worktree, Recent);
    }
}

internal sealed class VaultSync(DeploymentSettings settings, Commands commands)
{
    private static readonly string[] ActiveOperations =
        ["MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "REBASE_HEAD", "rebase-apply", "rebase-merge", "sequencer", "BISECT_START"];

    private string CloudRef => $"refs/remotes/origin/{settings.Branch}";

    public async Task<SyncReport> UpdateAsync(string sshCommand, Func<string, Task> verifyPrivacyLayout)
    {
        CommandResult fetch;
        try
        {
            // Only update the single remote-tracking ref, even with a custom origin.fetch mapping.
            fetch = await commands.RunAsync(commands.GitExecutable,
                ["-C", settings.Vault, "-c", $"core.sshCommand={sshCommand}", "fetch", "--no-tags", "--no-prune",
                 "--no-prune-tags", "--no-recurse-submodules", "--refmap=", "origin", $"+refs/heads/{settings.Branch}:{CloudRef}"],
                timeout: TimeSpan.FromMinutes(10));
        }
        catch (TimeoutException error)
        {
            return await ReadAsync(SyncOutcome.FetchFailed, reason: error.Message);
        }
        if (fetch.ExitCode != 0)
            return await ReadAsync(SyncOutcome.FetchFailed, reason: Localization.Text("Git 获取云端提交失败（退出码 {0}）。\n{1}", fetch.ExitCode, fetch.Text));

        VaultCommit cloud = await ReadCommitAsync(CloudRef)
            ?? throw new InvalidOperationException(Localization.Text("本次获取结束，但 GitHub 分支没有可读取的提交。"));
        SyncReport first = await ReadAsync(SyncOutcome.Current, cloud);
        if (ActiveOperations.Any(name => File.Exists(Path.Combine(settings.Vault, ".git", name)) ||
            Directory.Exists(Path.Combine(settings.Vault, ".git", name))))
            return first with { Outcome = SyncOutcome.UpdateBlocked, Reason = Localization.Text("仓库中已有进行中的 Git 操作。请先完成或结束该操作再重试。") };
        if (first.Behind == 0)
            return first with { Outcome = first.Ahead == 0 ? SyncOutcome.Current : SyncOutcome.LocalAhead };
        if (first.Ahead > 0)
            return first with { Outcome = SyncOutcome.Diverged,
                Reason = Localization.Text("两边的提交历史已分叉。请在本机处理分叉并确认内容，再回来重试云端更新。") };

        CommandResult head = await GitAsync("branch", "--show-current");
        if (head.ExitCode != 0 || !head.Output.Equals(settings.Branch, StringComparison.Ordinal))
            return first with { Outcome = SyncOutcome.UpdateBlocked, Reason = Localization.Text("当前分支已改变。请切回向导指定的分支后重试。") };

        CommandResult merge;
        try
        {
            await verifyPrivacyLayout(cloud.Hash);
            merge = await commands.RunAsync(commands.GitExecutable,
                ["-C", settings.Vault, "-c", "submodule.recurse=false", "merge", "--ff-only", "--no-autostash",
                 "--no-overwrite-ignore", cloud.Hash], timeout: TimeSpan.FromMinutes(10));
        }
        catch (Exception error) when (error is TimeoutException or InvalidOperationException)
        {
            return await ReadAsync(SyncOutcome.UpdateBlocked, cloud, reason: error.Message);
        }
        if (merge.ExitCode != 0)
            return await ReadAsync(SyncOutcome.UpdateBlocked, cloud,
                Localization.Text("Git 拒绝快进更新。请检查本机文件或正在运行的同步后再重试。\n{0}", merge.Text));
        return await ReadAsync(SyncOutcome.Updated, cloud);
    }

    private async Task<SyncReport> ReadAsync(SyncOutcome outcome, VaultCommit? cloud = null, string? reason = null)
    {
        VaultCommit local = await ReadCommitAsync("HEAD")
            ?? throw new InvalidOperationException(Localization.Text("无法读取本机当前提交。"));
        cloud ??= await ReadCommitAsync(CloudRef);
        int? ahead = null;
        int? behind = null;
        if (cloud is not null)
        {
            CommandResult comparison = await GitAsync("rev-list", "--left-right", "--count", $"{local.Hash}...{cloud.Hash}");
            comparison.RequireSuccess(Localization.Text("比较本机和云端提交"));
            string[] counts = comparison.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (counts.Length != 2 || !int.TryParse(counts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int localOnly) ||
                !int.TryParse(counts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int remoteOnly))
                throw new InvalidOperationException(Localization.Text("未能解析本机与云端的提交数量。"));
            (ahead, behind) = (localOnly, remoteOnly);
        }

        CommandResult status = await GitAsync("--no-optional-locks", "status", "--porcelain=v1", "-z", "--untracked-files=all");
        status.RequireSuccess(Localization.Text("读取工作区状态"));
        CommandResult log = await GitAsync("log", "--no-show-signature", "--oneline", "-3");
        log.RequireSuccess(Localization.Text("读取本机最近提交"));
        return new(outcome, local, cloud, ahead, behind, DescribeChanges(status.RawOutput), log.Output, reason);
    }

    private async Task<VaultCommit?> ReadCommitAsync(string revision)
    {
        CommandResult commit = await GitAsync("show", "-s", "--no-show-signature", "--format=%H%x00%ci%x00%s", revision, "--");
        if (commit.ExitCode != 0)
            return null;
        string[] fields = commit.RawOutput.TrimEnd('\r', '\n').Split('\0', 3);
        if (fields.Length != 3 || fields[0].Length < 12)
            throw new InvalidOperationException(Localization.Text("Git 提交格式无法识别。"));
        return new(fields[0], fields[1], fields[2]);
    }

    internal static List<string> DescribeChanges(string porcelain)
    {
        string[] entries = porcelain.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var changes = new List<string>();
        for (int index = 0; index < entries.Length; index++)
        {
            string entry = entries[index];
            string status = entry[..2];
            if ((status.Contains('R') || status.Contains('C')) && index + 1 < entries.Length)
                changes.Add($"{status} {entries[++index]} → {entry[3..]}");
            else
                changes.Add(entry);
        }
        return changes;
    }

    private Task<CommandResult> GitAsync(params string[] args) => commands.GitAsync(["-C", settings.Vault, .. args]);
}
