using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BrainDeploy;

internal enum InstallationState { Missing, Unusable, Usable }

internal sealed record SoftwareCheck(Package Package, InstallationState State, string? Path, string? Version,
    string Detail, GitTools? Git = null)
{
    public string Label => State switch
    {
        InstallationState.Usable when Package == Package.Obsidian => Localization.Text("已安装，启动待验证"),
        InstallationState.Usable => Localization.Text("已安装且可用"),
        InstallationState.Unusable => Localization.Text("已安装但不可用"),
        _ => Localization.Text("未安装")
    };

    public string Describe() => string.Join(Environment.NewLine,
        new[] { $"{Package.Name} · {Label}", Version is null ? null : Localization.Text("版本：{0}", Version), Path, Detail }
            .Where(text => !string.IsNullOrEmpty(text)));
}

internal sealed class InstallationDetector(DeploymentSettings settings, Commands commands, bool systemLocations = true)
{
    public async Task<SoftwareCheck> DetectAsync(Package package, string? gitPath,
        string? selected = null, VerifiedPackage? installed = null, string? remembered = null)
    {
        IEnumerable<InstallationLocation> locations = selected is not null
            ? [new(selected, true)]
            : installed is not null && package != Package.Obsidian
                ? [new(package == Package.Git ? settings.Git : settings.GitCrypt, true)]
                : InstallationLocations.Find(package, settings, gitPath ?? settings.Git, systemLocations);
        if (selected is null && installed is null && remembered is not null)
            locations = locations.Prepend(new(remembered, true));

        SoftwareCheck? failure = null;
        SoftwareCheck? incomplete = null;
        var checkedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (InstallationLocation location in locations)
        {
            string? executable = InstallationLocations.Normalize(location.Path);
            if (executable is null)
                continue;
            if (!File.Exists(executable))
            {
                bool partialGit = package == Package.Git && executable.Equals(settings.Git, StringComparison.OrdinalIgnoreCase)
                    && (File.Exists(settings.Ssh) || File.Exists(settings.SshKeygen));
                if (location.Registered || partialGit)
                    incomplete ??= Broken(package, executable, null, Localization.Text("该位置缺少程序文件，安装可能不完整。"));
                continue;
            }
            if (!checkedPaths.Add(executable))
                continue;

            SoftwareCheck result = await ProbeAsync(package, executable, gitPath);
            if (result.State == InstallationState.Usable)
            {
                if (installed is null)
                    return result;
                string? mismatch = await CheckInstalledPackageAsync(result, installed);
                if (mismatch is null)
                    return result;
                result = result with { State = InstallationState.Unusable, Detail = mismatch };
            }
            failure ??= result;
        }
        return failure ?? incomplete ?? new(package, InstallationState.Missing, null, null, installed is null
            ? Localization.Text("常用安装位置、登记信息和 PATH 中未找到可检测的程序。")
            : Localization.Text("安装器已退出，但复检没有找到程序。请检查安装器结果或手动选择安装位置。"));
    }

    private async Task<SoftwareCheck> ProbeAsync(Package package, string executable, string? gitPath)
    {
        string? version = null;
        try
        {
            string file = Path.GetFileName(executable);
            if (!file.Equals(package.Executable, StringComparison.OrdinalIgnoreCase) &&
                !(package == Package.Crypt && Regex.IsMatch(file, package.FilePattern, RegexOptions.IgnoreCase)))
                throw new InvalidOperationException(Localization.Text("请选择已安装的 {0} 程序文件。", package.Executable));

            if (package == Package.Obsidian)
            {
                executable = File.ResolveLinkTarget(executable, returnFinalTarget: true)?.FullName ?? executable;
                version = FileVersionInfo.GetVersionInfo(executable).FileVersion;
                CheckObsidianFile(executable);
                return new(package, InstallationState.Usable, executable, version,
                    Localization.Text("程序文件检查通过，Obsidian 的启动检查在最后一步完成。"));
            }

            string prefix = package == Package.Git ? "git version " : "git-crypt ";
            CommandResult info = await commands.RunAsync(executable, ["--version"], timeout: TimeSpan.FromSeconds(8));
            info.RequireSuccess(Localization.Text("运行版本检测"));
            if (!info.Text.StartsWith(prefix, StringComparison.Ordinal) || info.Text.Length <= prefix.Length)
                throw new InvalidOperationException(Localization.Text("程序未返回预期的版本格式。"));
            version = info.Text[prefix.Length..].Split('\n')[0].Trim();

            if (package == Package.Git)
            {
                GitTools git = FindSshTools(executable);
                await CheckSshToolsAsync(git);
                return new(package, InstallationState.Usable, git.Git, version, Localization.Text("Git 与本机 OpenSSH 工具检查通过。"), git);
            }
            if (gitPath is not null)
                await CheckGitCryptAsync(executable, gitPath);
            return new(package, InstallationState.Usable, executable, version, gitPath is null
                ? Localization.Text("程序可运行，Git 就绪后会复检仓库联动。")
                : Localization.Text("程序可运行，临时仓库联动检查通过。"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or
            InvalidOperationException or TimeoutException or BadImageFormatException)
        {
            return Broken(package, executable, version, error.Message);
        }
    }

    private static GitTools FindSshTools(string git)
    {
        string resolved = File.ResolveLinkTarget(git, returnFinalTarget: true)?.FullName ?? git;
        var folder = new DirectoryInfo(Path.GetDirectoryName(resolved)!);
        for (int level = 0; level < 3 && folder is not null; level++, folder = folder.Parent)
        {
            string bundle = Path.Combine(folder.FullName, "usr", "bin");
            if (MakeTools(bundle) is { } tools)
                return tools;
        }
        return MakeTools(Path.Combine(Environment.SystemDirectory, "OpenSSH"))
            ?? throw new InvalidOperationException(Localization.Text("缺少可用的 ssh.exe 或 ssh-keygen.exe。请修复 Git 自带的 OpenSSH，或安装 Windows OpenSSH 客户端后重试。"));

        GitTools? MakeTools(string location)
        {
            string ssh = Path.Combine(location, "ssh.exe");
            string keygen = Path.Combine(location, "ssh-keygen.exe");
            return File.Exists(ssh) && File.Exists(keygen) ? new(resolved, ssh, keygen) : null;
        }
    }

    private async Task CheckSshToolsAsync(GitTools git)
    {
        CommandResult ssh = await commands.RunAsync(git.Ssh, ["-V"], timeout: TimeSpan.FromSeconds(8));
        ssh.RequireSuccess(Localization.Text("运行 ssh.exe"));
        if (!ssh.Text.StartsWith("OpenSSH_", StringComparison.Ordinal))
            throw new InvalidOperationException(Localization.Text("ssh.exe 未返回 OpenSSH 版本。"));
        // Fingerprint a public test input locally. No user key or network is involved.
        string testKey = DeploymentSettings.GitHubHostKey["github.com ".Length..] + "\n";
        using var input = new MemoryStream(Encoding.ASCII.GetBytes(testKey));
        CommandResult keygen = await commands.RunAsync(git.SshKeygen, ["-l", "-f", "-"],
            timeout: TimeSpan.FromSeconds(8), input: input);
        keygen.RequireSuccess(Localization.Text("运行 ssh-keygen.exe"));
        if (!keygen.Text.Contains("(ED25519)", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(Localization.Text("ssh-keygen.exe 未返回 Ed25519 指纹。"));
    }

    private async Task CheckGitCryptAsync(string gitCrypt, string git)
    {
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("BrainDeployProbe-");
        try
        {
            (await commands.RunAsync(git, ["init", "--quiet", "--template="], scratch.FullName))
                .RequireSuccess(Localization.Text("创建临时联动检查仓库"));
            (await commands.RunAsync(gitCrypt, ["status"], scratch.FullName, gitExecutable: git))
                .RequireSuccess(Localization.Text("检查 git-crypt 与当前 Git 联动"));
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static void CheckObsidianFile(string path)
    {
        using var file = File.OpenRead(path);
        using var reader = new PEReader(file);
        Machine machine = reader.PEHeaders.CoffHeader.Machine;
        if (!reader.PEHeaders.IsExe || reader.PEHeaders.PEHeader is null ||
            !(machine is Machine.Amd64 or Machine.I386 ||
                (machine == Machine.Arm64 && RuntimeInformation.OSArchitecture == Architecture.Arm64)))
            throw new InvalidOperationException(Localization.Text("程序文件不是本机支持的 Windows EXE。"));

        FileVersionInfo metadata = FileVersionInfo.GetVersionInfo(path);
        if (!string.Equals(metadata.ProductName, "Obsidian", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(Localization.Text("程序文件的产品信息不符合 Obsidian。"));
    }

    private static async Task<string?> CheckInstalledPackageAsync(SoftwareCheck result, VerifiedPackage installed)
    {
        if (result.Package == Package.Crypt)
        {
            await using var file = File.OpenRead(result.Path!);
            string hash = Convert.ToHexString(await SHA256.HashDataAsync(file));
            return hash.Equals(installed.Hash, StringComparison.OrdinalIgnoreCase)
                ? null : Localization.Text("安装后的 git-crypt 文件与所选安装包的 SHA-256 不一致。");
        }

        string? expected = installed.Version;
        string? actual = result.Version;
        if (expected is null)
            return null;
        if (actual is null)
            return Localization.Text("安装后无法读取实际版本。");
        if (result.Package == Package.Git)
        {
            // Git for Windows setup names can omit the first Windows-only build suffix.
            if (actual.Equals(expected + ".windows.1", StringComparison.OrdinalIgnoreCase))
                return null;
            actual = actual.Replace(".windows.", ".", StringComparison.OrdinalIgnoreCase);
        }
        if (result.Package == Package.Obsidian)
        {
            // Windows file version excludes release suffixes and may append a zero build field.
            actual = Regex.Replace(actual, @"^(\d+\.\d+\.\d+)\.0$", "$1");
            expected = expected.Split('-')[0];
        }
        return actual.Equals(expected, StringComparison.OrdinalIgnoreCase) ? null
            : Localization.Text("安装后检测到版本 {0}，与所选安装包版本 {1} 不符。", result.Version, installed.Version);
    }

    private static SoftwareCheck Broken(Package package, string path, string? version, string detail) =>
        new(package, InstallationState.Unusable, path, version, detail);
}
