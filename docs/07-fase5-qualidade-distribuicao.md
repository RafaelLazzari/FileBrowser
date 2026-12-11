# Fase 5 — Distribuição, qualidade e experiência

Concluída em 11/12/2026.

![Tema escuro em inglês](img/main-dark-english.png)

## O que foi entregue

| Área | Entrega |
|---|---|
| Instalador e atualização | **Velopack 1.2.161.** `build/package.ps1 -Version x.y.z [-UpdateUrl …]` publica o app self-contained e gera em `artifacts/installer` o `FileBrowserApp-win-Setup.exe`, o pacote portátil e os arquivos de atualização. Testado localmente: Setup de 61 MB. Ajuda → Verificar atualizações baixa a versão nova e reinicia nela. |
| Release no GitHub | `.github/workflows/release.yml`: uma tag `v1.2.3` roda os testes, gera os pacotes (com delta em relação à release anterior) e publica a release. O app instalado por ela já aponta para as releases do repositório. |
| Temas | Ferramentas → Tema: igual ao sistema, claro ou escuro. A escolha é salva e aplicada na hora ao app inteiro, inclusive aos diálogos. |
| Idioma | Ferramentas → Idioma: português (Brasil) ou inglês. A troca vale na próxima abertura. |
| Atalhos | Ajuda → Atalhos de teclado (F1). Um teste garante que todo atalho da janela aparece na lista. Novos atalhos: Ctrl+F (buscar), Ctrl+L (URLs). |
| Acessibilidade | Botões só de ícone (⟳, ✕, ▸) têm nome acessível para leitores de tela, inclusive o de expandir pasta na árvore ("Expandir pasta-1"). Um teste falha se aparecer botão de ícone sem nome. |
| Testes de carga | `LoadTests` (categoria `Load`), no provedor em memória: listagem recursiva de 200 mil chaves, busca com filtros em 200 mil chaves, planejamento e execução de 5 mil downloads, e 20 mil jobs enfileirados, pausados, retomados e cancelados. Os limites de tempo são folgados para pegar regressões de complexidade. Total: cerca de 10 s. |

![Atalhos](img/dialog-shortcuts.png)

## Como gerar o instalador

```powershell
./build/package.ps1 -Version 0.2.0 -UpdateUrl https://github.com/<org>/<repo>
```

Sem `-UpdateUrl`, o app instalado funciona normalmente, mas Verificar atualizações avisa que a atualização
automática não está configurada. O `vpk` vem do manifesto de ferramentas `.config/dotnet-tools.json`
(`dotnet tool restore`).

## Escopo da tradução (honesto)
A infraestrutura (`Localizer` + `{l:Tr '…'}` no XAML) está pronta, e o texto em português é a própria chave.
Estão traduzidos para inglês os menus, as barras de ferramentas, as abas, as colunas e os rótulos da janela
principal, além do cabeçalho de Tarefas e do rodapé. **Continuam em português** os diálogos (conta, opções,
transferências, busca etc.) e as mensagens geradas pelos ViewModels: para traduzi-los, basta envolver os textos com
`Localizer.T`/`{l:Tr}` e incluir as entradas no dicionário.

## Decisões

| # | Decisão | Motivo |
|---|---|---|
| F5‑1 | A troca de idioma vale na próxima abertura | Evita bindings de tradução por toda a interface. O custo para o usuário é baixo (é uma escolha rara). |
| F5‑2 | A URL de atualização entra na compilação (`FileBrowserUpdateUrl`, gravada em `AssemblyMetadata`) | O endereço não fica exposto como configuração editável, e cada build de release aponta para o canal certo. |
| F5‑4 | Id do pacote Velopack = `FileBrowserApp` | O Velopack instala em `%LOCALAPPDATA%\<id>` e apaga essa pasta ao desinstalar. Com o id `FileBrowser`, a desinstalação apagaria o banco (`%LOCALAPPDATA%\FileBrowser\filebrowser.db`) com as contas e a fila. |
| F5‑3 | Os testes de carga usam limites folgados e o provedor em memória | Medem complexidade, não rede: rodam em qualquer máquina e na CI. |
