using BrainDeploy;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

Check(Localization.Languages.Count(language => language.Id.Length > 0) == 10, "ten interface languages are supported");
Check(Localization.Resolve("", CultureInfo.GetCultureInfo("fr-CA")) == "fr"
    && Localization.Resolve("", CultureInfo.GetCultureInfo("pt-PT")) == "pt-BR"
    && Localization.Resolve("", CultureInfo.GetCultureInfo("ar-SA")) == "en"
    && Localization.Resolve("ja", CultureInfo.GetCultureInfo("en-US")) == "ja",
    "system language, fallback and explicit override are resolved");
Dictionary<string, string> english = Localization.ReadCatalog("en");
Check(english.Count >= 300, "complete English catalog is embedded");
foreach (AppLanguage language in Localization.Languages.Where(language => language.Id.Length > 0 && language.Id != Localization.SourceLocale))
{
    Dictionary<string, string> catalog = Localization.ReadCatalog(language.Id);
    Check(english.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(catalog.Keys), $"complete catalog for {language.Id}");
    foreach ((string source, string message) in catalog)
    {
        CheckFormat(source, message, language.Id);
        if (source.Contains("|*.", StringComparison.Ordinal) &&
            !source.Split('|').Where((_, index) => index % 2 == 1)
                .SequenceEqual(message.Split('|').Where((_, index) => index % 2 == 1)))
            throw new InvalidOperationException($"Translated file filter changes its extension in {language.Id}: {source}");
    }
    Localization.Select(language.Id, CultureInfo.InvariantCulture);
    Check(Localization.Text("选择 {0}", "git.exe") == string.Format(Localization.Culture, catalog["选择 {0}"], "git.exe"),
        $"localized command text formats the original filename in {language.Id}");
}

Localization.Select(Localization.SourceLocale, CultureInfo.InvariantCulture);

const string FixturePrivateDirectory = "受保护笔记";

var defaults = new DeploymentSettings();
bool verifyLiveSsh = args.Contains("--live-ssh-import", StringComparer.Ordinal);
string[] packagePaths = args.Where(argument => argument != "--live-ssh-import" && !argument.StartsWith("--brain=")).ToArray();
string backupInstaller = packagePaths.Length == 0
    ? Path.Combine(defaults.SoftwareBackup, Package.Crypt.DefaultFile)
    : Path.GetFullPath(packagePaths[0]);
DirectoryInfo testRoot = Directory.CreateTempSubdirectory("BrainDeployCheck-");
Console.WriteLine($"Fixture directory: {testRoot.FullName}");
string root = testRoot.FullName;
string seed = Path.Combine(root, "seed");
string remote = Path.Combine(root, "remote.git");
var settings = defaults with
{
    Home = Path.Combine(root, "home with spaces"),
    LocalAppData = Path.Combine(root, "local app data"),
    RoamingAppData = Path.Combine(root, "roaming"),
    Vault = Path.Combine(root, "Brain with spaces"),
    GitCrypt = Path.Combine(root, "tools with spaces", "git-crypt.exe"),
    Repository = remote
};
Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", Path.Combine(settings.Home, ".config"));
Directory.CreateDirectory(settings.Home);
Directory.CreateDirectory(seed);

var commands = new Commands(settings);
var deployment = new Deployment(settings);
Check(DeploymentProfile.CanonicalRemote("https://github.com/example/Notes.git/") == "git@github.com:example/Notes.git" &&
    DeploymentProfile.SameRemote("ssh://git@github.com/example/notes", "git@github.com:example/Notes.git") &&
    DeploymentProfile.CanonicalRemote("https://github.com.evil.example/example/Notes") is null,
    "profile canonicalizes GitHub addresses and rejects unrelated hosts");
Check(DeploymentProfile.ValidBranch("notes/dev") && !DeploymentProfile.ValidBranch("a..b") &&
    !DeploymentProfile.ValidBranch("--all") && !DeploymentProfile.ValidBranch("refs/bad.lock"), "branch input cannot become a Git option or refspec");
Check(GitHubSsh.ReadDefaultBranch("ref: refs/heads/team/notes\tHEAD\r\n123\tHEAD") == "team/notes" &&
    GitHubSsh.ReadDefaultBranch("123\tHEAD") is null, "default branch is read from the advertised symbolic HEAD");
var profile = DeploymentProfile.Create("example/Notes", Path.Combine(root, "new vault"), "", "");
profile.Save(settings with { LocalAppData = Path.Combine(root, "profile data") });
Check(profile == DeploymentProfile.Load(settings with { LocalAppData = Path.Combine(root, "profile data") }),
    "profile preserves paths with spaces and remote default settings");
var detector = new InstallationDetector(settings, commands, systemLocations: false);
Check((await deployment.PreflightAsync()).Contains("克隆新仓库"), "fresh preflight");
Check(!Directory.Exists(settings.Vault), "preflight does not create the vault");
Check(!Directory.Exists(settings.LocalAppData), "preflight does not persist settings");
SoftwareCheck git = await detector.DetectAsync(Package.Git, null);
Check(git.State == InstallationState.Usable && git.Git is not null, "Git and both SSH tools pass local checks");
deployment.UseSoftware(git);
Check((await detector.DetectAsync(Package.Crypt, settings.Git)).State == InstallationState.Missing,
    "missing git-crypt is distinct from a broken install");

string brokenGit = Path.Combine(root, "broken-git", "cmd", "git.exe");
Directory.CreateDirectory(Path.GetDirectoryName(brokenGit)!);
await File.WriteAllTextAsync(brokenGit, "invalid git");
SoftwareCheck broken = await detector.DetectAsync(Package.Git, null, selected: brokenGit);
Check(broken.State == InstallationState.Unusable && broken.Path == brokenGit && broken.Detail.Length != 0,
    "broken Git reports its path and failure");
var alternateGitSettings = settings with { GitDirectory = Path.Combine(root, "broken-git") };
var alternateGit = new InstallationDetector(alternateGitSettings, commands);
Check((await alternateGit.DetectAsync(Package.Git, null)).State == InstallationState.Usable,
    "discovery can reuse a working Git if the preferred path is broken");

Directory.CreateDirectory(Path.GetDirectoryName(settings.Obsidian)!);
await File.WriteAllTextAsync(settings.Obsidian, "invalid Obsidian executable");
Check((await detector.DetectAsync(Package.Obsidian, null)).State == InstallationState.Unusable,
    "Obsidian file presence alone cannot pass detection");
if (File.Exists(defaults.Obsidian))
{
    SoftwareCheck obsidian = await detector.DetectAsync(Package.Obsidian, null, selected: defaults.Obsidian);
    Check(obsidian.State == InstallationState.Usable && obsidian.Path == defaults.Obsidian && obsidian.Version is not null,
        "Obsidian selected outside the configured default passes file and architecture checks");
}

VerifiedPackage verified = await deployment.Packages.VerifyAsync(Package.Crypt, backupInstaller, "");
Check(verified.Proof.Contains("预置"), "default package is verified");
if (packagePaths.Length >= 2)
{
    VerifiedPackage gitPackage = await deployment.Packages.VerifyAsync(Package.Git, Path.GetFullPath(packagePaths[1]), "");
    Check(gitPackage.Proof.Contains("预置"), "default Git package is verified");
    Check((await detector.DetectAsync(Package.Git, null, installed: gitPackage)).State == InstallationState.Usable,
        "Git post-install check recognizes the Windows version suffix");
    Check((await detector.DetectAsync(Package.Git, null, installed: gitPackage with { Version = "99.0.0" })).State
        == InstallationState.Unusable, "Git post-install check rejects a version mismatch");
}
string renamed = Path.Combine(root, "git-crypt-0.8.0.exe");
File.Copy(backupInstaller, renamed);
Check((await deployment.Packages.VerifyAsync(Package.Crypt, renamed, "")).Hash == verified.Hash, "verified bytes can be selected under a different version name");
await File.AppendAllTextAsync(renamed, "changed");
await RejectAsync(() => deployment.Packages.VerifyAsync(Package.Crypt, renamed, verified.Hash), "modified package is rejected");
Directory.CreateDirectory(Path.GetDirectoryName(settings.GitCrypt)!);
await File.WriteAllTextAsync(settings.GitCrypt, "invalid git-crypt");
Check((await detector.DetectAsync(Package.Crypt, settings.Git)).State == InstallationState.Unusable,
    "malformed git-crypt executable is detected before repair");

SoftwareCheck repaired = await deployment.InstallAndCheckAsync(Package.Crypt, verified);
Check(repaired.State == InstallationState.Usable && repaired.Version == "0.7.0",
    "install repairs git-crypt and verifies it again");
Check((await detector.DetectAsync(Package.Crypt, settings.Git, installed: verified with { Hash = new string('0', 64) })).State == InstallationState.Unusable,
    "post-install verification rejects an unexpected executable");
string alternativeCrypt = Path.Combine(settings.Home, "Tools", "git-crypt.exe");
Directory.CreateDirectory(Path.GetDirectoryName(alternativeCrypt)!);
File.Copy(backupInstaller, alternativeCrypt);
string unusableDefault = settings.GitCrypt + ".disabled";
File.Move(settings.GitCrypt, unusableDefault);
SoftwareCheck alternate = await detector.DetectAsync(Package.Crypt, settings.Git);
File.Move(unusableDefault, settings.GitCrypt);
Check(alternate.State == InstallationState.Usable && alternate.Path == alternativeCrypt,
    "git-crypt is discovered in another local tools directory");
deployment.UseSoftware(alternate);
Check((await new Deployment(settings).DetectAsync(Package.Crypt)).Path == alternativeCrypt,
    "a repeated deployment reuses the verified non-default path");

await deployment.Ssh.PrepareHostAsync();
Check(!deployment.Ssh.ExistingPaths().Any(), "fresh machine has no SSH key before a choice is made");
SshIdentity generated = await deployment.Ssh.GenerateAsync();
Check(generated.PublicKey.StartsWith("ssh-ed25519 ") && !File.Exists(settings.SshKey),
    "new SSH key is generated in the Brain directory without occupying the user's default path");
Check(deployment.Ssh.ExistingPaths().First() == generated.Path &&
    (await deployment.Ssh.ReadExistingAsync(generated.Path)).Fingerprint == generated.Fingerprint,
    "new key can be reused after closing the wizard before registration");
Check((await File.ReadAllTextAsync(settings.KnownHosts)).Trim() == DeploymentSettings.GitHubHostKey, "pinned GitHub host key");
var sshConfig = await commands.RunAsync(settings.Ssh,
    ["-F", "none", "-G", "-i", generated.Path, "-o", $"UserKnownHostsFile=\"{settings.KnownHosts.Replace('\\', '/')}\"", "git@github.com"]);
sshConfig.RequireSuccess("检查带空格的 SSH 路径");

string sshBackup = Path.Combine(root, "SSH 密钥备份", ".ssh");
Directory.CreateDirectory(sshBackup);
string backedUpKey = Path.Combine(sshBackup, "id_ed25519");
File.Copy(generated.Path, backedUpKey);
File.Copy(generated.Path + ".pub", backedUpKey + ".pub");
SshBackup foundBackup = GitHubSsh.FindBackup(Path.GetDirectoryName(sshBackup)!);
Check(foundBackup.PrivateKey == backedUpKey && foundBackup.PublicKey == backedUpKey + ".pub",
    "folder import recognizes a backup containing a nested .ssh directory");
SshIdentity importedFolder = await deployment.Ssh.ImportAsync(foundBackup);
SshIdentity importedPair = await deployment.Ssh.ImportAsync(new(backedUpKey, backedUpKey + ".pub"));
SshIdentity importedPrivate = await deployment.Ssh.ImportAsync(new(backedUpKey, null));
Check(new[] { importedFolder, importedPair, importedPrivate }.All(key =>
    key.Fingerprint == generated.Fingerprint && key.PublicKey == generated.PublicKey && File.Exists(key.Path + ".pub")),
    "folder, explicit pair, and private-only import preserve the same identity");
using (WindowsIdentity user = WindowsIdentity.GetCurrent())
{
    var access = new FileInfo(importedPrivate.Path).GetAccessControl();
    var rules = access.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
    Check(rules.Count > 0 && rules.Cast<FileSystemAccessRule>().All(rule => rule.IdentityReference.Equals(user.User)),
        "imported private key has access rules for the current Windows user only");
}

(await commands.RunAsync(settings.SshKeygen, ["-q", "-t", "ed25519", "-N", "", "-f", settings.SshKey]))
    .RequireSuccess("准备原有 SSH 密钥");
byte[] originalPrivate = await File.ReadAllBytesAsync(settings.SshKey);
int managedCount = Directory.EnumerateDirectories(settings.ManagedSshKeys).Count();
await RejectAsync(() => deployment.Ssh.ImportAsync(new(backedUpKey, settings.SshKey + ".pub")), "mismatched key files are rejected");
await RejectAsync(() => deployment.Ssh.ImportAsync(new(backedUpKey + ".pub", null)), "public-only input is rejected as a private key");
Check((await File.ReadAllBytesAsync(settings.SshKey)).SequenceEqual(originalPrivate) &&
    Directory.EnumerateDirectories(settings.ManagedSshKeys).Count() == managedCount,
    "failed imports clean up their copies and preserve an existing private key");

string lockedBackup = Path.Combine(root, "protected-fixture-key");
(await commands.RunAsync(settings.SshKeygen, ["-q", "-t", "ed25519", "-N", "fixture-only-passphrase", "-f", lockedBackup]))
    .RequireSuccess("准备带口令的 SSH 密钥");
SshIdentity locked = await deployment.Ssh.ImportAsync(new(lockedBackup, null));
Check(locked.NeedsAgent && locked.PublicKey.StartsWith("ssh-ed25519 "), "encrypted private-only import recovers the public key");
Check((await deployment.Ssh.CheckAsync(locked)).Status == SshAccess.NeedsAgent,
    "locked key with no matching local agent entry explains the local unlock step");

if (verifyLiveSsh)
{
    string liveHome = Path.Combine(root, "live import account");
    string brain = args.Single(argument => argument.StartsWith("--brain=", StringComparison.Ordinal))[8..];
    var liveSettings = DeploymentProfile.Create(brain, Path.Combine(root, "GitHub Brain"), "", "").Apply(defaults) with
    { Home = liveHome, GitCrypt = settings.GitCrypt };
    try
    {
        var live = new Deployment(liveSettings);
        await live.Ssh.PrepareHostAsync();
        SshIdentity reused = await live.Ssh.ImportAsync(new(defaults.SshKey,
            File.Exists(defaults.SshKey + ".pub") ? defaults.SshKey + ".pub" : null));
        SshCheck access = await live.Ssh.CheckAsync(reused);
        Check(access.Status == SshAccess.Ready && access.Branch == "main" && access.Account is not null,
            "imported registered key authenticates and resolves the private Brain default branch with no browser step: " + access.Detail);
        await live.Ssh.SelectAsync(reused, access);
        await live.PrepareRepositoryAsync();
        Check(live.HasPrivateDirectory, "live private Brain checkout advertises its original encrypted layout");
        await live.EnableSyncOnlyAsync();
        Check((await live.FinishAsync()) is { Outcome: SyncOutcome.Current, PrivateDirectoryLocked: true } &&
            File.Exists(Path.Combine(liveSettings.Vault, ".obsidian", "plugins", "obsidian-git", "data.json")),
            "live private Brain clones the vault, preserves its plugin settings and syncs with private files locked");
        Check(live.Ssh.Command.Contains(reused.Path.Replace('\\', '/')), "Git uses the exact imported identity after validation");
        var repeat = new Deployment(liveSettings);
        SshCheck repeatedAccess = await repeat.Ssh.CheckAsync(await repeat.Ssh.ReadExistingAsync(reused.Path));
        Check(repeat.Ssh.ExistingPaths().First() == reused.Path && repeatedAccess.Status == SshAccess.Ready,
            "repeat finds and authenticates with the previously accepted imported identity");
        await repeat.Ssh.SelectAsync(reused, repeatedAccess);
        await repeat.PrepareRepositoryAsync();
        Check((await repeat.FinishAsync()).Outcome == SyncOutcome.Current, "live private Brain can rerun against the existing working copy");
        var wrongAccount = new Deployment(liveSettings with { GitHubUser = "fixture-wrong-account" });
        Check((await wrongAccount.Ssh.CheckAsync(reused)).Status == SshAccess.WrongAccount,
            "a successfully authenticated key for the wrong expected GitHub account is rejected");
        var publicSettings = DeploymentProfile.Create("https://github.com/octocat/Hello-World",
            Path.Combine(root, "Other GitHub repository"), "", "").Apply(defaults) with { Home = liveHome };
        var otherLive = new Deployment(publicSettings);
        SshCheck otherAccess = await otherLive.Ssh.CheckAsync(reused);
        Check(otherAccess.Status == SshAccess.Ready && otherAccess.Branch == "master" && otherAccess.Account == access.Account,
            "one account can read another owner's repository and resolve master automatically: " + otherAccess.Detail);
        await otherLive.Ssh.SelectAsync(reused, otherAccess);
        await otherLive.PrepareRepositoryAsync();
        Check(!otherLive.HasPrivateDirectory && (await otherLive.FinishAsync()).Outcome == SyncOutcome.Current,
            "second GitHub repository clones and synchronizes without requesting a git-crypt key");
        (await new Commands(publicSettings).GitAsync("-C", publicSettings.Vault, "remote", "set-url", "origin",
            "https://github.com/octocat/Hello-World.git")).RequireSuccess("模拟现有 HTTPS 工作副本");
        await otherLive.PrepareRepositoryAsync();
        Check((await otherLive.FinishAsync()).Outcome == SyncOutcome.Current, "same GitHub repo can resume from an existing HTTPS origin");
        var wrongRepo = new Deployment(publicSettings with { Vault = liveSettings.Vault, Branch = "master" });
        await wrongRepo.Ssh.SelectAsync(reused, otherAccess);
        await RejectAsync(() => wrongRepo.PrepareRepositoryAsync(), "different repo cannot replace an existing Brain working copy");
        var missingBranch = new Deployment(publicSettings with { Branch = "not-a-real-fixture-branch" });
        Check((await missingBranch.Ssh.CheckAsync(reused)).Status == SshAccess.RepositoryUnavailable,
            "missing explicit branch is distinguished from SSH rejection");
    }
    finally
    {
        if (Directory.Exists(liveHome))
            Directory.Delete(liveHome, recursive: true);
    }
}

await GitAsync("init", "--bare", $"--initial-branch={settings.Branch}", remote);
await SeedGitAsync("init", $"--initial-branch={settings.Branch}");
await SeedGitAsync("config", "user.name", "BrainDeploy Fixture");
await SeedGitAsync("config", "user.email", "fixture@example.invalid");
(await commands.RunAsync(settings.GitCrypt, ["init"], seed)).RequireSuccess("初始化测试库");
(await commands.RunAsync(settings.GitCrypt, ["export-key", settings.KeyBackup], seed)).RequireSuccess("导出测试密钥");
await File.WriteAllTextAsync(Path.Combine(seed, ".gitattributes"), $"{FixturePrivateDirectory}/** filter=git-crypt diff=git-crypt\n");
await File.WriteAllTextAsync(Path.Combine(seed, ".gitignore"), "/local-cache.txt\n");
string notes = Path.Combine(seed, FixturePrivateDirectory);
Directory.CreateDirectory(notes);
await File.WriteAllTextAsync(Path.Combine(notes, "README.md"), "fixture-only content\n");
string projects = Path.Combine(seed, "Projects");
Directory.CreateDirectory(projects);
await File.WriteAllTextAsync(Path.Combine(projects, "跨机同步.md"), "second directory fixture\n");
await SeedGitAsync("add", "--all");
await SeedGitAsync("commit", "-m", "Create encrypted fixture");
await SeedGitAsync("remote", "add", "origin", remote);
await SeedGitAsync("push", "origin", settings.Branch);

await deployment.PrepareRepositoryAsync();
Check(File.Exists(Path.Combine(settings.Vault, "Projects", "跨机同步.md")),
    "clone restores another top-level Brain directory as well as the private directory");
Check((await File.ReadAllTextAsync(Path.Combine(settings.Vault, ".git", "config")))
    .Contains(alternativeCrypt.Replace('\\', '/')), "the real repository filter uses the detected git-crypt path");
Check(!await deployment.IsUnlockedAsync(), "fresh clone is still locked");
byte[] encrypted = await File.ReadAllBytesAsync(PrivateReadme(settings));
Check(encrypted.AsSpan().StartsWith("\0GITCRYPT\0"u8), "checkout contains encrypted data before unlocking");
string wrongKey = Path.Combine(root, "wrong.key");
await File.WriteAllTextAsync(wrongKey, "invalid test key");
await RejectAsync(() => deployment.UnlockAsync(wrongKey), "wrong key is rejected");
string other = Path.Combine(root, "other-vault");
await GitAsync("init", "--quiet", other);
(await commands.RunAsync(settings.GitCrypt, ["init"], other)).RequireSuccess("初始化另一个测试库");
string otherKey = Path.Combine(root, "other.key");
(await commands.RunAsync(settings.GitCrypt, ["export-key", otherKey], other)).RequireSuccess("导出其他测试库密钥");
await RejectAsync(() => deployment.UnlockAsync(otherKey), "valid key from a different vault is rejected");
Check(!File.Exists(settings.RepoKey), "wrong keys leave no installed vault key");
await File.AppendAllTextAsync(PrivateReadme(settings), "local change");
await RejectAsync(() => deployment.UnlockAsync(settings.KeyBackup), "modified ciphertext is protected");
await File.WriteAllBytesAsync(PrivateReadme(settings), encrypted);
File.SetAttributes(settings.KeyBackup, File.GetAttributes(settings.KeyBackup) | FileAttributes.ReadOnly);
await deployment.UnlockAsync(settings.KeyBackup);
Check(await deployment.IsUnlockedAsync() && (File.GetAttributes(settings.KeyBackup) & FileAttributes.ReadOnly) != 0,
    "read-only backup unlocks successfully and keeps its original attributes");
SyncReport fresh = await deployment.FinishAsync();
Check(fresh.Outcome == SyncOutcome.Current && fresh.Local.Hash == fresh.Remote?.Hash &&
    fresh.Ahead == 0 && fresh.Behind == 0 && fresh.Changes.Count == 0, "fresh clone shows matching cloud and local commits");

var syncOnlySettings = settings with { Vault = Path.Combine(root, "sync-only Brain") };
var syncOnly = new Deployment(syncOnlySettings);
await syncOnly.PrepareRepositoryAsync();
byte[] lockedReadme = await File.ReadAllBytesAsync(PrivateReadme(syncOnlySettings));
await File.AppendAllTextAsync(PrivateReadme(syncOnlySettings), "preserve this local edit");
await RejectAsync(syncOnly.EnableSyncOnlyAsync, "sync-only refuses to hide a locally changed private file");
Check((await File.ReadAllBytesAsync(PrivateReadme(syncOnlySettings))).Length > lockedReadme.Length &&
    !await syncOnly.IsSyncOnlyAsync(), "a rejected mode change preserves local content and checkout settings");
await File.WriteAllBytesAsync(PrivateReadme(syncOnlySettings), lockedReadme);
await syncOnly.EnableSyncOnlyAsync();
Check(await syncOnly.IsSyncOnlyAsync() && !File.Exists(syncOnlySettings.RepoKey) &&
    !Directory.Exists(Path.Combine(syncOnlySettings.Vault, FixturePrivateDirectory)) &&
    File.Exists(Path.Combine(syncOnlySettings.Vault, "Projects", "跨机同步.md")),
    "sync-only keeps private files out of the working tree even when a backup key is available");
SyncReport lockedSummary = await syncOnly.FinishAsync();
Check(lockedSummary.PrivateDirectoryLocked && lockedSummary.Outcome == SyncOutcome.Current &&
    lockedSummary.Changes.Count == 0, "sync-only device finishes deployment without an unlock key");

string ordinaryNote = Path.Combine(syncOnlySettings.Vault, "普通笔记.md");
await File.WriteAllTextAsync(ordinaryNote, "a note from the sync-only computer\n");
await GitAsync("-C", syncOnlySettings.Vault, "add", "--all");
CommandResult stagedNote = await commands.GitAsync("-C", syncOnlySettings.Vault, "diff", "--cached", "--name-only", "-z");
Check(stagedNote.ExitCode == 0 && stagedNote.RawOutput == "普通笔记.md\0",
    "normal git add stages ordinary notes without affecting the private directory");
await GitAsync("-C", syncOnlySettings.Vault, "restore", "--staged", "--", "普通笔记.md");

string unintended = Path.Combine(syncOnlySettings.Vault, FixturePrivateDirectory, "意外明文.md");
Directory.CreateDirectory(Path.GetDirectoryName(unintended)!);
await File.WriteAllTextAsync(unintended, "must not be staged as plaintext\n");
CommandResult unsafeAdd = await commands.GitAsync("-C", syncOnlySettings.Vault, "add", "--sparse", "--",
    $"{FixturePrivateDirectory}/意外明文.md");
Check(unsafeAdd.ExitCode != 0, "required git-crypt filter rejects accidental plaintext even when Git is told to stage outside the sparse checkout");
File.Delete(unintended);
Directory.Delete(Path.GetDirectoryName(unintended)!);
await RejectAsync(() => syncOnly.UnlockAsync(wrongKey), "wrong backup key is rejected while the private folder stays hidden");
Check(await syncOnly.IsSyncOnlyAsync() && !File.Exists(PrivateReadme(syncOnlySettings)) && !File.Exists(syncOnlySettings.RepoKey),
    "a rejected key leaves sync-only mode active");

await RejectAsync(deployment.EnableSyncOnlyAsync, "mode change does not discard an existing unlock key");
Check(await deployment.IsUnlockedAsync(), "previously unlocked working copy remains open");

await GitAsync("-C", settings.Vault, "config", "--local", "filter.git-crypt.smudge", "/obsolete/git-crypt smudge");
await GitAsync("-C", settings.Vault, "branch", "fixture-other");
await GitAsync("-C", settings.Vault, "config", "--local", "--add", "remote.origin.fetch",
    "+refs/heads/main:refs/heads/fixture-other");
string draft = Path.Combine(settings.Vault, "留在本机的草稿.md");
await File.WriteAllTextAsync(draft, "untracked draft to preserve\n");
await File.WriteAllTextAsync(Path.Combine(notes, "README.md"), "second encrypted revision\n");
await File.WriteAllTextAsync(Path.Combine(projects, "云端更新.md"), "ordinary cloud update\n");
await SeedGitAsync("add", "--all");
await SeedGitAsync("commit", "-m", "Update ordinary and encrypted notes");
await SeedGitAsync("push", "origin", settings.Branch);
await syncOnly.PrepareRepositoryAsync();
SyncReport lockedUpdate = await syncOnly.FinishAsync();
Check(lockedUpdate.Outcome == SyncOutcome.Updated && lockedUpdate.PrivateDirectoryLocked &&
    File.Exists(Path.Combine(syncOnlySettings.Vault, "Projects", "云端更新.md")) && !File.Exists(PrivateReadme(syncOnlySettings)) &&
    !File.Exists(syncOnlySettings.RepoKey), "sync-only fast-forward receives ordinary notes without checking out private content");
CommandResult lockedBlob = await commands.GitAsync("-C", syncOnlySettings.Vault, "cat-file", "blob",
    $":{FixturePrivateDirectory}/README.md");
Check(lockedBlob.ExitCode == 0 && lockedBlob.RawOutput.StartsWith("\0GITCRYPT\0", StringComparison.Ordinal),
    "the updated private notes remain encrypted in the Git index");
await syncOnly.UnlockAsync(settings.KeyBackup);
Check(!await syncOnly.IsSyncOnlyAsync() && await syncOnly.IsUnlockedAsync() &&
    (await File.ReadAllTextAsync(PrivateReadme(syncOnlySettings))).Contains("second encrypted revision"),
    "a sync-only computer can later unlock the latest private notes with the correct key");
await deployment.PrepareRepositoryAsync();
await deployment.UnlockAsync(settings.KeyBackup);
SyncReport updated = await deployment.FinishAsync();
Check(updated.Outcome == SyncOutcome.Updated && updated.Remote?.Hash == updated.Local.Hash && updated.Behind == 0,
    "retained vault safely fast-forwards to the fetched commit");
Check((await File.ReadAllTextAsync(PrivateReadme(settings))).Contains("second encrypted revision"), "retained vault repairs stale filter and pulls encrypted changes");
Check(updated.Changes.Count == 1 && updated.Changes[0].Contains("留在本机的草稿.md") && File.Exists(draft),
    "fast-forward preserves and reports independent uncommitted files");
CommandResult otherBranch = await commands.GitAsync("-C", settings.Vault, "rev-parse", "refs/heads/fixture-other");
Check(otherBranch.ExitCode == 0 && otherBranch.Output == fresh.Local.Hash,
    "a custom fetch mapping cannot update another local branch");

string localProject = Path.Combine(settings.Vault, "Projects", "跨机同步.md");
await File.WriteAllTextAsync(localProject, "local uncommitted project edit\n");
await File.WriteAllTextAsync(Path.Combine(projects, "跨机同步.md"), "remote project edit\n");
await SeedGitAsync("commit", "-am", "Edit a project in the cloud");
await SeedGitAsync("push", "origin", settings.Branch);
SyncReport overlap = await deployment.FinishAsync();
Check(overlap.Outcome == SyncOutcome.UpdateBlocked && overlap.Local.Hash == updated.Local.Hash &&
    overlap.Ahead == 0 && overlap.Behind == 1 && overlap.Changes.Count == 2 &&
    (await File.ReadAllTextAsync(localProject)).Contains("local uncommitted project edit"),
    "an overlapping edit blocks the update and preserves local changes");
await GitAsync("-C", settings.Vault, "restore", "--worktree", "--", "Projects/跨机同步.md");
Check((await deployment.FinishAsync()).Outcome == SyncOutcome.Updated, "retry succeeds after the fixture resolves the overlapping edit");

string localCache = Path.Combine(settings.Vault, "local-cache.txt");
await File.WriteAllTextAsync(localCache, "machine-only cache\n");
await File.WriteAllTextAsync(Path.Combine(seed, "local-cache.txt"), "tracked in the new remote commit\n");
await SeedGitAsync("add", "-f", "--", "local-cache.txt");
await SeedGitAsync("commit", "-m", "Track a previously ignored path");
await SeedGitAsync("push", "origin", settings.Branch);
Check((await deployment.FinishAsync()).Outcome == SyncOutcome.UpdateBlocked &&
    (await File.ReadAllTextAsync(localCache)).Contains("machine-only cache"), "fast-forward preserves ignored files that would be overwritten");
File.Delete(localCache);
Check((await deployment.FinishAsync()).Outcome == SyncOutcome.Updated, "retry updates after the fixture removes its ignored file");

await GitAsync("-C", settings.Vault, "config", "--local", "core.sparseCheckout", "true");
await RejectAsync(() => deployment.PrepareRepositoryAsync(), "an existing partial checkout cannot be reported as the whole Brain");
await GitAsync("-C", settings.Vault, "config", "--local", "core.sparseCheckout", "false");

string gitConfig = Path.Combine(settings.Vault, ".git", "config");
string globalConfig = Path.Combine(settings.Home, ".gitconfig");
string beforeLocal = await File.ReadAllTextAsync(gitConfig);
string beforeGlobal = await File.ReadAllTextAsync(globalConfig);
await deployment.PrepareRepositoryAsync();
await deployment.UnlockAsync(settings.KeyBackup);
Check((await deployment.FinishAsync()).Outcome == SyncOutcome.Current, "repeat reports the same cloud and local revision");
Check(await File.ReadAllTextAsync(gitConfig) == beforeLocal, "repeat leaves local config unchanged");
Check(await File.ReadAllTextAsync(globalConfig) == beforeGlobal, "repeat does not duplicate safe.directory");

Directory.CreateDirectory(Path.GetDirectoryName(settings.ObsidianPreferences)!);
await File.WriteAllTextAsync(settings.ObsidianPreferences, """{"vaults":{"other":{"path":"C:\\Other","open":true}},"locale":"zh"}""");
string obsidianId = deployment.RegisterObsidianVault();
string preferences = await File.ReadAllTextAsync(settings.ObsidianPreferences);
Check(preferences.Contains("C:\\\\Other") && preferences.Contains("\"locale\":\"zh\""), "Obsidian registration preserves other vaults and preferences");
Check(obsidianId == deployment.RegisterObsidianVault(), "Obsidian vault registration is reused");
Check(preferences == await File.ReadAllTextAsync(settings.ObsidianPreferences), "repeat leaves Obsidian preferences unchanged");
Check(Deployment.MatchesObsidianVaultTitle("设置 - Brain - Obsidian 1.16.2", "Brain"),
    "versioned Obsidian window title identifies the open vault");
Check(Deployment.MatchesObsidianVaultTitle("Brain - Obsidian", "Brain"), "unversioned Obsidian title remains supported");
Check(!Deployment.MatchesObsidianVaultTitle("Brain - Other - Obsidian 1.16.2", "Brain"),
    "a note name does not match a different vault");
Check(deployment.CanIdentifyVaultByTitle(), "uniquely registered vault can be matched by its title");
string duplicate = Path.Combine(root, "elsewhere", Path.GetFileName(settings.Vault));
var parsed = System.Text.Json.Nodes.JsonNode.Parse(preferences)!;
parsed["vaults"]!["alternate"] = new System.Text.Json.Nodes.JsonObject { ["path"] = duplicate };
await File.WriteAllTextAsync(settings.ObsidianPreferences, parsed.ToJsonString());
Check(!deployment.CanIdentifyVaultByTitle(), "same-name vaults cannot be verified by title alone");
await GitAsync("-C", settings.Vault, "-c", "user.name=BrainDeploy Fixture", "-c", "user.email=fixture@example.invalid",
    "commit", "--allow-empty", "-m", "Unpublished local fixture");
SyncReport ahead = await deployment.FinishAsync();
Check(ahead.Outcome == SyncOutcome.LocalAhead && ahead.Ahead == 1 && ahead.Behind == 0 && ahead.Changes.Count == 1,
    "completion reports an unpublished commit separately from an uncommitted edit");
await SeedGitAsync("commit", "--allow-empty", "-m", "Independent remote fixture commit");
await SeedGitAsync("push", "origin", settings.Branch);
SyncReport divergent = await deployment.FinishAsync();
Check(divergent.Outcome == SyncOutcome.Diverged && divergent.Ahead == 1 && divergent.Behind == 1 &&
    divergent.Local.Hash == ahead.Local.Hash && divergent.Remote?.Hash != ahead.Remote?.Hash && File.Exists(draft),
    "divergence reports both versions without rewriting local history or drafts");
string hiddenRemote = Path.Combine(root, "offline-fixture.git");
Directory.Move(remote, hiddenRemote);
try
{
    SyncReport offline = await deployment.FinishAsync();
    Check(offline.Outcome == SyncOutcome.FetchFailed && offline.Remote?.Hash == divergent.Remote?.Hash &&
        offline.Describe().Contains("上次记录的云端提交"), "unreachable remote reports cached state without claiming it is latest");
}
finally { Directory.Move(hiddenRemote, remote); }
Check(VaultSync.DescribeChanges("R  新路径.md\0旧路径.md\0?? 草稿.md\0").Count == 2,
    "status counts a renamed path and its source as one edit");

foreach (string path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
    File.SetAttributes(path, FileAttributes.Normal);
testRoot.Delete(recursive: true);
Console.WriteLine("ALL CHECKS PASSED");

async Task GitAsync(params string[] arguments) => (await commands.GitAsync(arguments)).RequireSuccess("Git fixture command");
Task SeedGitAsync(params string[] arguments) => GitAsync(["-C", seed, .. arguments]);
string PrivateReadme(DeploymentSettings config) => Path.Combine(config.Vault, FixturePrivateDirectory, "README.md");

static void Check(bool passed, string name)
{
    if (!passed)
        throw new InvalidOperationException($"FAIL {name}");
    Console.WriteLine($"PASS {name}");
}

static void CheckFormat(string source, string message, string locale)
{
    static IEnumerable<string> Placeholders(string template) => Regex.Matches(template, @"\{\d+")
        .Select(match => match.Value).OrderBy(value => value, StringComparer.Ordinal);
    CompositeFormat sourceFormat = CompositeFormat.Parse(source);
    CompositeFormat translatedFormat = CompositeFormat.Parse(message);
    if (string.IsNullOrWhiteSpace(message) || sourceFormat.MinimumArgumentCount != translatedFormat.MinimumArgumentCount ||
        !Placeholders(source).SequenceEqual(Placeholders(message)))
        throw new InvalidOperationException($"Invalid localization format for {locale}: {source}");
}

static async Task RejectAsync(Func<Task> action, string name)
{
    try { await action(); }
    catch (InvalidOperationException)
    {
        Check(true, name);
        return;
    }
    Check(false, name);
}
