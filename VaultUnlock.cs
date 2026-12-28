using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace BrainDeploy;

internal sealed class VaultUnlock(DeploymentSettings settings, Commands commands, ToolPaths tools, string directory)
{
    private readonly string[] syncOnlyPatterns = ["/*", "!/" + directory.Replace("[", "\\[").Replace("]", "\\]") + "/"];
    private sealed record IndexedFile(string Path, string Blob);
    private string PrivatePath => Path.Combine(settings.Vault, directory);

    public async Task<bool> IsSparseAsync()
    {
        CommandResult sparse = await GitAsync("config", "--type=bool", "--get", "core.sparseCheckout");
        if (sparse.ExitCode is not (0 or 1))
            sparse.RequireSuccess(Localization.Text("检查仓库检出范围"));
        return sparse.Output == "true";
    }

    public bool HasSyncOnlyPatterns()
    {
        string file = Path.Combine(settings.Vault, ".git", "info", "sparse-checkout");
        return File.Exists(file) && File.ReadAllLines(file).SequenceEqual(syncOnlyPatterns);
    }

    public async Task<bool> IsSyncOnlyAsync() => HasSyncOnlyPatterns() && await IsSparseAsync();

    public async Task EnableSyncOnlyAsync()
    {
        CheckKeyIsAbsent();
        bool configured = await IsSparseAsync();
        if (configured && !HasSyncOnlyPatterns())
            throw new InvalidOperationException(Localization.Text("当前稀疏检出范围由其他配置管理。请先检查该配置，再选择仅同步。"));

        CommandResult staged = await GitAsync("diff", "--cached", "--quiet", "--no-ext-diff", "HEAD",
            "--", directory);
        if (staged.ExitCode == 1)
            throw new InvalidOperationException(Localization.Text("私人目录有暂存的改动。请先检查这些改动，再选择仅同步。"));
        staged.RequireSuccess(Localization.Text("检查私人目录的暂存状态"));

        IndexedFile[] index = await ReadIndexAsync();
        var files = new HashSet<string>(EnumeratePrivateFiles(), StringComparer.OrdinalIgnoreCase);
        foreach (IndexedFile entry in index)
        {
            string path = FullPath(entry);
            bool present = files.Remove(path);
            if (present ? !IsCiphertext(path) || !await MatchesIndexAsync(entry) : !configured)
                throw new InvalidOperationException(Localization.Text("私人目录有本地改动或文件缺失：{0}。请先检查该文件，再选择仅同步。", entry.Path));
        }
        if (files.Count > 0)
            throw new InvalidOperationException(Localization.Text("私人目录还有未跟踪的本机文件。请先将这些文件妥善移出工作区，再选择仅同步。"));

        // Refresh the index stat cache before changing sparsity. Only the checked ciphertext is removed.
        (await RunLockedCheckoutAsync(["status", "--porcelain=v1", "--untracked-files=no"]))
            .RequireSuccess(Localization.Text("检查本机工作区"));
        using var patterns = new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', syncOnlyPatterns) + "\n"));
        CommandResult sparse = configured
            ? await RunLockedCheckoutAsync(["sparse-checkout", "reapply"])
            : await RunLockedCheckoutAsync(["sparse-checkout", "set", "--no-cone", "--no-sparse-index", "--stdin"], patterns);
        sparse.RequireSuccess(Localization.Text("启用仅同步模式"));
        await VerifySyncOnlyAsync();
    }

    private Task<CommandResult> RunLockedCheckoutAsync(string[] arguments, Stream? input = null) =>
        commands.RunAsync(tools.Git.Git,
            ["-C", settings.Vault, "-c", "filter.git-crypt.required=false", "-c", "filter.git-crypt.clean=",
             "-c", "filter.git-crypt.smudge=", "-c", "filter.git-crypt.process=", .. arguments],
            timeout: TimeSpan.FromMinutes(5), input: input);

    public async Task VerifySyncOnlyAsync()
    {
        CheckKeyIsAbsent();
        await CheckPrivatePathsExcludedAsync();
    }

    private void CheckKeyIsAbsent()
    {
        if (File.Exists(settings.RepoKey))
            throw new InvalidOperationException(Localization.Text("本机仓库已持有私人目录密钥。向导会保留当前密钥和工作区。"));
    }

    private async Task CheckPrivatePathsExcludedAsync()
    {
        if (!await IsSyncOnlyAsync())
            throw new InvalidOperationException(Localization.Text("本机检出范围不符合仅同步模式。请检查 Git 稀疏检出配置。"));
        if (EnumeratePrivateFiles().Any())
            throw new InvalidOperationException(Localization.Text("私人目录中有本机文件。请先检查并妥善移走这些文件，再重试。"));
        CommandResult paths = await GitAsync("ls-files", "-t", "-z", "--", directory);
        paths.RequireSuccess(Localization.Text("检查仅同步的私人路径"));
        if (paths.RawOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries).Any(path => !path.StartsWith("S ", StringComparison.Ordinal)))
            throw new InvalidOperationException(Localization.Text("私人目录尚未完全排除在工作区外。请检查 Git 检出状态后再重试。"));
    }

    private IEnumerable<string> EnumeratePrivateFiles()
    {
        if (File.Exists(PrivatePath))
            throw new InvalidOperationException(Localization.Text("私人目录的位置已有本机文件。请先检查该路径。"));
        if (!Directory.Exists(PrivatePath))
            yield break;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(PrivatePath));
        while (pending.TryPop(out DirectoryInfo? folder))
        {
            if ((folder.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException(Localization.Text("私人目录包含链接。请先检查本机文件，再更改同步模式。"));
            foreach (FileSystemInfo entry in folder.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException(Localization.Text("私人目录包含链接。请先检查本机文件，再更改同步模式。"));
                if (entry is DirectoryInfo child)
                    pending.Push(child);
                else
                    yield return entry.FullName;
            }
        }
    }

    public async Task<bool> IsUnlockedAsync()
    {
        string readme = Path.Combine(PrivatePath, "README.md");
        if (!File.Exists(settings.RepoKey) || new FileInfo(settings.RepoKey).Length == 0 ||
            !File.Exists(readme) || new FileInfo(readme).Length == 0)
            return false;
        return !(await ReadIndexAsync()).Any(entry => IsCiphertext(FullPath(entry)));
    }

    public async Task UnlockAsync(string backup)
    {
        if (await IsSyncOnlyAsync())
        {
            await UnlockSyncOnlyAsync(backup);
            return;
        }
        if (await IsUnlockedAsync())
            return;

        IndexedFile[] encrypted = (await ReadIndexAsync()).Where(entry => IsCiphertext(FullPath(entry))).ToArray();
        if (encrypted.Length == 0)
            throw new InvalidOperationException(Localization.Text("未找到可用于验证密钥的私人目录密文。请检查仓库和 README 文件状态。"));

        // Only refresh ciphertext that still matches the Git index. This also
        // makes a retry safe when some files were already decrypted.
        foreach (IndexedFile entry in encrypted)
            if (!await MatchesIndexAsync(entry))
                throw new InvalidOperationException(Localization.Text("私人目录有本地密文改动：{0}。请先检查该文件再重试。", entry.Path));

        if (!File.Exists(settings.RepoKey))
        {
            await using var probe = File.OpenRead(FullPath(encrypted[0]));
            await InstallKeyAsync(backup, probe);
        }

        using var paths = new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\0', encrypted.Select(entry => entry.Path)) + "\0"));
        CommandResult restore = await commands.RunAsync(tools.Git.Git, ["-C", settings.Vault, "--literal-pathspecs",
            "restore", "--worktree", "--pathspec-from-file=-", "--pathspec-file-nul"],
            timeout: TimeSpan.FromMinutes(5), input: paths);
        restore.RequireSuccess(Localization.Text("刷新私人目录"));
        if (!await IsUnlockedAsync())
            throw new InvalidOperationException(Localization.Text("私人目录未通过明文验证。请检查备份密钥及 README 文件。"));
    }

    private async Task UnlockSyncOnlyAsync(string backup)
    {
        await CheckPrivatePathsExcludedAsync();
        if (!File.Exists(settings.RepoKey))
        {
            // Verify the key against a ciphertext blob before allowing Git to populate the private directory.
            string probePath = Path.Combine(Path.GetTempPath(), $"BrainEncryptedProbe-{Guid.NewGuid():N}.tmp");
            await using var probe = new FileStream(probePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                bufferSize: 4096, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            CommandResult blob = await commands.RunAsync(tools.Git.Git,
                ["-C", settings.Vault, "cat-file", "blob", $":{directory}/README.md"],
                outputStream: probe);
            blob.RequireSuccess(Localization.Text("读取已加密的 README"));
            probe.Position = 0;
            if (!HasCiphertextHeader(probe))
                throw new InvalidOperationException(Localization.Text("仓库中的 README 未通过密文检查。请先检查仓库状态。"));
            probe.Position = 0;
            await InstallKeyAsync(backup, probe);
        }
        CommandResult restore = await commands.RunAsync(tools.Git.Git,
            ["-C", settings.Vault, "sparse-checkout", "disable"], timeout: TimeSpan.FromMinutes(5));
        restore.RequireSuccess(Localization.Text("检出已解锁的私人目录"));
        if (!await IsUnlockedAsync())
            throw new InvalidOperationException(Localization.Text("私人目录未通过明文验证。请检查工作区后重试。"));
    }

    private async Task<IndexedFile[]> ReadIndexAsync()
    {
        CommandResult files = await GitAsync("ls-files", "--stage", "-z", "--", directory);
        files.RequireSuccess(Localization.Text("检查私人目录的 Git 索引"));
        return files.RawOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            string[] fields = line.Split('\t', 2);
            string[] metadata = fields[0].Split(' ');
            if (fields.Length != 2 || metadata.Length != 3 || metadata[2] != "0" || metadata[0] is not ("100644" or "100755"))
                throw new InvalidOperationException(Localization.Text("私人目录存在冲突或特殊文件。请检查工作区后重试。"));
            return new IndexedFile(fields[1], metadata[1]);
        }).ToArray();
    }

    private string FullPath(IndexedFile entry) => Path.GetFullPath(Path.Combine(settings.Vault, entry.Path));

    private static bool IsCiphertext(string path)
    {
        if (!File.Exists(path))
            return false;
        using var file = File.OpenRead(path);
        return HasCiphertextHeader(file);
    }

    private static bool HasCiphertextHeader(Stream file)
    {
        Span<byte> marker = stackalloc byte[10];
        return file.ReadAtLeast(marker, marker.Length, throwOnEndOfStream: false) == marker.Length &&
            marker.SequenceEqual("\0GITCRYPT\0"u8);
    }

    private async Task<bool> MatchesIndexAsync(IndexedFile entry)
    {
        HashAlgorithmName algorithm = entry.Blob.Length switch
        {
            40 => HashAlgorithmName.SHA1,
            64 => HashAlgorithmName.SHA256,
            _ => throw new InvalidOperationException(Localization.Text("无法识别私人目录的 Git 对象格式。"))
        };
        await using var file = File.OpenRead(FullPath(entry));
        using var hash = IncrementalHash.CreateHash(algorithm);
        hash.AppendData(Encoding.ASCII.GetBytes($"blob {file.Length.ToString(CultureInfo.InvariantCulture)}\0"));
        var buffer = new byte[64 * 1024];
        for (int length; (length = await file.ReadAsync(buffer)) != 0;)
            hash.AppendData(buffer, 0, length);
        return Convert.ToHexString(hash.GetHashAndReset()).Equals(entry.Blob, StringComparison.OrdinalIgnoreCase);
    }

    private async Task InstallKeyAsync(string backup, Stream ciphertext)
    {
        if (!File.Exists(backup))
            throw new InvalidOperationException(Localization.Text("找不到 git-crypt 密钥文件。请连接备份盘后重新选择。"));

        // Windows git-crypt 0.7.0 cannot touch UTF-8 paths from the Git index.
        // Import its key in an empty temporary repo, then let Git restore files in the real repo.
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("BrainUnlock-");
        try
        {
            (await commands.GitAsync("-C", scratch.FullName, "init", "--quiet", "--template="))
                .RequireSuccess(Localization.Text("准备临时解锁目录"));
            const string tempKey = "unlock.key";
            string copy = Path.Combine(scratch.FullName, tempKey);
            CommandResult import;
            try
            {
                // A backup may have been marked read-only by Windows or the app that delivered it.
                // Copy the bytes into a new temp file without inheriting those attributes.
                await using (var original = File.OpenRead(backup))
                await using (var temporary = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await original.CopyToAsync(temporary);
                import = await commands.RunAsync(tools.GitCrypt, ["unlock", tempKey], scratch.FullName);
            }
            finally { File.Delete(copy); }
            if (import.ExitCode != 0)
                throw new InvalidOperationException(Localization.Text("git-crypt 无法导入所选密钥。请重新选择此仓库导出的备份密钥。"));

            CommandResult proof = await commands.RunAsync(tools.GitCrypt, ["smudge"], scratch.FullName,
                input: ciphertext, discardOutput: true);
            if (proof.ExitCode != 0)
                throw new InvalidOperationException(Localization.Text("备份密钥无法解密此仓库。请选择正确的 brain-git-crypt.key。"));

            string verifiedKey = Path.Combine(scratch.FullName, ".git", "git-crypt", "keys", "default");
            string keyDirectory = Path.GetDirectoryName(settings.RepoKey)!;
            Directory.CreateDirectory(keyDirectory);
            string pending = Path.Combine(keyDirectory, $"brain-key-{Guid.NewGuid():N}.tmp");
            try
            {
                File.Copy(verifiedKey, pending);
                File.Move(pending, settings.RepoKey);
            }
            finally { File.Delete(pending); }
        }
        finally { scratch.Delete(recursive: true); }
    }

    private Task<CommandResult> GitAsync(params string[] args) => commands.GitAsync(["-C", settings.Vault, "--literal-pathspecs", .. args]);
}
