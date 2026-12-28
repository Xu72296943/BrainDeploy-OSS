using System.Diagnostics;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BrainDeploy;

internal sealed class Deployment
{
    private readonly DeploymentSettings settings;
    private readonly Commands commands;
    private VaultUnlock? unlocker;
    private readonly ToolPaths tools;
    private readonly InstallationDetector detector;
    private readonly Dictionary<Package, SoftwareCheck> selectedSoftware = new();
    private readonly Dictionary<string, string> remembered;
    public InstallerPackages Packages { get; }
    public GitHubSsh Ssh { get; }
    public string Branch => Ssh.Branch ?? settings.Branch;
    public string? PrivateDirectory { get; private set; }
    public bool HasPrivateDirectory => PrivateDirectory is not null;

    public Deployment(DeploymentSettings settings)
    {
        this.settings = settings;
        tools = new(settings);
        commands = new(settings, tools);
        Ssh = new(settings, commands, tools);
        detector = new(settings, commands);
        Packages = new(settings, commands);
        remembered = ReadRememberedPaths();
    }

    public void CheckDrive()
    {
        if (!Directory.Exists(Path.GetPathRoot(settings.Vault)))
            throw new InvalidOperationException(Localization.Text("{0} 不可用。请先连接或准备知识库所在的盘符。", Path.GetPathRoot(settings.Vault)));
    }

    public async Task<string> PreflightAsync()
    {
        CheckDrive();
        SoftwareCheck git = await DetectAsync(Package.Git);
        SoftwareCheck crypt = await detector.DetectAsync(Package.Crypt, git.Git?.Git, remembered: RememberedPath(Package.Crypt));
        SoftwareCheck obsidian = await DetectAsync(Package.Obsidian);

        static string Status(string file) => File.Exists(file) ? Localization.Text("已找到") : Localization.Text("待准备");
        string repository = Directory.Exists(Path.Combine(settings.Vault, ".git")) ? Localization.Text("检查并续用现有仓库") : Localization.Text("克隆新仓库");
        string keyStatus = File.Exists(settings.RepoKey) ? Localization.Text("发现仓库内密钥，稍后检查解密状态") : Status(settings.KeyBackup);
        return string.Join(Environment.NewLine + Environment.NewLine, new[] { git.Describe(), crypt.Describe(), obsidian.Describe() }) +
            Environment.NewLine + Environment.NewLine +
            Localization.Text("SSH 密钥　{0}\n", (Ssh.ExistingPaths().Any() ? Localization.Text("已找到本机密钥") : Localization.Text("可从备份导入或生成"))) +
            Localization.Text("仓库　{0}\n", repository) +
            Localization.Text("git-crypt 密钥　{0}", keyStatus);
    }

    public Task<SoftwareCheck> DetectAsync(Package package, string? path = null) =>
        detector.DetectAsync(package, selectedSoftware.GetValueOrDefault(Package.Git)?.Git?.Git,
            selected: path, remembered: RememberedPath(package));

    public Task<SoftwareCheck> CheckAfterInstallAsync(Package package, VerifiedPackage verified) =>
        detector.DetectAsync(package, selectedSoftware.GetValueOrDefault(Package.Git)?.Git?.Git, installed: verified);

    public async Task<SoftwareCheck> InstallAndCheckAsync(Package package, VerifiedPackage verified)
    {
        await Packages.InstallAsync(package, verified);
        return await CheckAfterInstallAsync(package, verified);
    }

    public void UseSoftware(SoftwareCheck software)
    {
        if (software.State != InstallationState.Usable || software.Path is null)
            throw new InvalidOperationException(Localization.Text("请先通过软件检测。"));
        selectedSoftware[software.Package] = software;
        if (software.Package == Package.Git)
            tools.Git = software.Git ?? throw new InvalidOperationException(Localization.Text("Git 配套工具未通过检测。"));
        else if (software.Package == Package.Crypt)
            tools.GitCrypt = software.Path;
        else
            tools.Obsidian = software.Path;
        RememberPath(software.Package, software.Path);
    }

    public string SoftwareSummary() => string.Join(Environment.NewLine, selectedSoftware.Values
        .Select(check => $"{check.Package.Name} {check.Version} · {check.Path}"));

    private string PreferencesFile => Path.Combine(settings.LocalAppData, "BrainDeploy", "software.json");
    private string? RememberedPath(Package package) => remembered.GetValueOrDefault(package.Executable);

    private Dictionary<string, string> ReadRememberedPaths()
    {
        try
        {
            return File.Exists(PreferencesFile)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(PreferencesFile)) ?? new()
                : new();
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { return new(); }
    }

    private void RememberPath(Package package, string path)
    {
        string defaultPath = package == Package.Git ? settings.Git : package == Package.Crypt ? settings.GitCrypt : settings.Obsidian;
        if (path.Equals(defaultPath, StringComparison.OrdinalIgnoreCase))
        {
            if (!remembered.Remove(package.Executable))
                return;
        }
        else
        {
            if (path.Equals(RememberedPath(package), StringComparison.OrdinalIgnoreCase))
                return;
            remembered[package.Executable] = path;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(PreferencesFile)!);
        string pending = PreferencesFile + ".tmp";
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(remembered));
            File.Move(pending, PreferencesFile, overwrite: true);
        }
        finally { File.Delete(pending); }
    }

    public void EnsureGitOnUserPath()
    {
        string directory = Path.GetDirectoryName(tools.Git.Git)!;
        string? machine = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine);
        string? user = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User);
        bool hasGit = $"{machine};{user}".Split(';', StringSplitOptions.TrimEntries)
            .Any(entry => Environment.ExpandEnvironmentVariables(entry.Trim('"')).TrimEnd('\\', '/')
                .Equals(directory, StringComparison.OrdinalIgnoreCase));
        if (!hasGit)
            Environment.SetEnvironmentVariable("Path",
                string.IsNullOrWhiteSpace(user) ? directory : $"{directory};{user.Trim(';')}",
                EnvironmentVariableTarget.User);
    }

    private static string PortablePath(string path) => path.Replace('\\', '/');
    public async Task<string> PrepareRepositoryAsync()
    {
        if (!DeploymentProfile.ValidBranch(Branch))
            throw new InvalidOperationException(Localization.Text("请先完成 GitHub 验证，确认可同步的分支。"));
        if (DeploymentProfile.CanonicalRemote(settings.Repository) is not null && Ssh.Account is null)
            throw new InvalidOperationException(Localization.Text("请先验证所选仓库的 GitHub 访问权限。"));
        string gitFolder = Path.Combine(settings.Vault, ".git");
        bool existing = Directory.Exists(gitFolder);
        if (!existing && (File.Exists(settings.Vault) ||
            Directory.Exists(settings.Vault) && Directory.EnumerateFileSystemEntries(settings.Vault).Any()))
            throw new InvalidOperationException(Localization.Text("{0} 已存在且非空，但没有可续用的 .git 目录。请先检查该目录。", settings.Vault));

        if (!existing)
        {
            CommandResult clone = await commands.RunAsync(tools.Git.Git,
                ["-c", $"core.sshCommand={Ssh.Command}", "-c", "filter.git-crypt.required=false",
                 "-c", "filter.git-crypt.smudge=", "-c", "filter.git-crypt.clean=", "-c", "filter.git-crypt.process=",
                 "clone", "--branch", Branch, "--single-branch", "--config", "core.sparseCheckout=false",
                 "--", settings.Repository, settings.Vault],
                timeout: TimeSpan.FromMinutes(15));
            clone.RequireSuccess(Localization.Text("克隆知识库"));
        }

        await VerifyRepositoryAsync();
        PrivateDirectory = await ReadPrivateDirectoryAsync("HEAD");
        unlocker = PrivateDirectory is { } directory ? new(settings, commands, tools, directory) : null;
        await VerifySparseCheckoutAsync();
        await RememberSafeDirectoryAsync();

        if (DeploymentProfile.CanonicalRemote(settings.Repository) is not null)
            await SetLocalAsync("remote.origin.url", settings.Repository);
        await SetLocalAsync("core.sshCommand", Ssh.Command);
        if (!HasPrivateDirectory)
            return existing ? Localization.Text("现有仓库已验证。") : Localization.Text("仓库已克隆。");

        string filter = $"\"{PortablePath(tools.GitCrypt)}\"";
        await SetLocalAsync("filter.git-crypt.smudge", $"{filter} smudge");
        await SetLocalAsync("filter.git-crypt.clean", $"{filter} clean");
        await SetLocalAsync("filter.git-crypt.required", "true");
        await SetLocalAsync("diff.git-crypt.textconv", $"{filter} diff");
        return existing ? Localization.Text("已验证现有仓库并检查过滤器配置。解密通过后更新远端。") : Localization.Text("仓库已克隆，过滤器配置已验证。");
    }

    private string SafeDirectory => $"safe.directory={PortablePath(settings.Vault)}";

    private Task<CommandResult> VaultGitAsync(params string[] args) => commands.GitAsync(["-C", settings.Vault, "-c", SafeDirectory, .. args]);

    private async Task RememberSafeDirectoryAsync()
    {
        CommandResult safe = await commands.GitAsync("config", "--global", "--null", "--get-all", "safe.directory");
        if (safe.ExitCode is not (0 or 1))
            safe.RequireSuccess(Localization.Text("读取安全目录配置"));
        // An empty value resets the list. Only entries after the last reset count.
        string[] entries = safe.Output.Length == 0 ? [] : safe.Output[..^1].Split('\0');
        string path = PortablePath(settings.Vault);
        if (!entries.Skip(Array.LastIndexOf(entries, "") + 1).Contains(path, StringComparer.Ordinal))
            (await commands.GitAsync("config", "--global", "--add", "safe.directory", path))
                .RequireSuccess(Localization.Text("添加安全目录"));
    }

    private async Task VerifyRepositoryAsync()
    {
        CommandResult root = await VaultGitAsync("rev-parse", "--show-toplevel");
        root.RequireSuccess(Localization.Text("检查本地仓库"));
        if (!PortablePath(root.Output).Equals(PortablePath(settings.Vault), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(Localization.Text("仓库工作区位置不匹配。请检查 {0} 的 Git 配置。", settings.Vault));
        CommandResult origin = await VaultGitAsync("remote", "get-url", "--all", "origin");
        CommandResult push = await VaultGitAsync("remote", "get-url", "--push", "--all", "origin");
        CommandResult branch = await VaultGitAsync("branch", "--show-current");
        if (origin.ExitCode != 0 || !DeploymentProfile.SameRemote(origin.Output, settings.Repository) ||
            push.ExitCode != 0 || !DeploymentProfile.SameRemote(push.Output, settings.Repository) ||
            branch.ExitCode != 0 || !branch.Output.Equals(Branch, StringComparison.Ordinal))
            throw new InvalidOperationException(Localization.Text("请确认本机仓库的拉取、推送远端均唯一指向 {0}，且当前处于 {1} 分支。向导保留了原有仓库配置和内容。", settings.Repository, Branch));
    }

    private async Task VerifySparseCheckoutAsync()
    {
        CommandResult sparse = await VaultGitAsync("config", "--type=bool", "--get", "core.sparseCheckout");
        if (sparse.ExitCode is not (0 or 1))
            sparse.RequireSuccess(Localization.Text("检查仓库检出范围"));
        if (sparse.Output == "true" && unlocker?.HasSyncOnlyPatterns() != true)
            throw new InvalidOperationException(Localization.Text("当前仓库启用了其他稀疏检出配置。请在处理本地改动后关闭稀疏检出，再运行向导。"));
    }

    private async Task<string?> ReadPrivateDirectoryAsync(string revision)
    {
        CommandResult tree = await VaultGitAsync("ls-tree", "-r", "-z", "--name-only", revision);
        tree.RequireSuccess(Localization.Text("读取仓库文件清单"));
        using var paths = new MemoryStream(Encoding.UTF8.GetBytes(tree.RawOutput));
        CommandResult attributes = await commands.RunAsync(commands.GitExecutable,
            ["-C", settings.Vault, "-c", SafeDirectory, "check-attr", $"--source={revision}", "-z", "--stdin", "filter"], input: paths);
        attributes.RequireSuccess(Localization.Text("检查仓库的加密文件属性"));
        string[] fields = attributes.RawOutput.Split('\0');
        string? directory = null;
        var encryptedFiles = new HashSet<string>(StringComparer.Ordinal);
        var unencryptedFiles = new List<string>();
        for (int index = 0; index + 2 < fields.Length; index += 3)
        {
            string file = fields[index];
            string filter = fields[index + 2];
            if (filter == "git-crypt")
            {
                int separator = file.IndexOf('/');
                string? top = separator > 0 ? file[..separator] : null;
                if (top is null || top == "." || top == ".." || top.EndsWith('.') || top.EndsWith(' ') ||
                    top.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || directory is not null && top != directory)
                    throw new InvalidOperationException(Localization.Text("向导支持把默认 git-crypt 密钥保护的文件放在同一个顶层目录中。"));
                directory = top;
                encryptedFiles.Add(file);
            }
            else if (filter.StartsWith("git-crypt", StringComparison.Ordinal))
                throw new InvalidOperationException(Localization.Text("仓库使用了向导暂未支持的 git-crypt 命名密钥。请在 Git 中管理该加密配置。"));
            else
                unencryptedFiles.Add(file);
        }
        if (directory is not null && (!encryptedFiles.Contains(directory + "/README.md") ||
            unencryptedFiles.Any(file => file.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException(Localization.Text("私人目录的加密属性不完整。请先检查 .gitattributes 与私人目录的 README.md。"));
        return directory;
    }

    private async Task VerifyFetchedPrivacyLayoutAsync(string revision)
    {
        if (await ReadPrivateDirectoryAsync(revision) != PrivateDirectory)
            throw new InvalidOperationException(Localization.Text("云端更新改变了仓库的加密范围。请先确认新的加密布局，再更新本机工作副本。"));
    }

    private async Task SetLocalAsync(string name, string value)
    {
        CommandResult current = await VaultGitAsync("config", "--local", "--get-all", name);
        if (current.ExitCode is not (0 or 1))
            current.RequireSuccess(Localization.Text("读取 {0}", name));
        if (current.Output != value)
            (await VaultGitAsync("config", "--local", "--replace-all", name, value)).RequireSuccess(Localization.Text("配置 {0}", name));
    }

    public Task<bool> IsUnlockedAsync() => unlocker?.IsUnlockedAsync() ?? Task.FromResult(false);
    public Task<bool> IsSyncOnlyAsync() => unlocker?.IsSyncOnlyAsync() ?? Task.FromResult(false);
    public Task UnlockAsync(string key) => RequirePrivateDirectory().UnlockAsync(key);
    public Task EnableSyncOnlyAsync() => RequirePrivateDirectory().EnableSyncOnlyAsync();

    private VaultUnlock RequirePrivateDirectory() => unlocker
        ?? throw new InvalidOperationException(Localization.Text("请先检查仓库并确认可用的 git-crypt 私人目录。"));

    private async Task RequireUnlockedAsync()
    {
        if (!await IsUnlockedAsync())
            throw new InvalidOperationException(Localization.Text("请先选择仅同步模式，或使用备份密钥解锁私人目录。"));
    }

    public async Task<SyncReport> FinishAsync()
    {
        await VerifyRepositoryAsync();
        await VerifySparseCheckoutAsync();
        bool syncOnly = HasPrivateDirectory && await IsSyncOnlyAsync();
        if (syncOnly)
            await RequirePrivateDirectory().VerifySyncOnlyAsync();
        else if (HasPrivateDirectory)
            await RequireUnlockedAsync();
        var sync = new VaultSync(settings with { Branch = Branch }, commands);
        SyncReport result = await sync.UpdateAsync(Ssh.Command, VerifyFetchedPrivacyLayoutAsync);
        if (syncOnly)
            await RequirePrivateDirectory().VerifySyncOnlyAsync();
        else if (HasPrivateDirectory)
            await RequireUnlockedAsync();
        return result with { PrivateDirectoryLocked = syncOnly };
    }

    public bool ObsidianIsRunning()
    {
        Process[] windows = Process.GetProcessesByName("Obsidian");
        foreach (Process process in windows)
            process.Dispose();
        return windows.Length > 0;
    }

    public bool IsObsidianVaultOpen() => CheckObsidianWindow().VaultTitle && CanIdentifyVaultByTitle();

    public async Task<bool> OpenObsidianAsync()
    {
        if (IsObsidianVaultOpen())
            return true;
        if (ObsidianIsRunning())
            throw new InvalidOperationException(Localization.Text("请先在系统托盘完全退出 Obsidian，再点击打开知识库。"));
        string vaultId = RegisterObsidianVault();
        bool uniqueTitle = CanIdentifyVaultByTitle();
        long? previouslyOpen = ReadVaultOpenTime(vaultId);
        var start = new ProcessStartInfo(tools.Obsidian) { UseShellExecute = false };
        start.Environment["PATH"] = commands.WithGitPath(Environment.GetEnvironmentVariable("PATH"));
        start.ArgumentList.Add("obsidian://open?vault=" + Uri.EscapeDataString(vaultId));
        using Process launcher = Process.Start(start) ?? throw new InvalidOperationException(Localization.Text("无法启动 Obsidian。"));

        bool windowReady = false;
        for (int attempt = 0; attempt < 20; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            (windowReady, bool vaultTitle) = CheckObsidianWindow();
            long? openTime = ReadVaultOpenTime(vaultId);
            if (windowReady && (vaultTitle && uniqueTitle || openTime is not null && openTime != previouslyOpen))
                return true;
            if (!windowReady && launcher.HasExited && launcher.ExitCode != 0)
                throw new InvalidOperationException(Localization.Text("Obsidian 启动后退出（退出码 {0}）。", launcher.ExitCode));
        }
        if (!windowReady)
            throw new InvalidOperationException(Localization.Text("Obsidian 在 20 秒内未显示窗口。请重试启动，或关闭残留进程后修复安装。"));
        return false;
    }

    private (bool WindowReady, bool VaultTitle) CheckObsidianWindow()
    {
        Process[] processes = Process.GetProcessesByName("Obsidian");
        string name = Path.GetFileName(settings.Vault);
        try
        {
            bool windowReady = false;
            foreach (Process process in processes)
            {
                try
                {
                    if (process.MainWindowHandle != IntPtr.Zero &&
                        string.Equals(process.MainModule?.FileName, tools.Obsidian, StringComparison.OrdinalIgnoreCase))
                    {
                        windowReady = true;
                        if (MatchesObsidianVaultTitle(process.MainWindowTitle, name))
                            return (true, true);
                    }
                }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException) { }
            }
            return (windowReady, false);
        }
        finally
        {
            foreach (Process process in processes)
                process.Dispose();
        }
    }

    internal static bool MatchesObsidianVaultTitle(string title, string vaultName)
    {
        string[] parts = title.Split(" - ", StringSplitOptions.TrimEntries);
        return parts.Length >= 2 && parts[^2].Equals(vaultName, StringComparison.OrdinalIgnoreCase) &&
            Regex.IsMatch(parts[^1], @"\AObsidian(?: v?\d+(?:\.\d+)+(?:[-+][\w.+-]+)?)?\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    internal bool CanIdentifyVaultByTitle()
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(settings.ObsidianPreferences))?["vaults"] is not JsonObject vaults)
                return false;
            string expectedPath = PortablePath(settings.Vault).TrimEnd('/');
            string name = Path.GetFileName(expectedPath);
            string[] matchingPaths = vaults.Select(vault => vault.Value).OfType<JsonObject>()
                .Select(vault => vault["path"] is JsonValue path && path.TryGetValue(out string? location) &&
                    location is not null ? PortablePath(location).TrimEnd('/') : "")
                .Where(path => Path.GetFileName(path).Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
            return matchingPaths.Length == 1 && matchingPaths[0].Equals(expectedPath, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private long? ReadVaultOpenTime(string vaultId)
    {
        try
        {
            var preferences = JsonNode.Parse(File.ReadAllText(settings.ObsidianPreferences));
            JsonNode? vault = preferences?["vaults"]?[vaultId];
            return vault?["open"]?.GetValue<bool>() == true ? vault["ts"]?.GetValue<long>() : null;
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or FormatException) { return null; }
    }

    internal string RegisterObsidianVault()
    {
        string file = settings.ObsidianPreferences;
        JsonNode? parsed;
        try { parsed = File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file)) : new JsonObject(); }
        catch (JsonException) { throw new InvalidOperationException(Localization.Text("Obsidian 库列表无法读取。请在 Obsidian 的库管理器中打开 {0}。", settings.Vault)); }
        if (parsed is not JsonObject preferences || preferences["vaults"] is not (null or JsonObject))
            throw new InvalidOperationException(Localization.Text("Obsidian 库列表格式无法识别。请在 Obsidian 的库管理器中打开 {0}。", settings.Vault));

        var vaults = preferences["vaults"] as JsonObject ?? new JsonObject();
        foreach ((string id, JsonNode? value) in vaults)
        {
            if (value is JsonObject entry && entry["path"] is JsonValue path && path.TryGetValue(out string? location) &&
                location is not null && PortablePath(location).TrimEnd('/').Equals(PortablePath(settings.Vault), StringComparison.OrdinalIgnoreCase))
                return id;
        }

        string vaultId = Guid.NewGuid().ToString("N")[..16];
        vaults.Add(vaultId, new JsonObject
        {
            ["path"] = settings.Vault,
            ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
        if (preferences["vaults"] is null)
            preferences["vaults"] = vaults;
        string directory = Path.GetDirectoryName(file)!;
        Directory.CreateDirectory(directory);
        string pending = Path.Combine(directory, $"brain-vault-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(pending, preferences.ToJsonString());
            File.Move(pending, file, overwrite: true);
        }
        finally { File.Delete(pending); }
        return vaultId;
    }
}
