using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

namespace BrainDeploy;

internal sealed record SshIdentity(string Path, string PublicKey, string Fingerprint, bool NeedsAgent);
internal sealed record SshBackup(string PrivateKey, string? PublicKey);
internal enum SshAccess { Ready, Rejected, WrongAccount, RepositoryUnavailable, NeedsAgent, ConnectionFailed }
internal sealed record SshCheck(SshAccess Status, string Detail, string? Command = null, string? Account = null, string? Branch = null);

internal sealed class GitHubSsh(DeploymentSettings settings, Commands commands, ToolPaths tools)
{
    private const string KeyName = "id_ed25519";
    private const string PublicType = "ssh-ed25519";
    private const int MaxKeyFileBytes = 64 * 1024;
    private string? selectedCommand;

    public string Command => selectedCommand ?? BuildCommand(tools.Git.Ssh, settings.SshKey);
    public string? Branch { get; private set; }
    public string? Account { get; private set; }

    private string Marker(string name) => name + "-" + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(settings.Repository.ToUpperInvariant())));

    public IEnumerable<string> ExistingPaths() =>
        new[] { ReadStoredPath(Marker("active")), ReadStoredPath(Marker("pending")), ReadStoredPath("active"),
                ReadStoredPath("pending"), settings.SshKey }
            .OfType<string>().Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase);

    public async Task PrepareHostAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(settings.KnownHosts)!);
        string hostLine = DeploymentSettings.GitHubHostKey + "\n";
        if (!File.Exists(settings.KnownHosts) || await File.ReadAllTextAsync(settings.KnownHosts) != hostLine)
            await File.WriteAllTextAsync(settings.KnownHosts, hostLine, Encoding.ASCII);
    }

    public Task<SshIdentity> ReadExistingAsync(string path) => ReadIdentityAsync(path, null);

    public static SshBackup FindBackup(string directory)
    {
        string nested = Path.Combine(directory, ".ssh");
        string[] folders = Directory.Exists(nested) ? [directory, nested] : [directory];
        string[] common = folders.Select(folder => Path.Combine(folder, KeyName)).Where(File.Exists).ToArray();
        if (common.Length == 1)
            return WithAdjacentPublic(common[0]);
        if (common.Length > 1)
            throw new InvalidOperationException(Localization.Text("此备份包含多份 id_ed25519。请直接选择你要使用的私钥文件。"));

        string[] pairs = folders.SelectMany(folder => Directory.EnumerateFiles(folder, "*.pub"))
            .Select(path => path[..^4]).Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return pairs.Length switch
        {
            1 => WithAdjacentPublic(pairs[0]),
            0 => throw new InvalidOperationException(Localization.Text("未找到 id_ed25519 或成对的密钥文件。若备份使用自定义文件名，请直接选择私钥。")),
            _ => throw new InvalidOperationException(Localization.Text("此备份包含多对密钥。请直接选择你要使用的私钥文件。"))
        };
    }

    private static SshBackup WithAdjacentPublic(string path) =>
        new(path, File.Exists(path + ".pub") ? path + ".pub" : null);

    public Task<SshIdentity> ImportAsync(SshBackup backup) => CreateManagedAsync(async path =>
    {
        await using var input = File.OpenRead(backup.PrivateKey);
        CheckKeyFileSize(input.Length, Localization.Text("SSH 私钥"));
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await input.CopyToAsync(output);
    }, backup.PublicKey);

    public Task<SshIdentity> GenerateAsync() => CreateManagedAsync(async path =>
    {
        CommandResult generated = await commands.RunAsync(tools.Git.SshKeygen,
            ["-q", "-t", "ed25519", "-C", "brain-deploy", "-f", path, "-N", ""]);
        if (generated.ExitCode != 0)
            throw new InvalidOperationException(Localization.Text("OpenSSH 未能生成密钥。请检查用户目录的写入权限。"));
    }, null);

    public async Task<SshCheck> CheckAsync(SshIdentity identity, CancellationToken cancellation = default)
    {
        try
        {
            string? client = identity.NeedsAgent ? await FindAgentClientAsync(identity.Fingerprint, cancellation) : tools.Git.Ssh;
            if (client is null)
                return new(SshAccess.NeedsAgent, Localization.Text("这把私钥有口令。请通过本机 OpenSSH 的 ssh-agent 加载私钥，再点「重新验证」。"));

            CommandResult auth = await commands.RunAsync(client, [.. Options(identity.Path), "-T", "git@github.com"],
                timeout: TimeSpan.FromSeconds(10), cancellation: cancellation);
            Match authenticated = Regex.Match(auth.Text, @"(?:^|\n)Hi (?<account>[A-Za-z0-9_.\-/]+)! You've successfully authenticated,",
                RegexOptions.CultureInvariant);
            if (authenticated.Success)
            {
                string account = authenticated.Groups["account"].Value;
                if (settings.GitHubUser.Length > 0 && !account.Equals(settings.GitHubUser, StringComparison.OrdinalIgnoreCase))
                    return new(SshAccess.WrongAccount, Localization.Text("GitHub 识别的身份是 {0}，与配置的 {1} 不一致。请选择另一把密钥，或返回修改预期账号。", account, settings.GitHubUser));

                string branch = settings.Branch;
                string command = BuildCommand(client, identity.Path);
                bool automatic = branch.Length == 0;
                CommandResult access = await commands.RunAsync(tools.Git.Git,
                    ["-c", $"core.sshCommand={command}", "ls-remote", "--symref", "--exit-code", "--", settings.Repository,
                     automatic ? "HEAD" : $"refs/heads/{branch}"],
                    timeout: TimeSpan.FromSeconds(20), cancellation: cancellation);
                if (access.ExitCode != 0)
                    return new(SshAccess.RepositoryUnavailable, Localization.Text("GitHub 已识别 {0}，但无法读取目标仓库的{1}。请检查仓库地址、分支、读取权限及网络。\n{2}", account, (automatic ? Localization.Text("默认分支") : Localization.Text(" {0} 分支", branch)), access.Text));
                if (automatic)
                {
                    branch = ReadDefaultBranch(access.Output) ?? "";
                    if (branch.Length == 0)
                        return new(SshAccess.RepositoryUnavailable, Localization.Text("GitHub 已识别 {0}，但找不到可用的默认分支。请检查远端仓库是否已有提交，或手动指定分支。", account));
                }
                return new(SshAccess.Ready, Localization.Text("GitHub 已识别 {0}，可以读取 {1} 分支。", account, branch), command, account, branch);
            }
            if (auth.Text.Contains("Permission denied (publickey)", StringComparison.Ordinal))
                return new(SshAccess.Rejected, Localization.Text("GitHub 未接受这把公钥。请确认它仍登记在对应账号，或选择另一把密钥。"));
            return new(SshAccess.ConnectionFailed,
                Localization.Text("无法验证 GitHub SSH 连接。请检查网络或主机指纹后重试。\n{0}", auth.Text));
        }
        catch (TimeoutException error)
        {
            return new(SshAccess.ConnectionFailed, error.Message);
        }
    }

    internal static string? ReadDefaultBranch(string output)
    {
        const string prefix = "ref: refs/heads/";
        const string suffix = "\tHEAD";
        foreach (string line in output.Split('\n'))
        {
            string field = line.TrimEnd('\r');
            if (field.StartsWith(prefix, StringComparison.Ordinal) && field.EndsWith(suffix, StringComparison.Ordinal))
            {
                string branch = field[prefix.Length..^suffix.Length];
                return DeploymentProfile.ValidBranch(branch) ? branch : null;
            }
        }
        return null;
    }

    public async Task SelectAsync(SshIdentity identity, SshCheck result)
    {
        if (result.Status != SshAccess.Ready || result.Command is null || result.Branch is null || result.Account is null)
            throw new InvalidOperationException(Localization.Text("请先验证 SSH 密钥和 GitHub 仓库访问权限。"));
        string directory = Path.GetDirectoryName(identity.Path)!;
        if (Path.GetDirectoryName(directory)?.Equals(settings.ManagedSshKeys, StringComparison.OrdinalIgnoreCase) == true)
            await WriteMarkerAsync(Marker("active"), Path.GetFileName(directory));
        selectedCommand = result.Command;
        Branch = result.Branch;
        Account = result.Account;
    }

    private async Task<SshIdentity> CreateManagedAsync(Func<string, Task> create, string? suppliedPublic)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(settings.ManagedSshKeys)!);
        if (Directory.Exists(settings.ManagedSshKeys) &&
            (File.GetAttributes(settings.ManagedSshKeys) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException(Localization.Text("Brain SSH 密钥目录是链接。请使用用户目录中的普通文件夹存放密钥。"));

        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier user = identity.User ?? throw new InvalidOperationException(Localization.Text("无法确认当前 Windows 用户。"));
        var permissions = new DirectorySecurity();
        permissions.SetOwner(user);
        permissions.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        permissions.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));

        var root = new DirectoryInfo(settings.ManagedSshKeys);
        if (!root.Exists)
            root.Create(permissions);
        var entry = new DirectoryInfo(Path.Combine(root.FullName, "key-" + Guid.NewGuid().ToString("N")));
        entry.Create(permissions);
        try
        {
            string path = Path.Combine(entry.FullName, KeyName);
            await create(path);
            SshIdentity info = await ReadIdentityAsync(path, suppliedPublic);
            await File.WriteAllTextAsync(path + ".pub", info.PublicKey + "\n", Encoding.ASCII);
            await WriteMarkerAsync(Marker("pending"), entry.Name);
            return info;
        }
        catch
        {
            entry.Delete(recursive: true);
            throw;
        }
    }

    private async Task<SshIdentity> ReadIdentityAsync(string path, string? suppliedPublic)
    {
        CheckKeyFileSize(new FileInfo(path).Length, Localization.Text("SSH 私钥"));
        using (var reader = new StreamReader(path))
        {
            if (await reader.ReadLineAsync() != "-----BEGIN OPENSSH PRIVATE KEY-----")
                throw new InvalidOperationException(Localization.Text("所选文件不是 OpenSSH 私钥。请选择无 .pub 后缀的 Ed25519 私钥。"));
        }

        CommandResult derived = await commands.RunAsync(tools.Git.SshKeygen, ["-y", "-P", "", "-f", path]);
        bool needsAgent = derived.ExitCode != 0 &&
            derived.Error.Contains("incorrect passphrase", StringComparison.OrdinalIgnoreCase);
        string? publicKey = derived.ExitCode == 0 ? CanonicalPublic(derived.Output) : null;
        if (needsAgent)
        {
            CommandResult exported = await commands.RunAsync(tools.Git.SshKeygen, ["-e", "-m", "RFC4716", "-f", path]);
            if (exported.ExitCode == 0)
            {
                string blob = string.Concat(exported.Output.Split('\n').Select(line => line.Trim())
                    .Where(line => Regex.IsMatch(line, @"\A[A-Za-z0-9+/]+=*\z")));
                publicKey = CanonicalPublic($"{PublicType} {blob}");
            }
        }
        if (publicKey is null)
            throw new InvalidOperationException(Localization.Text("无法读取所选 Ed25519 私钥。请检查文件是否有效以及当前用户是否有权访问。"));

        string fingerprint = await FingerprintAsync(publicKey);
        if (suppliedPublic is not null)
        {
            await using var input = File.OpenRead(suppliedPublic);
            CheckKeyFileSize(input.Length, Localization.Text("SSH 公钥"));
            using var reader = new StreamReader(input);
            string? supplied = CanonicalPublic((await reader.ReadToEndAsync()).Trim());
            if (supplied is null || !supplied.Equals(publicKey, StringComparison.Ordinal))
                throw new InvalidOperationException(Localization.Text("选中的 SSH 公钥与私钥不配对。请重新选择同一对文件，或只导入私钥。"));
        }
        return new(path, publicKey, fingerprint, needsAgent);
    }

    private static void CheckKeyFileSize(long length, string description)
    {
        if (length is <= 0 or > MaxKeyFileBytes)
            throw new InvalidOperationException(Localization.Text("{0}文件大小异常。请选择 OpenSSH Ed25519 密钥文件。", description));
    }

    private static string? CanonicalPublic(string text)
    {
        if (text.Contains('\n') || text.Contains('\r'))
            return null;
        string[] parts = text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && parts[0] == PublicType && Regex.IsMatch(parts[1], @"\A[A-Za-z0-9+/]+=*\z")
            ? $"{parts[0]} {parts[1]}" : null;
    }

    private async Task<string> FingerprintAsync(string publicKey)
    {
        using var input = new MemoryStream(Encoding.ASCII.GetBytes(publicKey + "\n"));
        CommandResult result = await commands.RunAsync(tools.Git.SshKeygen, ["-l", "-E", "sha256", "-f", "-"], input: input);
        string[] parts = result.Output.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (result.ExitCode != 0 || parts.Length < 3 || !parts[1].StartsWith("SHA256:", StringComparison.Ordinal) || parts[^1] != "(ED25519)")
            throw new InvalidOperationException(Localization.Text("无法验证此 Ed25519 公钥。"));
        return parts[1];
    }

    private async Task<string?> FindAgentClientAsync(string fingerprint, CancellationToken cancellation)
    {
        string native = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
        foreach (string client in new[] { tools.Git.Ssh, native }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string add = Path.Combine(Path.GetDirectoryName(client)!, "ssh-add.exe");
            if (!File.Exists(client) || !File.Exists(add))
                continue;
            CommandResult list;
            try
            {
                list = await commands.RunAsync(add, ["-l", "-E", "sha256"],
                    timeout: TimeSpan.FromSeconds(5), cancellation: cancellation);
            }
            catch (TimeoutException) { continue; }
            if (list.ExitCode == 0 && list.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains(fingerprint))
                return client;
        }
        return null;
    }

    private string? ReadStoredPath(string marker)
    {
        try
        {
            var root = new DirectoryInfo(settings.ManagedSshKeys);
            string file = Path.Combine(root.FullName, marker);
            if (!root.Exists || (root.Attributes & FileAttributes.ReparsePoint) != 0 || !File.Exists(file))
                return null;
            string name = File.ReadAllText(file).Trim();
            if (!Regex.IsMatch(name, @"\Akey-[0-9a-f]{32}\z"))
                return null;
            var folder = new DirectoryInfo(Path.Combine(root.FullName, name));
            return folder.Exists && (folder.Attributes & FileAttributes.ReparsePoint) == 0
                ? Path.Combine(folder.FullName, KeyName) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task WriteMarkerAsync(string marker, string folder)
    {
        if (ReadStoredPath(marker) == Path.Combine(settings.ManagedSshKeys, folder, KeyName))
            return;
        string target = Path.Combine(settings.ManagedSshKeys, marker);
        string pending = Path.Combine(settings.ManagedSshKeys, $"marker-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(pending, folder + "\n", Encoding.ASCII);
            File.Move(pending, target, overwrite: true);
        }
        finally { File.Delete(pending); }
    }

    private string BuildCommand(string client, string path) =>
        string.Join(" ", new[] { PortablePath(client) }.Concat(Options(path)).Select(ShellQuote));

    private string[] Options(string path) =>
    [
        "-F", "none", "-i", PortablePath(path),
        "-o", "IdentitiesOnly=yes", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
        "-o", "HostKeyAlgorithms=ssh-ed25519", "-o", $"UserKnownHostsFile=\"{PortablePath(settings.KnownHosts)}\"",
        "-o", "GlobalKnownHostsFile=none", "-o", "ConnectTimeout=4",
        "-o", "ServerAliveInterval=5", "-o", "ServerAliveCountMax=1"
    ];

    private static string PortablePath(string path) => path.Replace('\\', '/');
    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";
}
