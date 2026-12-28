using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BrainDeploy;

internal sealed record Package(string Name, string DefaultFile, string DefaultHash, string FilePattern,
    string Download, string[] Publishers)
{
    public static readonly Package Git = new("Git for Windows", "Git-2.56.1.2-64-bit.exe",
        "4666c08263a3d9e2b2631cc27a4b4b4fac67ce9815470b8fe10219dc09bd8b1f",
        @"^Git-(?<version>\d+(?:\.\d+)+)-64-bit\.exe$",
        "https://github.com/git-for-windows/git/releases", ["Johannes Schindelin", "Git for Windows"]);
    public static readonly Package Crypt = new("git-crypt", "git-crypt-0.7.0.exe",
        "8c54a3b583cd4fc1483c952480116a9c86f771b02d4403fc6d3627b26cf146e2",
        @"^git-crypt(?:-(?<version>\d+(?:\.\d+)+(?:[-.][a-z0-9]+)*))?\.exe$",
        "https://github.com/AGWA/git-crypt/releases", []);
    public static readonly Package Obsidian = new("Obsidian", "Obsidian-1.15.1.exe",
        "218c7d30acc065355ce94719dd996d5e2a2347cde3811ea5dc29380583f02b58",
        @"^Obsidian(?:-Setup)?-(?<version>\d+(?:\.\d+)+(?:-[a-z0-9.]+)?)\.exe$",
        "https://obsidian.md/download", ["Dynalist Inc", "Dynalist Inc."]);

    public string Executable => this == Git ? "git.exe" : this == Crypt ? "git-crypt.exe" : "Obsidian.exe";
}

internal sealed record VerifiedPackage(string Path, string? Version, string Hash, string Proof);

internal sealed class InstallerPackages(DeploymentSettings settings, Commands commands)
{
    public async Task<VerifiedPackage> VerifyAsync(Package package, string path, string trustedHash)
    {
        string name = Path.GetFileName(path);
        Match match = Regex.Match(name, package.FilePattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success)
            throw new InvalidOperationException(Localization.Text("所选文件不符合 {0} 安装包命名。请参考 {1} 并选择同类 Windows 文件。", package.Name, package.DefaultFile));

        await using var input = File.OpenRead(path);
        string hash = Convert.ToHexString(await SHA256.HashDataAsync(input));
        string? version = match.Groups["version"].Success ? match.Groups["version"].Value : null;
        if (hash.Equals(package.DefaultHash, StringComparison.OrdinalIgnoreCase))
            return new(path, Regex.Match(package.DefaultFile, package.FilePattern).Groups["version"].Value, hash, Localization.Text("预置 SHA-256 匹配"));
        if (name.Equals(package.DefaultFile, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(Localization.Text("默认安装包的 SHA-256 与预置值不同。请重新获取安装包。"));

        if (package == Package.Crypt)
        {
            if (!Regex.IsMatch(trustedHash, @"\A[a-fA-F0-9]{64}\z") ||
                !hash.Equals(trustedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(Localization.Text("其他版本的 git-crypt 需填写从可信发布来源独立获取的 SHA-256，且与文件一致。"));
            return new(path, version, hash, Localization.Text("与提供的 SHA-256 匹配"));
        }

        string powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        string literalPath = path.Replace("'", "''");
        string script = "$ErrorActionPreference='Stop'; [Console]::OutputEncoding=[Text.Encoding]::UTF8;" +
            $"$s=Get-AuthenticodeSignature -LiteralPath '{literalPath}';" +
            "if ($s.Status -ne 'Valid') { exit 1 }; $s.SignerCertificate.GetNameInfo('SimpleName',$false)";
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        CommandResult signature = await commands.RunAsync(powershell, ["-NoProfile", "-NonInteractive", "-EncodedCommand", encoded]);
        if (signature.ExitCode != 0 || !package.Publishers.Contains(signature.Output, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException(Localization.Text("未能验证 {0} 发布者的数字签名。请通过官方入口重新获取安装包。", package.Name));
        return new(path, version, hash, Localization.Text("数字签名有效 · {0}", signature.Output));
    }

    public async Task InstallAsync(Package package, VerifiedPackage verified)
    {
        string directory = Directory.CreateTempSubdirectory("BrainDeploy-").FullName;
        string staged = Path.Combine(directory, Path.GetFileName(verified.Path));
        try
        {
            await using (var source = File.OpenRead(verified.Path))
            await using (var copy = File.Create(staged))
                await source.CopyToAsync(copy);
            await using (var copy = File.OpenRead(staged))
            {
                string actual = Convert.ToHexString(await SHA256.HashDataAsync(copy));
                if (!actual.Equals(verified.Hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(Localization.Text("安装包在校验后发生变化，请重新选择。"));
            }

            if (package == Package.Git)
            {
                using var installer = Process.Start(new ProcessStartInfo(staged)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = directory,
                    Arguments = $"/VERYSILENT /NORESTART /NOCANCEL /SP- /DIR=\"{settings.GitDirectory}\""
                }) ?? throw new InvalidOperationException(Localization.Text("无法启动 Git 安装程序。"));
                await installer.WaitForExitAsync();
                if (installer.ExitCode != 0)
                    throw new InvalidOperationException(Localization.Text("Git 安装程序退出码为 {0}。请检查安装条件后重试。", installer.ExitCode));
            }
            else if (package == Package.Crypt)
            {
                CommandResult version = await commands.RunAsync(staged, ["--version"]);
                version.RequireSuccess(Localization.Text("检查 git-crypt"));
                if (!version.Text.StartsWith("git-crypt ", StringComparison.Ordinal))
                    throw new InvalidOperationException(Localization.Text("所选文件没有返回 git-crypt 版本。"));
                string targetDirectory = Path.GetDirectoryName(settings.GitCrypt)!;
                Directory.CreateDirectory(targetDirectory);
                string pending = Path.Combine(targetDirectory, $"git-crypt-{Guid.NewGuid():N}.tmp");
                try
                {
                    File.Copy(staged, pending);
                    File.Move(pending, settings.GitCrypt, overwrite: true);
                }
                finally { File.Delete(pending); }
            }
            else
            {
                CommandResult result = await commands.RunAsync(staged, ["/S"], directory, TimeSpan.FromMinutes(20));
                result.RequireSuccess(Localization.Text("安装 Obsidian"));
            }

        }
        finally
        {
            try
            {
                File.Delete(staged);
                Directory.Delete(directory);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
