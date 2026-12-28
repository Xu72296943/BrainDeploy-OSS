using System.IO;

namespace BrainDeploy;

internal sealed record DeploymentSettings
{
    public string Vault { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "MyVault");
    public string Repository { get; init; } = "";
    public string Branch { get; init; } = "main";
    public string GitHubUser { get; init; } = "";
    public string GitDirectory { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git");
    public string GitCrypt { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BrainDeploy", "Tools", "git-crypt.exe");
    public string SoftwareBackup { get; init; } = AppContext.BaseDirectory;
    public string Home { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public string LocalAppData { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public string RoamingAppData { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    public string Git => Path.Combine(GitDirectory, "cmd", "git.exe");
    public string Ssh => Path.Combine(GitDirectory, "usr", "bin", "ssh.exe");
    public string SshKeygen => Path.Combine(GitDirectory, "usr", "bin", "ssh-keygen.exe");
    public string SshKey => Path.Combine(Home, ".ssh", "id_ed25519");
    public string ManagedSshKeys => Path.Combine(Home, ".ssh", "brain-deploy");
    public string KnownHosts => Path.Combine(Home, ".ssh", "brain-deploy-known_hosts");
    public string KeyBackup => Path.Combine(Home, "brain-git-crypt.key");
    public string Obsidian => Path.Combine(LocalAppData, "Programs", "Obsidian", "Obsidian.exe");
    public string ObsidianPreferences => Path.Combine(RoamingAppData, "obsidian", "obsidian.json");
    public string RepoKey => Path.Combine(Vault, ".git", "git-crypt", "keys", "default");

    public const string NewSshKeyUrl = "https://github.com/settings/ssh/new";
    public const string GitHubSignInUrl = "https://github.com/login?return_to=%2Fsettings%2Fssh%2Fnew";
    // https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/githubs-ssh-key-fingerprints
    public const string GitHubHostKey = "github.com ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl";
}

internal sealed record GitTools(string Git, string Ssh, string SshKeygen);

internal sealed class ToolPaths(DeploymentSettings settings)
{
    public GitTools Git { get; set; } = new(settings.Git, settings.Ssh, settings.SshKeygen);
    public string GitCrypt { get; set; } = settings.GitCrypt;
    public string Obsidian { get; set; } = settings.Obsidian;
}
