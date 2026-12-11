# Fase 0 — Resultado e decisões

> Data: 11/12/2026. Escopo da fase: fundação do repositório, contratos do Core, spike de UI e base de testes
> (ver `02-plano-desenvolvimento.md`, seção 3).

![Spike da tela principal](img/spike-fase0.png)

## 1. O que foi entregue

| Item | Onde |
|---|---|
| Solution .NET 10 com build centralizado (warnings como erro, analisadores, versões de pacote centralizadas) | `FileBrowser.slnx`, `Directory.Build.props`, `Directory.Packages.props`, `global.json` |
| Contratos independentes de provedor (`IStorageProvider`, `IUploadSession`, features opcionais, exceções) | `src/FileBrowser.Core` |
| Provedor em memória com dados de demonstração (50 mil arquivos em uma pasta; hierarquia de ~22 mil objetos) | `src/FileBrowser.Providers.InMemory` |
| Provedor S3 / S3‑compatível (listar, criar/excluir bucket e pasta, multipart, leitura por intervalo, cópia, metadados, presigned URL) | `src/FileBrowser.Providers.S3` |
| ViewModels sem dependência de UI, com a árvore achatada (lazy load por prefixo, páginas, pastas primeiro) | `src/FileBrowser.Presentation` |
| App Avalonia com o layout de 3 painéis (containers \| árvore‑grade \| abas) | `src/FileBrowser.App` |
| Bateria de **testes de contrato** que todo provedor deve passar | `tests/FileBrowser.Testing` |
| Testes: Core, Presentation, S3 contra MinIO (Testcontainers), UI headless com screenshot e medição de desempenho | `tests/*` |
| CI GitHub Actions (Linux + Windows) | `.github/workflows/ci.yml` |

## 2. Decisões

### D1 — Controle da árvore‑grade: `DataGrid` (MIT) com árvore achatada, e não `TreeDataGrid`
- O `Avalonia.Controls.TreeDataGrid` 12.x passou a depender de `AvaloniaUI.Licensing` e não tem licença MIT
  (faz parte da oferta comercial da Avalonia). Usá‑lo exigiria licença paga.
- Alternativa adotada: `Avalonia.Controls.DataGrid` 12.1.2 (MIT) exibindo uma **lista achatada** da árvore.
  Cada linha conhece sua profundidade (indentação) e o `ExplorerViewModel` insere/remove a subárvore ao expandir/recolher.
- A lógica da árvore fica no `FileBrowser.Presentation` (sem Avalonia) e é coberta por testes unitários.

### D2 — Eventos de coleção em lote
- O DataGrid processa inserções em lote corretamente, mas processa remoções item a item com `IndexOf` (custo quadrático).
- `RangeObservableCollection` emite **um evento por página** na inserção e **Reset** em remoções grandes (> 500 itens).

### D3 — ViewModels em projeto separado
- `FileBrowser.Presentation` só depende de `CommunityToolkit.Mvvm`. Permite testar a navegação sem UI e reaproveitar
  numa futura versão web/CLI.

### D4 — Contrato de listagem em páginas
- `ListAsync` devolve `IAsyncEnumerable<IReadOnlyList<StorageItem>>` (páginas), em ordem lexicográfica, com pastas
  virtuais no modo hierárquico. Mapeia direto para `ListObjectsV2` (S3) e `GetBlobsByHierarchy` (Azure).

### D5 — Testes de contrato compartilhados
- `StorageProviderContractTests` define o comportamento esperado; cada provedor herda e só informa como criar a instância.
  O provedor em memória e o S3 (MinIO) já rodam a mesma bateria. O Azure (Fase 6) só precisa de mais uma subclasse.

### D6 — Executor de testes
- .NET 10 exige o Microsoft.Testing.Platform para `dotnet test` (configurado em `global.json`).
- xUnit v3 4.x. Sem Docker local, os testes de MinIO aparecem como **ignorados**; na CI Linux
  (`FILEBROWSER_REQUIRE_DOCKER=true`) eles **falham** se o Docker faltar.

### D7 — Adiado para a Fase 1
- `FileBrowser.Infrastructure` (SQLite, `ISecretStore`, configurações) e DI com `Microsoft.Extensions.Hosting`:
  só fazem sentido junto do cadastro de contas. No spike a composição é manual em `App.axaml.cs`.
- Credenciais avançadas (SSO, AssumeRole): Fase 3, conforme o plano.

## 3. Medições do spike

Máquina de desenvolvimento, build Debug, Avalonia headless + Skia (renderização real, sem janela):

| Cenário | Resultado |
|---|---|
| ViewModel: gerar 50 mil itens + expandir + recolher (sem UI) | ~0,5 s no total |
| DataGrid: expandir pasta com 50.000 arquivos (50 páginas de 1.000) | ~3,9 s no total, ~80 ms por página |
| DataGrid: rolar até a última linha | 34 ms |
| DataGrid: recolher 50.000 linhas | 28 ms |
| Linhas materializadas como controles | 17 (virtualização funcionando) |

**Conclusão:** o DataGrid MIT atende. O custo está na inserção incremental (`DataGridCollectionView` processa item a item);
como chega em páginas, a UI continua respondendo entre elas.

**Ações para a Fase 1:**
1. Limitar a carga automática por pasta (ex.: 5.000 itens) com uma linha **"Carregar mais…"**, como o S3 Browser faz
   com paginação; evita gastar requisições LIST em pastas com milhões de objetos.
2. Medir de novo no Release, com janela real, e avaliar `Reset` para páginas inseridas no fim da lista.
3. Ordenação por coluna feita pelo ViewModel (por nível da árvore). A ordenação nativa do DataGrid fica desligada
   porque quebraria a hierarquia.

## 4. Riscos e pendências

| Item | Situação |
|---|---|
| Testes de contrato S3 contra MinIO | **Ainda não executados** nesta máquina (Docker Desktop parado). Rodarão na CI Linux ou localmente com Docker ligado. |
| Imagem do MinIO | Fixada em `RELEASE.2025-04-22T22-12-26Z`. A MinIO parou de publicar imagens community no Docker Hub no fim de 2025; se a imagem sumir, trocar por outro S3‑compatível (ex.: SeaweedFS, Garage) ou por um bucket AWS de testes. |
| Feeds NuGet | A máquina tem um feed corporativo além do nuget.org. O aviso NU1507 foi mantido como aviso (não erro). Recomendado: `nuget.config` no repositório restrito ao nuget.org (pendente de aprovação). |
| `HeadlessUnitTestSession.Dispose` trava no Avalonia 12.2 | Contornado com uma sessão única por processo de teste. |
| Emojis como ícones renderizavam de forma inconsistente | Substituídos por ícones vetoriais (Material Design Icons, Apache 2.0). |

## 5. Como rodar

```powershell
dotnet build
dotnet test
dotnet run --project src/FileBrowser.App
```

Para ver também uma conta S3 real ou MinIO no app (provisório até a Fase 1):

```powershell
$env:FILEBROWSER_S3_ENDPOINT = "http://localhost:9000"   # omitir para AWS
$env:FILEBROWSER_S3_ACCESS_KEY = "<access key>"
$env:FILEBROWSER_S3_SECRET_KEY = "<secret key>"
# ou: $env:FILEBROWSER_S3_PROFILE = "meu-perfil"   (perfil do ~/.aws)
dotnet run --project src/FileBrowser.App
```

Atalhos na árvore: **→** expande, **←** recolhe/vai ao pai, **Enter** ou duplo clique entra na pasta, **Backspace** sobe um nível.
