# BrainDeploy · Deploy an Obsidian vault for your personal AI knowledge base

**English** · [简体中文](README.zh-Hans.md) · [Español](README.es.md) · [Français](README.fr.md) · [Deutsch](README.de.md) · [Italiano](README.it.md) · [Português (Brasil)](README.pt-BR.md) · [Русский](README.ru.md) · [日本語](README.ja.md) · [한국어](README.ko.md)

BrainDeploy is a Windows wizard that restores Markdown notes, attachments, and versioned Obsidian settings from a GitHub repository you control. It provisions a local vault on each computer and safely updates existing working copies.

Use the vault as the durable knowledge base for a personal AI system. Keep project notes, decisions, and procedures in Obsidian, and grant the AI tools you choose access to the notes they need. BrainDeploy itself runs without an AI account or API key.

## Install and deploy

1. Download the standalone Windows x64 `BrainDeploy.exe` from [GitHub Releases](../../releases/latest). You need a GitHub repository that already contains your vault and at least one commit.
2. Open BrainDeploy and set **Language** on the first page. It defaults to a supported Windows display language, or English otherwise. Your selection is saved locally and applies immediately.
3. Enter a GitHub repository URL or `owner/repository`, and choose a local folder. To clone, use a new or empty folder. To update, select the existing Git working copy. Leave the branch blank to use the repository's default branch. The advanced account field is optional.
4. Let the wizard check Git for Windows, git-crypt, and Obsidian. If a tool is missing, choose its Windows installer or executable as prompted. You can review installed versions and select a replacement package.
5. Use an existing Ed25519 SSH key, import one from a backup, or generate a new key. For a new key, sign in to GitHub and add the **public** key on the page the wizard opens. The wizard waits for authentication. Read access is sufficient for deployment. Push access is required to send note changes back.
6. Finish deployment and open the vault in Obsidian. The summary shows the local and fetched commits, commits pending push or pull, and uncommitted changes.

Existing work must have an `origin` and current branch that match your choices. A matching HTTPS fetch URL is changed to SSH so the verified key is used. An explicit push URL is preserved. The wizard fast-forwards when possible and leaves divergent commits and conflicting local edits for you to resolve.

## Encrypted notes and ongoing sync

- For unencrypted vaults, the privacy step is skipped. The supported git-crypt layout uses the default key, with all tracked files in one top-level private folder covered by `.gitattributes`, including an encrypted `README.md`.
- Choose **Sync only, keep encrypted** on a computer that should only display ordinary notes. Git retains the ciphertext and the private folder is excluded from the Obsidian working tree.
- Choose **Select a key to unlock** if that computer needs to open the encrypted notes. Use a key exported from the same vault. This git-crypt key is separate from your GitHub SSH identity. Keep both kinds of secret keys in a safe backup.
- To sync routine edits, use the Obsidian Git plugin with your repository and write permission. BrainDeploy preserves plugin configuration stored in the vault but does not run ongoing synchronization itself.

## Build and test

Install the .NET 10 SDK or a compatible newer SDK on Windows. Put the example dependency packages in `packages/`, or pass their actual locations.

```powershell
dotnet build .\BrainDeploy.csproj
dotnet run --project .\checks\BrainDeploy.Checks.csproj -- '.\packages\git-crypt-0.7.0.exe' '.\packages\Git-2.56.1.2-64-bit.exe'
dotnet publish .\BrainDeploy.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o .\publish
```

The checks use temporary repositories and keys. To also test live GitHub access, add `--live-ssh-import --brain=owner/vault` to the checks command and use an Ed25519 identity already authorized for that repository.

The UI is in `MainWindow.xaml` and `MainWindow.xaml.cs`. Localized messages are embedded from `Localization/`. Keep the same format placeholders when editing translations.

## License

BrainDeploy source is available under the [MIT License](LICENSE). Git, git-crypt, Obsidian, and the .NET runtime have their own licenses.
