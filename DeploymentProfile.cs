using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BrainDeploy;

internal sealed record DeploymentProfile(string Repository, string Vault, string Branch, string GitHubUser)
{
    private static readonly Regex GitHubAddress = new(
        @"\A(?:(?:https://github\.com/|ssh://git@github\.com/|git@github\.com:))?(?<owner>[a-z0-9][a-z0-9-]{0,38})/(?<repo>[a-z0-9_.-]{1,100})/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string? CanonicalRemote(string address)
    {
        Match match = GitHubAddress.Match(address.Trim());
        if (!match.Success)
            return null;
        string repo = match.Groups["repo"].Value;
        if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            repo = repo[..^4];
        return repo is "" or "." or ".." ? null : $"git@github.com:{match.Groups["owner"].Value}/{repo}.git";
    }

    internal static bool SameRemote(string local, string configured)
    {
        string? expected = CanonicalRemote(configured);
        return expected is null ? local.Equals(configured, StringComparison.Ordinal)
            : expected.Equals(CanonicalRemote(local), StringComparison.OrdinalIgnoreCase);
    }

    internal static bool ValidBranch(string branch) => branch.Length is > 0 and <= 255 &&
        branch[0] != '-' && !branch.Contains("..", StringComparison.Ordinal) &&
        !branch.Contains("@{", StringComparison.Ordinal) && !branch.EndsWith('.') &&
        !branch.Any(character => char.IsControl(character) || char.IsWhiteSpace(character) || "~^:?*[\\".Contains(character)) &&
        branch.Split('/').All(part => part.Length > 0 && !part.StartsWith('.') && !part.EndsWith(".lock", StringComparison.Ordinal));

    public static DeploymentProfile Create(string repository, string vault, string branch, string githubUser)
    {
        string remote = CanonicalRemote(repository)
            ?? throw new InvalidOperationException(Localization.Text("请输入 github.com 的仓库链接，或填写「所有者/仓库名」。"));
        branch = branch.Trim();
        if (branch.Length > 0 && !ValidBranch(branch))
            throw new InvalidOperationException(Localization.Text("分支名无效。请填写远端分支名，例如 main 或 notes/team，也可留空使用远端默认分支。"));
        githubUser = githubUser.Trim();
        if (githubUser.Length > 0 && !Regex.IsMatch(githubUser, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z"))
            throw new InvalidOperationException(Localization.Text("请输入 GitHub 用户名，或留空使用 GitHub 实际识别的账号。"));

        string folder = vault.Trim();
        if (!Path.IsPathFullyQualified(folder) || folder.Length < 3 || folder[1] != ':' ||
            folder.AsSpan(2).Contains(':') || folder.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0)
            throw new InvalidOperationException(Localization.Text("请选择本机盘符下的完整文件夹路径，例如 C:\\Notes\\MyVault。"));
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (folder == Path.GetPathRoot(folder) || !Directory.Exists(Path.GetPathRoot(folder)))
            throw new InvalidOperationException(Localization.Text("请选择可用盘符下的文件夹，不能使用盘符根目录。"));

        return new(remote, folder, branch, githubUser);
    }

    public DeploymentSettings Apply(DeploymentSettings defaults) => defaults with
    { Repository = Repository, Vault = Vault, Branch = Branch, GitHubUser = GitHubUser };

    private static string FilePath(DeploymentSettings settings) => Path.Combine(settings.LocalAppData, "BrainDeploy", "profile.json");

    public static DeploymentProfile? Load(DeploymentSettings settings)
    {
        try
        {
            string path = FilePath(settings);
            return File.Exists(path) ? JsonSerializer.Deserialize<DeploymentProfile>(File.ReadAllText(path)) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public void Save(DeploymentSettings settings)
    {
        string path = FilePath(settings);
        string json = JsonSerializer.Serialize(this);
        if (File.Exists(path) && File.ReadAllText(path) == json)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string pending = Path.Combine(Path.GetDirectoryName(path)!, $"profile-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(pending, json);
            File.Move(pending, path, overwrite: true);
        }
        finally { File.Delete(pending); }
    }
}
