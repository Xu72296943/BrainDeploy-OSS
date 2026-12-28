# BrainDeploy · Einen Obsidian-Tresor bereitstellen

[English / Alle Sprachen](README.md)

BrainDeploy ist ein Windows-Assistent, der Markdown-Notizen, Anhänge und Obsidian-Einstellungen aus Ihrem GitHub-Repository wiederherstellt. Der Tresor kann als Wissensbasis für Ihre persönliche KI dienen. Sie entscheiden, welche Werkzeuge darauf zugreifen dürfen. BrainDeploy benötigt weder einen KI-Dienst noch einen API-Schlüssel.

## Erste Schritte

1. Laden Sie `BrainDeploy.exe` für Windows x64 unter [GitHub Releases](../../releases/latest) herunter. Ihr Tresor muss bereits in einem GitHub-Repository mit mindestens einem Commit liegen.
2. Starten Sie den Assistenten und wählen Sie **Deutsch** unter **Sprache**. Geben Sie die Repository-URL oder `Eigentümer/Repository` an. Wählen Sie zum Klonen einen neuen oder leeren Ordner, zum Aktualisieren eine vorhandene Arbeitskopie. Ein leeres Branch-Feld verwendet den Standardbranch.
3. Der Assistent prüft Git, git-crypt und Obsidian. Fehlt ein Programm, wählen Sie das passende Windows-Installationsprogramm oder die angeforderte ausführbare Datei.
4. Verwenden Sie einen vorhandenen Ed25519-SSH-Schlüssel, importieren Sie eine Sicherung oder erzeugen Sie einen neuen Schlüssel. Hinterlegen Sie bei einem neuen Schlüssel den **öffentlichen Schlüssel** auf der geöffneten GitHub-Seite und warten Sie auf die Prüfung. Leserechte genügen zum Klonen. Schreibrechte sind zum Pushen nötig.
5. Prüfen Sie die angezeigten Commits und lokalen Änderungen. Öffnen Sie den Tresor in Obsidian. Der Assistent aktualisiert, wenn möglich, per Fast-Forward und erhält lokale Änderungen bei Konflikten.

## Verschlüsselte Notizen und Synchronisierung

Verschlüsselt git-crypt mit dem Standardschlüssel genau einen Ordner auf oberster Ebene samt seiner `README.md`, können Sie den Ordner auf diesem PC verschlüsselt und ausgeblendet lassen oder ihn mit dem git-crypt-Schlüssel desselben Tresors entsperren. Dieser Schlüssel ist vom SSH-Schlüssel getrennt. Ohne verschlüsselte Dateien entfällt dieser Schritt. Für die laufende Synchronisierung können Sie das Plugin Obsidian Git verwenden.

Siehe [Build und Tests](README.md#build-and-test). Der Quellcode steht unter der [MIT-Lizenz](LICENSE).
