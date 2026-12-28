using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace BrainDeploy;

public partial class MainWindow : Window
{
    private static readonly string[] Titles =
        ["检查 Git", "检查 git-crypt", "检查 Obsidian", "连接 GitHub", "克隆或更新仓库", "私人目录访问", "验证与启动"];
    private static readonly Package[] Installers = [Package.Git, Package.Crypt, Package.Obsidian];
    private readonly DeploymentSettings defaults = new();
    private DeploymentSettings settings;
    private Deployment deployment;
    private readonly string[] stepNotes = new string[Titles.Length];
    private Func<Task>? primaryAction;
    private Func<Task>? secondaryAction;
    private CancellationTokenSource? sshWait;
    private bool busy;
    private SyncReport? finishReport;

    public MainWindow()
    {
        InitializeComponent();
        DeploymentProfile? saved = DeploymentProfile.Load(defaults);
        settings = saved?.Apply(defaults) ?? defaults with { Branch = "" };
        deployment = new(settings);
        RepositoryInput.Text = settings.Repository;
        VaultInput.Text = settings.Vault;
        BranchInput.Text = settings.Branch;
        AccountInput.Text = settings.GitHubUser;
        Welcome();
    }

    private void Welcome()
    {
        Array.Fill(stepNotes, "待检查");
        Page(-1, "配置你的知识库",
            "连接已有的 GitHub 仓库，克隆或更新本机的整个 Obsidian 知识库。" +
            "已有工作副本通过核对后，向导会为该仓库配置 SSH 访问。");
        ProfilePanel.Visibility = Visibility.Visible;
        ReviewVersions.Visibility = Visibility.Visible;
        SetActions("开始部署", StartAsync, "只读预检", async () =>
        {
            ReadProfile(save: false);
            ProgressMessage.Text = "正在本地检查软件和工具。";
            ShowDetails(await deployment.PreflightAsync());
            ProgressMessage.Text = "预检完成。";
        });
    }

    private Task StartAsync()
    {
        ReadProfile(save: true);
        deployment.CheckDrive();
        return EnterAsync(0);
    }

    private void ReadProfile(bool save)
    {
        DeploymentProfile profile = DeploymentProfile.Create(RepositoryInput.Text, VaultInput.Text, BranchInput.Text, AccountInput.Text);
        if (save)
            profile.Save(defaults);
        settings = profile.Apply(defaults);
        deployment = new(settings);
        VaultCaption.Text = settings.Vault;
        finishReport = null;
    }

    private void PickVaultClick(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog
        {
            Title = "选择知识库文件夹",
            InitialDirectory = Directory.Exists(VaultInput.Text) ? VaultInput.Text : defaults.Home
        };
        if (picker.ShowDialog(this) == true)
            VaultInput.Text = picker.FolderName;
    }

    private async Task EnterAsync(int step)
    {
        stepNotes[step] = "进行中";
        Page(step, Titles[step]);
        SetActions("重试此步", () => EnterAsync(step));
        switch (step)
        {
            case <= 2:
                await SoftwareAsync(step);
                break;
            case 3:
                await SshAsync();
                break;
            case 4:
                AddAsyncHelp("返回仓库配置", () => { Welcome(); return Task.CompletedTask; });
                PageIntro.Text = $"云端来源：{settings.Repository}（{deployment.Branch}）{Environment.NewLine}" +
                    $"本机工作副本：{settings.Vault}{Environment.NewLine}" +
                    "新电脑从 GitHub 克隆整个知识库。已有工作副本会检查远端和分支，再从同一个仓库拉取更新。";
                ProgressMessage.Text = "正在检查本机工作副本或从 GitHub 克隆知识库。";
                ShowDetails(await deployment.PrepareRepositoryAsync());
                await NextAsync(step, "仓库已就绪");
                break;
            case 5:
                await UnlockPageAsync();
                break;
            case 6:
                await FinishPageAsync();
                break;
        }
    }

    private async Task NextAsync(int step, string result)
    {
        stepNotes[step] = result;
        await EnterAsync(step + 1);
    }

    private async Task SoftwareAsync(int step, bool offerPicker = true, string? startupFailure = null)
    {
        Package package = Installers[step];
        string target = step switch
        {
            0 => settings.GitDirectory,
            1 => settings.GitCrypt,
            _ => settings.Obsidian
        };
        PageIntro.Text = $"默认安装位置：{target}{Environment.NewLine}参考安装包：{package.DefaultFile}";
        ProgressMessage.Text = $"正在检测 {package.Name} 的安装位置和可用性。";
        SoftwareCheck current = await deployment.DetectAsync(package);
        if (startupFailure is not null && current.State == InstallationState.Usable)
            current = current with { State = InstallationState.Unusable, Detail = startupFailure };
        await ShowSoftwareAsync(step, current, offerPicker, startupFailure is not null);
    }

    private async Task ShowSoftwareAsync(int step, SoftwareCheck current, bool offerPicker, bool returnToFinish,
        string? installFailure = null, VerifiedPackage? expected = null)
    {
        HelpActions.Children.Clear();
        HashPanel.Visibility = Visibility.Collapsed;
        ShowDetails(current.Describe());
        ProgressMessage.Text = "";
        AddLink("获取安装包", current.Package.Download);
        AddAsyncHelp("查找已安装程序", async () =>
        {
            string? path = PickFile($"选择 {current.Package.Executable}", "已安装的程序 (*.exe)|*.exe",
                Path.GetDirectoryName(current.Path));
            if (path is not null)
                await ShowSoftwareAsync(step, await deployment.DetectAsync(current.Package, path), false, returnToFinish);
        });

        if (current.State == InstallationState.Usable && ReviewVersions.IsChecked != true && installFailure is null)
        {
            await CompleteSoftwareAsync(step, current, "已安装，跳过", returnToFinish);
            return;
        }

        async Task RetryAsync()
        {
            ProgressMessage.Text = "正在重新检测软件。";
            SoftwareCheck retry = expected is null ? await deployment.DetectAsync(current.Package)
                : await deployment.CheckAfterInstallAsync(current.Package, expected);
            if (expected is not null && retry.State == InstallationState.Usable)
                await CompleteSoftwareAsync(step, retry, "安装复检通过", returnToFinish);
            else
                await ShowSoftwareAsync(step, retry, false, returnToFinish, installFailure, expected);
        }

        if (installFailure is not null)
        {
            ShowError(installFailure);
            if (current.State != InstallationState.Missing && current.Package != Package.Crypt)
            {
                ShowDetails(current.Describe() + Environment.NewLine + Environment.NewLine +
                    "若确认覆盖修复无效，或安装器明确要求先卸载，可由你在 Windows 的已安装应用中确认并卸载，再回来安装。");
                AddLink("打开 Windows 已安装的应用", "ms-settings:appsfeatures");
            }
        }

        if (current.State == InstallationState.Usable)
            SetActions("保留当前版本", () => CompleteSoftwareAsync(step, current, "已安装，跳过", returnToFinish),
                "选择其他版本", () => ChoosePackageAsync(step, returnToFinish));
        else if (current.State == InstallationState.Unusable || installFailure is not null)
            SetActions("重新检测", RetryAsync, "选择安装包修复", () => ChoosePackageAsync(step, returnToFinish));
        else
        {
            SetActions("选择安装包", () => ChoosePackageAsync(step, returnToFinish), "重新检测", RetryAsync);
            if (offerPicker)
                await ChoosePackageAsync(step, returnToFinish);
        }
    }

    private async Task ChoosePackageAsync(int step, bool returnToFinish)
    {
        Package package = Installers[step];
        string? file = PickFile($"{Titles[step]} · 选择安装包", "Windows 安装文件 (*.exe)|*.exe");
        if (file is null)
            return;
        ShowDetails($"已选择 {Path.GetFileName(file)}");
        string packageName = Path.GetFileName(file);
        HashPanel.Visibility = package == Package.Crypt &&
            !packageName.Equals(package.DefaultFile, StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible : Visibility.Collapsed;
        SetActions("校验安装包", () => VerifyPackageAsync(step, file, returnToFinish),
            "重新选择", () => ChoosePackageAsync(step, returnToFinish));
        if (HashPanel.Visibility == Visibility.Collapsed)
            await VerifyPackageAsync(step, file, returnToFinish);
        else
            ProgressMessage.Text = "其他版本请填写由可信发布来源提供的 SHA-256，然后点击校验。";
    }

    private async Task VerifyPackageAsync(int step, string file, bool returnToFinish)
    {
        ProgressMessage.Text = "正在校验所选安装包。";
        VerifiedPackage verified = await deployment.Packages.VerifyAsync(Installers[step], file, TrustedHash.Text.Trim());
        HashPanel.Visibility = Visibility.Collapsed;
        ShowDetails($"{Path.GetFileName(file)}{Environment.NewLine}安装包版本：{verified.Version}" +
            $"{Environment.NewLine}{verified.Proof}{Environment.NewLine}SHA-256：{verified.Hash}");
        ProgressMessage.Text = "校验通过，可以安装。安装完成后会重新检测。";
        SetActions("安装并继续", async () =>
        {
            ProgressMessage.Text = step == 0
                ? "正在安装 Git。如果出现 Windows 授权提示，请点击「是」。"
                : $"正在安装 {Installers[step].Name}。";
            await InstallSoftwareAsync(step, verified, returnToFinish);
        }, "重新选择", () => ChoosePackageAsync(step, returnToFinish));
    }

    private async Task InstallSoftwareAsync(int step, VerifiedPackage verified, bool returnToFinish)
    {
        Package package = Installers[step];
        SoftwareCheck checkedInstall;
        try
        {
            checkedInstall = await deployment.InstallAndCheckAsync(package, verified);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or
            TimeoutException or InvalidOperationException)
        {
            await ShowSoftwareAsync(step, await deployment.DetectAsync(package), false, returnToFinish, error.Message);
            return;
        }
        if (checkedInstall.State == InstallationState.Usable)
            await CompleteSoftwareAsync(step, checkedInstall, "安装复检通过", returnToFinish);
        else
            await ShowSoftwareAsync(step, checkedInstall, false, returnToFinish, "安装后复检未通过。请核对下方原因后重试。", verified);
    }

    private Task CompleteSoftwareAsync(int step, SoftwareCheck current, string result, bool returnToFinish)
    {
        deployment.UseSoftware(current);
        if (current.Package == Package.Git)
            deployment.EnsureGitOnUserPath();
        string status = $"{current.Version} · {result}";
        if (!returnToFinish)
            return NextAsync(step, status);
        stepNotes[step] = status;
        Page(6, Titles[6]);
        ShowCompletedPage();
        return Task.CompletedTask;
    }

    private async Task SshAsync()
    {
        PageIntro.Text = $"目标仓库：{settings.Repository}{Environment.NewLine}" +
            "向导会检查 GitHub 识别的身份及仓库读取权限。已登记的密钥可以直接验证。";
        ProgressMessage.Text = "正在检查已有 SSH 密钥。";
        await deployment.Ssh.PrepareHostAsync();

        SshIdentity? candidate = null;
        SshCheck? result = null;
        string? fileError = null;
        foreach (string path in deployment.Ssh.ExistingPaths())
        {
            SshIdentity identity;
            try { identity = await deployment.Ssh.ReadExistingAsync(path); }
            catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                fileError ??= error.Message;
                continue;
            }
            SshCheck attempt = await deployment.Ssh.CheckAsync(identity);
            if (attempt.Status == SshAccess.Ready)
            {
                await CompleteSshAsync(identity, attempt);
                return;
            }
            if (candidate is null)
                (candidate, result) = (identity, attempt);
            if (attempt.Status == SshAccess.ConnectionFailed)
                break;
        }
        ShowSshChoices(candidate, result, fileError);
    }

    private void ShowSshChoices(SshIdentity? identity, SshCheck? check, string? fileError = null)
    {
        HelpActions.Children.Clear();
        Selectable.Clear();
        Selectable.Visibility = Visibility.Collapsed;
        ProgressMessage.Text = "";
        string instructions = "可以选备份文件夹，分别选择公私钥，或只选择 Ed25519 私钥。验证通过即可继续。";
        ShowDetails(check is null ? instructions : $"{check.Detail}{Environment.NewLine}{Environment.NewLine}{instructions}");
        if (fileError is not null && check is null)
            ShowError(fileError);
        if (identity is not null)
        {
            ProgressMessage.Text = $"公钥指纹：{identity.Fingerprint}";
            AddAsyncHelp("从备份文件夹导入", ImportSshFolderAsync);
            if (check?.Status == SshAccess.Rejected)
                AddAsyncHelp("到 GitHub 登记此公钥", () => RegisterSshAsync(identity));
            if (check?.Status == SshAccess.NeedsAgent)
            {
                ShowSelectable($"私钥位置{Environment.NewLine}{identity.Path}");
                AddLink("查看 OpenSSH 解锁说明",
                    "https://learn.microsoft.com/en-us/windows-server/administration/openssh/openssh_keymanagement#user-key-generation");
            }
        }
        AddAsyncHelp("分别选择公私钥", () => ImportSshFilesAsync(includePublic: true));
        AddAsyncHelp("只选择私钥", () => ImportSshFilesAsync(includePublic: false));
        AddHelp("返回仓库配置", Welcome);
        SetActions(identity is null ? "从备份文件夹导入" : "重新验证",
            identity is null ? ImportSshFolderAsync : () => CheckSelectedSshAsync(identity),
            "生成新密钥", GenerateSshAsync);
    }

    private async Task ImportSshFolderAsync()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择存有 SSH 密钥的备份文件夹",
            InitialDirectory = settings.Home
        };
        if (dialog.ShowDialog(this) == true)
            await ImportSshAsync(GitHubSsh.FindBackup(dialog.FolderName));
    }

    private async Task ImportSshFilesAsync(bool includePublic)
    {
        string? privateFile = PickFile("选择 OpenSSH 私钥（通常没有文件后缀）", "所有文件 (*.*)|*.*", settings.Home);
        if (privateFile is null)
            return;
        string? publicFile = null;
        if (includePublic)
        {
            publicFile = PickFile("选择与私钥配对的 SSH 公钥", "SSH 公钥 (*.pub)|*.pub|所有文件 (*.*)|*.*",
                Path.GetDirectoryName(privateFile));
            if (publicFile is null)
                return;
        }
        await ImportSshAsync(new(privateFile, publicFile));
    }

    private async Task ImportSshAsync(SshBackup backup)
    {
        ProgressMessage.Text = "正在检查备份密钥。";
        await CheckSelectedSshAsync(await deployment.Ssh.ImportAsync(backup));
    }

    private async Task GenerateSshAsync()
    {
        ProgressMessage.Text = "正在生成这台电脑的 SSH 密钥。";
        await CheckSelectedSshAsync(await deployment.Ssh.GenerateAsync(), registerIfRejected: true);
    }

    private async Task CheckSelectedSshAsync(SshIdentity identity, bool registerIfRejected = false)
    {
        ProgressMessage.Text = "正在验证 GitHub 身份及目标仓库的读取权限。";
        SshCheck result = await deployment.Ssh.CheckAsync(identity);
        if (result.Status == SshAccess.Ready)
            await CompleteSshAsync(identity, result);
        else if (result.Status == SshAccess.Rejected && registerIfRejected)
            await RegisterSshAsync(identity);
        else
            ShowSshChoices(identity, result);
    }

    private async Task CompleteSshAsync(SshIdentity identity, SshCheck result)
    {
        await deployment.Ssh.SelectAsync(identity, result);
        await NextAsync(3, $"{result.Account} · 仓库读取通过");
    }

    private async Task RegisterSshAsync(SshIdentity identity)
    {
        HelpActions.Children.Clear();
        string account = settings.GitHubUser.Length == 0 ? "有仓库访问权限的 GitHub 账号" : settings.GitHubUser;
        ShowDetails($"请在浏览器登录 {account}。在 New SSH key 填写标题（例如 BrainDeploy），选择 Authentication Key，再粘贴公钥并保存。" +
            $"{Environment.NewLine}若 GitHub 要求二次验证，请在网页完成。保持向导开着，仓库访问验证通过后会自动继续。");
        ShowSelectable(identity.PublicKey);
        AddHelp("复制公钥", () => Clipboard.SetText(identity.PublicKey));
        AddLink("登录 GitHub", DeploymentSettings.GitHubSignInUrl);
        AddLink("打开 GitHub 添加页", DeploymentSettings.NewSshKeyUrl);
        SetActions("重新检测", () => WaitForSshAsync(identity), "返回密钥选择",
            () => { ShowSshChoices(identity, new(SshAccess.Rejected, "可重新验证当前密钥或选择其他方式。")); return Task.CompletedTask; });
        try { Clipboard.SetText(identity.PublicKey); }
        catch (System.Runtime.InteropServices.ExternalException) { ShowError("剪贴板暂不可用，可以选择并复制上方公钥。"); }
        try { OpenLink(DeploymentSettings.NewSshKeyUrl); }
        catch (Win32Exception) { ShowError($"浏览器未能打开。请手动访问 {DeploymentSettings.NewSshKeyUrl}。"); }
        await WaitForSshAsync(identity);
    }

    private async Task WaitForSshAsync(SshIdentity identity)
    {
        using var wait = new CancellationTokenSource();
        TimeSpan timeout = TimeSpan.FromMinutes(10);
        wait.CancelAfter(timeout);
        sshWait = wait;
        CancelWait.Visibility = Visibility.Visible;
        var timer = Stopwatch.StartNew();
        SshCheck? result = null;
        try
        {
            while (timer.Elapsed < timeout)
            {
                ProgressMessage.Text = $"等待 GitHub 公钥生效 · {timer.Elapsed.ToString(@"mm\:ss")} / 10:00";
                SshCheck attempt = await deployment.Ssh.CheckAsync(identity, wait.Token);
                if (attempt.Status != SshAccess.Rejected)
                {
                    result = attempt;
                    break;
                }
                await Task.Delay(TimeSpan.FromSeconds(5), wait.Token);
            }
            if (result is null)
                ProgressMessage.Text = "已等待约 10 分钟。保存 GitHub 公钥后，点击「重新检测」继续。";
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested)
        {
            string reason = timer.Elapsed >= timeout ? "已等待 10 分钟。" : "已停止等待。";
            ProgressMessage.Text = reason + "保存 GitHub 公钥后，点击「重新检测」继续。";
        }
        finally
        {
            CancelWait.Visibility = Visibility.Collapsed;
            sshWait = null;
        }
        if (result?.Status == SshAccess.Ready)
            await CompleteSshAsync(identity, result);
        else if (result is not null)
            ShowSshChoices(identity, result);
    }

    private async Task UnlockPageAsync()
    {
        if (!deployment.HasPrivateDirectory)
        {
            await NextAsync(5, "未发现 git-crypt 加密文件，跳过");
            return;
        }
        PageIntro.Text = "每台电脑都可以单独选择是否解锁私人目录。";
        if (await deployment.IsUnlockedAsync())
        {
            await NextAsync(5, "已经解锁，验证通过");
            return;
        }

        ShowPrivateDirectoryChoices(await deployment.IsSyncOnlyAsync(), File.Exists(settings.RepoKey));
    }

    private void ShowPrivateDirectoryChoices(bool syncOnly, bool hasInstalledKey)
    {
        string description = syncOnly ? "本机已经启用仅同步模式。" : "仅同步模式可以照常使用普通笔记。";
        ShowDetails($"{description} 私人目录的密文仍随 Git 仓库同步，Obsidian 的本机文件树只显示已检出的普通笔记。" +
            $"{Environment.NewLine}{Environment.NewLine}若要在这台电脑查看私人目录，请选择备份文件 brain-git-crypt.key。");
        AddLink("查看密钥导出说明", "https://github.com/AGWA/git-crypt#using-a-symmetric-key");
        if (hasInstalledKey)
        {
            ShowDetails("本机仓库已有私人目录密钥，可以继续完成解锁。");
            SetActions("继续解锁私人目录", () => UnlockAsync(settings.KeyBackup));
            return;
        }
        if (File.Exists(settings.KeyBackup))
            AddAsyncHelp("使用本机备份密钥", () => UnlockAsync(settings.KeyBackup));
        SetActions("仅同步，保持加密", ContinueSyncOnlyAsync, "选择密钥解锁", ChooseKeyAsync);
    }

    private async Task ContinueSyncOnlyAsync()
    {
        ProgressMessage.Text = "正在保护本机私人目录，普通笔记会继续同步。";
        await deployment.EnableSyncOnlyAsync();
        await NextAsync(5, "仅同步 · 私人目录保持加密");
    }

    private async Task ChooseKeyAsync()
    {
        string? key = PickFile("选择 git-crypt 备份密钥", "git-crypt 密钥 (*.key)|*.key|所有文件 (*.*)|*.*",
            Path.GetDirectoryName(settings.KeyBackup));
        if (key is not null)
            await UnlockAsync(key);
    }

    private async Task UnlockAsync(string key)
    {
        ProgressMessage.Text = "正在解锁私人目录。";
        await deployment.UnlockAsync(key);
        await NextAsync(5, "明文验证通过");
    }

    private async Task FinishPageAsync()
    {
        Page(6, Titles[6], "正在获取 GitHub 最新提交并比较本机工作副本。");
        ProgressMessage.Text = "可以安全快进时，向导会更新本机内容。";
        SetActions("重试云端更新", FinishPageAsync);
        finishReport = await deployment.FinishAsync();
        ShowCompletedPage();
    }

    private void ShowCompletedPage()
    {
        SyncReport report = finishReport ?? throw new InvalidOperationException("请先获取云端同步状态。");
        HelpActions.Children.Clear();
        ErrorPanel.Visibility = Visibility.Collapsed;
        bool vaultOpen = deployment.IsObsidianVaultOpen();
        stepNotes[6] = report.NeedsRetry ? "云端更新待处理" : vaultOpen ? "知识库已打开" : "仓库已验证";
        UpdateSteps(6);
        PageTitle.Text = report.NeedsRetry ? "同步待处理" : report.Ahead > 0 || report.Changes.Count > 0
            ? "知识库已就绪，本机有内容待同步" : "知识库已就绪";
        string privacy = !deployment.HasPrivateDirectory ? "未发现 git-crypt 加密文件。" : report.PrivateDirectoryLocked
            ? "私人目录保持加密，已从本机文件树排除。" : "私人目录明文验证通过。";
        PageIntro.Text = $"{report.Headline}{Environment.NewLine}GitHub 仓库：{settings.Repository}（{deployment.Branch}）" +
            $"{Environment.NewLine}SSH 身份：{deployment.Ssh.Account}{Environment.NewLine}本机工作副本：{settings.Vault}{Environment.NewLine}{privacy}";
        ShowDetails(vaultOpen ? OpenVaultDescription()
            : deployment.ObsidianIsRunning()
            ? $"Obsidian 已运行。如果还未打开此知识库，请在 Obsidian 中选择 {settings.Vault}，或退出后从向导打开。"
            : $"可以在 Obsidian 中打开整个 {settings.Vault}。");
        ShowSelectable(report.Describe() + Environment.NewLine + Environment.NewLine + deployment.SoftwareSummary());
        ProgressMessage.Text = "";
        if (report.NeedsRetry)
        {
            if (report.Reason is not null)
                ShowError(report.Reason);
            SetActions("重试云端更新", FinishPageAsync, "打开本机知识库", OpenBrainAsync);
            AddHelp("返回首页", Welcome);
        }
        else
            SetActions("打开知识库", OpenBrainAsync, "返回首页", () =>
            {
                Welcome();
                return Task.CompletedTask;
            });
    }

    private async Task OpenBrainAsync()
    {
        if (deployment.ObsidianIsRunning() && !deployment.IsObsidianVaultOpen())
            throw new InvalidOperationException($"请先查看 Obsidian 是否已打开 {settings.Vault}，或从系统托盘完全退出再启动。");
        ProgressMessage.Text = "正在打开 Obsidian，检查程序窗口和知识库。";
        try
        {
            bool vaultOpened = await deployment.OpenObsidianAsync();
            if (finishReport?.NeedsRetry != true)
            {
                stepNotes[6] = vaultOpened ? "知识库已打开" : "程序已启动";
                UpdateSteps(6);
            }
            if (vaultOpened)
                ShowDetails(OpenVaultDescription());
            ProgressMessage.Text = vaultOpened ? "Obsidian 知识库检查通过。"
                : $"Obsidian 已启动。若仍在库管理器，请选择 {settings.Vault}。";
        }
        catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            ProgressMessage.Text = "Obsidian 启动检查未通过。";
            ShowError(error.Message);
            HelpActions.Children.Clear();
            AddHelp("返回同步结果", ShowCompletedPage);
            SetActions("重新启动检查", OpenBrainAsync, "检查或修复 Obsidian", async () =>
            {
                Page(2, Titles[2]);
                await SoftwareAsync(2, offerPicker: false, startupFailure: error.Message);
            });
        }
    }

    private string OpenVaultDescription() => finishReport?.PrivateDirectoryLocked == true
        ? $"Obsidian 已打开 {settings.Vault}。左侧文件树可浏览普通笔记，私人目录保持加密。"
        : $"已确认 Obsidian 打开了整个 {settings.Vault}。左侧文件树可浏览全部目录。";

    private void Page(int step, string title, string intro = "")
    {
        StepCaption.Text = step < 0 ? "" : $"步骤 {step + 1} / {Titles.Length}";
        StepCaption.Visibility = step < 0 ? Visibility.Collapsed : Visibility.Visible;
        PageTitle.Text = title;
        PageIntro.Text = intro;
        DetailsPanel.Visibility = Visibility.Collapsed;
        HashPanel.Visibility = Visibility.Collapsed;
        TrustedHash.Clear();
        Selectable.Visibility = Visibility.Collapsed;
        Selectable.Clear();
        ProfilePanel.Visibility = Visibility.Collapsed;
        ReviewVersions.Visibility = Visibility.Collapsed;
        HelpActions.Children.Clear();
        ProgressMessage.Text = "";
        ErrorPanel.Visibility = Visibility.Collapsed;
        UpdateSteps(step);
        PageScroll.ScrollToTop();
    }

    private void UpdateSteps(int current) => StepList.ItemsSource = Titles.Select((title, index) => new
    {
        Number = (index + 1).ToString("00"),
        Title = title,
        Status = stepNotes[index],
        Active = current == index
    }).ToArray();

    private string? PickFile(string title, string filter, string? initialDirectory = null)
    {
        string directory = initialDirectory ?? settings.SoftwareBackup;
        var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = filter,
            CheckFileExists = true,
            InitialDirectory = Directory.Exists(directory) ? directory : AppContext.BaseDirectory
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private void ShowDetails(string text)
    {
        DetailsText.Text = text;
        DetailsPanel.Visibility = Visibility.Visible;
    }

    private void ShowSelectable(string text)
    {
        Selectable.Text = text;
        Selectable.Visibility = Visibility.Visible;
    }

    private void AddLink(string label, string url) => AddHelp(label, () => OpenLink(url));

    private void AddAsyncHelp(string label, Func<Task> action)
    {
        var button = new Button { Content = label };
        button.Click += async (_, _) => await RunAsync(action);
        HelpActions.Children.Add(button);
    }

    private void AddHelp(string label, Action action)
    {
        var button = new Button { Content = label };
        button.Click += (_, _) =>
        {
            try { action(); }
            catch (Exception error) { ShowError(error.Message); }
        };
        HelpActions.Children.Add(button);
    }

    private static void OpenLink(string url)
    {
        using Process? browser = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private void SetActions(string? primaryLabel, Func<Task>? primary, string? secondaryLabel = null, Func<Task>? secondary = null)
    {
        primaryAction = primary;
        secondaryAction = secondary;
        Primary.Content = primaryLabel;
        Primary.Visibility = primary is null ? Visibility.Collapsed : Visibility.Visible;
        Secondary.Content = secondaryLabel;
        Secondary.Visibility = secondary is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task RunAsync(Func<Task>? action)
    {
        if (busy || action is null)
            return;
        busy = true;
        ErrorPanel.Visibility = Visibility.Collapsed;
        Primary.IsEnabled = Secondary.IsEnabled = false;
        ProfilePanel.IsEnabled = false;
        Activity.Visibility = Visibility.Visible;
        try
        {
            await action();
        }
        catch (Exception error)
        {
            ProgressMessage.Text = "此操作未完成，可以处理后重试。";
            ShowError(error.Message);
        }
        finally
        {
            busy = false;
            Activity.Visibility = Visibility.Collapsed;
            Primary.IsEnabled = Secondary.IsEnabled = true;
            ProfilePanel.IsEnabled = true;
        }
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
        ErrorPanel.BringIntoView();
    }

    private async void PrimaryClick(object sender, RoutedEventArgs args) => await RunAsync(primaryAction);
    private async void SecondaryClick(object sender, RoutedEventArgs args) => await RunAsync(secondaryAction);
    private void CancelWaitClick(object sender, RoutedEventArgs args) => sshWait?.Cancel();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (busy)
        {
            e.Cancel = true;
            if (sshWait is not null)
                sshWait.Cancel();
            else
                ShowError("当前操作正在运行，请等待完成。");
        }
        base.OnClosing(e);
    }
}
