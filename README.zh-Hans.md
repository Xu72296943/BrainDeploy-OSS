# BrainDeploy · 为 Obsidian 和个人 AI 大脑部署知识库

[English / 所有语言](README.md)

BrainDeploy 是一个 Windows 部署向导。它把你指定的 GitHub 仓库部署成 Obsidian 能打开的本地知识库，让多台电脑从同一来源恢复 Markdown 笔记、附件和随库保存的配置。

这套知识库也可以作为个人 AI 大脑的长期资料库。用 Obsidian 整理项目知识、决策和经验，需要时让你选用的 AI 工具读取获授权的笔记。BrainDeploy 负责部署和安全更新，运行时无需 AI 服务或 API 密钥。知识库和仓库权限由你管理。

## 安装与开始

从 [GitHub Releases](../../releases/latest) 下载 Windows x64 独立版 `BrainDeploy.exe`。准备一个已有内容的 GitHub 知识库仓库，运行向导，根据提示检查 Git、git-crypt 和 Obsidian。选用自己有权访问的仓库和 SSH 密钥。需要补装工具时，向导会提示选择相应安装包。

可在首页切换「语言」，设置立即生效并保存到本机。默认采用受支持的 Windows 显示语言，其他情况使用英语。

## 配置你的知识库

1. 在首页填写 GitHub 仓库链接或 `所有者/仓库名`，输入或选择本机文件夹。新克隆使用空目录或尚不存在的目录。开始部署后，最近一次配置保存在 `%LOCALAPPDATA%\BrainDeploy\profile.json`，其中只有仓库、路径、分支和选填的账号提示。
2. 「高级设置」里的分支留空会从 GitHub 检测默认分支。可指定其他已存在的分支。预期 GitHub 用户名可以留空，让向导显示实际识别的身份。
3. 在 SSH 步使用本机已有 Ed25519 密钥、从备份导入或生成新密钥。GitHub 已登记的密钥可以直接验证。需要登记新公钥时，向导打开 GitHub 设置页并等待生效。协作者使用自己的账号和密钥，只要对目标仓库有读取权限。若要把本地笔记推回 GitHub，还需要写入权限。
4. 已有工作副本的 `origin` 及当前分支需与配置一致。与目标仓库一致的 HTTPS 拉取地址会改为 SSH，以便之后使用已验证的密钥。向导保留显式设置的推送地址。更新采用快进，完成页显示本机与 GitHub 的提交、未提交文件及隐私状态。

界面位于 `MainWindow.xaml` 和 `MainWindow.xaml.cs`。配置读写位于 `DeploymentProfile.cs`，GitHub 认证与更新分别位于 `GitHubSsh.cs` 和 `VaultSync.cs`。

## 新电脑只同步普通笔记

第 4 步用 SSH 验证 GitHub 仓库权限。没有 git-crypt 加密文件的知识库会跳过第 6 步。向导会按仓库中提交的 `.gitattributes` 识别加密范围，支持由默认 git-crypt 密钥保护的一个顶层目录。该目录内的跟踪文件（包括 `README.md`）都应受保护。解锁密钥独立于 SSH，可以按每台电脑的用途选择。

- 选「仅同步，保持加密」，普通笔记照常用 Git 同步。受保护目录随仓库保留密文，并排除在本机 Obsidian 工作区之外。
- 选「选择密钥解锁」，导入 `brain-git-crypt.key` 后在本机查看私人目录。已经仅同步的电脑可以重跑向导，在第 6 步改选解锁。只有选择解锁后，向导才会打开密钥文件选择器或使用你明确选中的本机备份。

向导保留已解锁仓库的现有密钥和本机文件。仅同步使用 Git 稀疏检出，同时保留必需的 git-crypt 过滤器。无密钥时，Git 会拒绝意外暂存私人路径下的明文。

旧版若在导入密钥后报 “Access to the path 'unlock.key' is denied”，可以把密钥复制到有写权限的目录，取消副本的只读属性，再选择该副本。新版只复制文件内容，导入只读备份时会保留其原属性。

如需在 Obsidian 中持续同步修改，可以为自己的知识库配置 Obsidian Git 插件。这个向导会保留随仓库提交的插件配置。能否推送取决于仓库写入权限。

## 本地开发

在 Windows 上安装支持 .NET 10 的 SDK。从仓库根目录运行以下命令。

```powershell
dotnet build .\BrainDeploy.csproj
dotnet run --project .\checks\BrainDeploy.Checks.csproj -- '.\packages\git-crypt-0.7.0.exe' '.\packages\Git-2.56.1.2-64-bit.exe'
```

检查程序使用临时仓库和密钥，覆盖安装检测、SSH 导入、完整克隆、git-crypt 解锁和安全同步。测试使用本机安装的 Git 和指定的安装包。

要额外验证 GitHub 实际访问，可在上述检查命令末尾加 `--live-ssh-import --brain=你的账号/你的Brain仓库`。此检查使用本机已登记的 Ed25519 密钥，克隆已授权的 Brain 和另一个 GitHub 公共仓库到临时目录。

## 发布独立 EXE

```powershell
dotnet publish .\BrainDeploy.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o .\publish
```

将 `publish\BrainDeploy.exe` 和需要的软件安装包放在方便携带的位置。知识库由你选择的 GitHub 仓库恢复，SSH 私钥和 git-crypt 解锁密钥请单独安全备份。

## 许可证

BrainDeploy 源码使用 [MIT 许可证](LICENSE)。Git、git-crypt、Obsidian 及独立版包含的 .NET 运行时适用各自的许可条款。
