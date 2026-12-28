# BrainDeploy · Déployer un coffre Obsidian

[English / Toutes les langues](README.md)

BrainDeploy est un assistant Windows qui restaure les notes Markdown, les pièces jointes et les réglages Obsidian depuis votre dépôt GitHub. Le coffre peut servir de base de connaissances pour une IA personnelle. Vous choisissez les outils autorisés à y accéder. BrainDeploy fonctionne sans service d’IA ni clé API.

## Démarrage

1. Téléchargez `BrainDeploy.exe` pour Windows x64 sur [GitHub Releases](../../releases/latest). Votre coffre doit déjà se trouver dans un dépôt GitHub contenant au moins un commit.
2. Ouvrez l’assistant et sélectionnez **Français** dans **Langue**. Saisissez l’URL du dépôt ou `propriétaire/dépôt`. Choisissez un dossier vide ou neuf pour un clonage, ou ouvrez une copie de travail existante. Laissez le champ de la branche vide pour utiliser celle par défaut.
3. Vérifiez Git, git-crypt et Obsidian. Si un outil manque, choisissez son programme d’installation ou son exécutable Windows comme indiqué.
4. Réutilisez une clé SSH Ed25519, importez une sauvegarde ou générez une clé. Pour une nouvelle clé, ajoutez la **clé publique** sur la page des réglages GitHub ouverte par l’assistant, puis attendez la vérification. La lecture suffit pour cloner. L’écriture est nécessaire pour pousser vos modifications.
5. Consultez l’état des commits et des changements locaux, puis ouvrez le coffre dans Obsidian. La mise à jour se fait en avance rapide quand c’est possible. Les fichiers locaux sont conservés en cas de conflit.

## Notes chiffrées et synchronisation

Si git-crypt protège un seul dossier de premier niveau avec sa clé par défaut, y compris le fichier `README.md` de ce dossier, vous pouvez le garder chiffré et masqué sur ce poste ou choisir la clé git-crypt du même coffre pour le déverrouiller. Cette clé est distincte de la clé SSH. L’étape est ignorée en l’absence de fichiers chiffrés. Utilisez l’extension Obsidian Git pour synchroniser les modifications courantes.

Voir [la compilation et les tests](README.md#build-and-test). Code source sous [licence MIT](LICENSE).
