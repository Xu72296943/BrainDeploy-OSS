# BrainDeploy · Despliega tu bóveda de Obsidian

[English / Todos los idiomas](README.md)

BrainDeploy es un asistente para Windows que recupera notas Markdown, archivos adjuntos y ajustes de Obsidian desde tu repositorio de GitHub. Puedes utilizar la bóveda como base de conocimiento de tu IA personal y dar acceso a las herramientas que elijas. BrainDeploy funciona sin servicios ni claves de API de IA.

## Primeros pasos

1. Descarga `BrainDeploy.exe` para Windows x64 en [GitHub Releases](../../releases/latest). Necesitas un repositorio de GitHub que ya contenga tu bóveda y tenga al menos un commit.
2. Abre el asistente y selecciona **Español** en **Idioma**. Escribe la URL o `propietario/repositorio`. Elige una carpeta vacía o nueva para clonar, o selecciona la copia de trabajo existente. Deja la rama vacía para usar la predeterminada.
3. El asistente comprueba Git, git-crypt y Obsidian. Si falta alguno, selecciona el instalador o ejecutable de Windows que te solicite.
4. Usa una clave SSH Ed25519 existente, impórtala desde una copia de seguridad o genera otra. Si es nueva, añade la **clave pública** en los ajustes de GitHub que el asistente abre y espera la validación. Para clonar basta el permiso de lectura. Para enviar cambios se necesita permiso de escritura.
5. Revisa el estado de commits y archivos locales y abre la bóveda en Obsidian. Las actualizaciones solo avanzan mediante *fast-forward* cuando es posible. Tus cambios locales se conservan si hay conflictos.

## Notas cifradas y sincronización

Si la bóveda usa git-crypt con la clave predeterminada y una única carpeta protegida de nivel superior cuyo `README.md` también está cifrado, puedes mantenerla cifrada y oculta en ese equipo, o desbloquearla con la clave git-crypt de esa bóveda. La clave de git-crypt es independiente de la de SSH. Si no hay archivos cifrados, el asistente omite este paso. Para sincronizar las ediciones cotidianas puedes configurar el complemento Obsidian Git.

Consulta [la compilación y las pruebas](README.md#build-and-test). Código fuente bajo [licencia MIT](LICENSE).
