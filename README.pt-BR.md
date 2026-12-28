# BrainDeploy · Configure seu cofre do Obsidian

[English / Todos os idiomas](README.md)

O BrainDeploy é um assistente para Windows que restaura notas Markdown, anexos e configurações do Obsidian de um repositório do GitHub. O cofre pode servir como base de conhecimento para sua IA pessoal. Você decide quais ferramentas podem acessar as notas. O BrainDeploy funciona sem serviços de IA ou chaves de API.

## Primeiros passos

1. Baixe o `BrainDeploy.exe` para Windows x64 em [GitHub Releases](../../releases/latest). Use um repositório do GitHub que já contenha seu cofre e tenha pelo menos um commit.
2. Abra o assistente e selecione **Português (Brasil)** em **Idioma**. Digite a URL do repositório ou `proprietário/repositório`. Para clonar, use uma pasta nova ou vazia. Para atualizar, selecione a cópia de trabalho existente. Deixe a opção de branch vazia para usar a padrão.
3. O assistente verifica Git, git-crypt e Obsidian. Se um programa estiver faltando, selecione o instalador ou executável para Windows solicitado.
4. Use uma chave SSH Ed25519 existente, importe uma cópia de segurança ou gere uma chave. Se for nova, adicione a **chave pública** na página de configurações do GitHub que será aberta e aguarde a validação. A permissão de leitura basta para clonar. Para enviar alterações, é preciso ter permissão de escrita.
5. Confira os commits e o estado dos arquivos locais e abra o cofre no Obsidian. Quando possível, a atualização é feita por avanço rápido (*fast-forward*). Em caso de conflito, as alterações locais são preservadas.

## Notas criptografadas e sincronização

Se o git-crypt proteger uma única pasta de nível superior com a chave padrão, incluindo o arquivo `README.md` dessa pasta, você pode mantê-la criptografada e oculta neste computador ou desbloqueá-la com a chave git-crypt do mesmo cofre. Essa chave é distinta da chave SSH. Sem arquivos criptografados, a etapa é ignorada. Para sincronizar as edições diárias, configure o plugin Obsidian Git.

Veja [compilação e testes](README.md#build-and-test). Código-fonte sob a [licença MIT](LICENSE).
