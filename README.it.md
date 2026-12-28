# BrainDeploy · Configura il tuo vault Obsidian

[English / Tutte le lingue](README.md)

BrainDeploy è una procedura guidata per Windows che ripristina note Markdown, allegati e impostazioni di Obsidian da un repository GitHub. Il vault può diventare la base di conoscenza della tua IA personale. Decidi tu a quali strumenti consentire l’accesso. BrainDeploy non richiede servizi di IA né chiavi API.

## Per iniziare

1. Scarica `BrainDeploy.exe` per Windows x64 da [GitHub Releases](../../releases/latest). Serve un repository GitHub che contenga già il vault e almeno un commit.
2. Avvia la procedura guidata e seleziona **Italiano** da **Lingua**. Indica l’URL del repository o `proprietario/repository`. Scegli una cartella nuova o vuota per clonare, oppure una copia di lavoro esistente. Lascia vuoto il ramo per usare quello predefinito.
3. La procedura controlla Git, git-crypt e Obsidian. Se manca un programma, seleziona il relativo file di installazione o eseguibile per Windows.
4. Usa una chiave SSH Ed25519 esistente, importala da un backup o generane una. Se è nuova, aggiungi la **chiave pubblica** nella pagina GitHub aperta dalla procedura e attendi la verifica. L’accesso in lettura basta per clonare. Per inviare le modifiche serve l’accesso in scrittura.
5. Controlla lo stato dei commit e dei file, poi apri il vault in Obsidian. Gli aggiornamenti avvengono in fast-forward quando possibile. In caso di conflitto vengono conservate le modifiche locali.

## Note cifrate e sincronizzazione

Quando git-crypt protegge una sola cartella di primo livello con la chiave predefinita, incluso il suo `README.md`, puoi tenerla cifrata e nascosta su questo computer oppure sbloccarla con la chiave git-crypt del vault. È una chiave distinta da quella SSH. Senza file cifrati questo passaggio viene saltato. Per sincronizzare le modifiche quotidiane puoi configurare il plugin Obsidian Git.

Vedi [compilazione e verifiche](README.md#build-and-test). Il codice sorgente è distribuito con [licenza MIT](LICENSE).
