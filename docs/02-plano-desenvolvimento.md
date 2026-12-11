# Plano de desenvolvimento — FileBrowser (nome provisório)

> Cliente desktop para armazenamento em nuvem, inspirado no S3 Browser (ver `01-estudo-s3browser.md`).
> Fase inicial: **Amazon S3** (e S3‑compatíveis). Evolução: **Azure Blob Storage**.

## 1. Objetivos

1. Mesma ideia de telas do S3 Browser: **buckets à esquerda**, **árvore de diretórios e arquivos à direita**,
   painel de abas de detalhe embaixo.
2. Transferências robustas (multipart, paralelismo, fila persistente, pausa/retomada, retry).
3. Arquitetura **agnóstica de provedor** desde o dia 1, para que o Azure Blob entre como um novo "plugin" e não
   como uma reescrita.
4. Diferenciais sobre o S3 Browser: multiplataforma, multi‑cloud, árvore expansível, busca recursiva, UI moderna.

**Fora de escopo no MVP:** CloudFront, IAM/Bucket Sharing Wizard, replicação, CLI, licenciamento Free/Pro.

## 2. Decisões de arquitetura

### 2.1 Stack recomendada

| Camada | Escolha | Motivo |
|---|---|---|
| Runtime | **.NET 10 (LTS)** | Time já é .NET; ótimo para I/O paralelo e streams grandes |
| UI | **Avalonia UI** (MVVM) | Desktop nativo multiplataforma (Windows, macOS, Linux), XAML familiar para quem conhece WPF |
| MVVM | CommunityToolkit.Mvvm | Source generators, comandos assíncronos |
| DI / host | Microsoft.Extensions.Hosting | Configuração, logging e DI padronizados |
| S3 | **AWSSDK.S3** + AWSSDK.SSO/SSOOIDC + AWSSDK.SecurityToken | SDK oficial, cobre todos os tipos de credencial |
| Azure (fase 6) | **Azure.Storage.Blobs** + Azure.Identity | SDK oficial; Entra ID, chave, SAS, connection string |
| Persistência local | SQLite (Microsoft.Data.Sqlite) | Contas, fila de tarefas, jobs de sync, cache de listagem |
| Segredos | DPAPI (Windows) / Keychain (macOS) / libsecret (Linux) atrás de uma interface `ISecretStore` | Nunca gravar chave em texto plano |
| Logs | Serilog (arquivo + sink para a aba Event Log) | |
| Testes | xUnit, **Testcontainers** com **MinIO** (S3) e **Azurite** (Azure) | Testes de integração sem custo de nuvem |
| Empacotamento | Velopack (instalador + auto‑update) | Multiplataforma, simples |

**Alternativas avaliadas:**
- *WPF*: mais maduro no Windows, porém só Windows (repete a limitação do S3 Browser).
- *Electron/Tauri + Angular*: aproveita o front do time, mas o motor de transferência ficaria em Node/Rust e o
  consumo de memória/integração com o SO é pior para milhões de objetos.

> ✅ Validado na Fase 0: o `TreeDataGrid` 12.x é comercial; adotado o `DataGrid` (MIT) com árvore achatada no
> ViewModel. 50 mil linhas com virtualização funcionando. Detalhes em `03-fase0-decisoes.md`.

### 2.2 Estrutura da solução

```
FileBrowser.sln
├─ src/
│  ├─ FileBrowser.Core/            # Domínio e contratos — sem dependência de SDK de nuvem
│  │   ├─ Abstractions/            # IStorageProvider, IStorageAccount, capacidades
│  │   ├─ Models/                  # StorageContainer, StorageItem, ItemVersion, Metadata...
│  │   ├─ Transfers/               # Motor de fila, agendador, retry, throttle, checksum
│  │   └─ Sync/                    # Comparador e planejador de sincronização
│  ├─ FileBrowser.Providers.S3/    # Implementação AWS S3 / S3-compatível
│  ├─ FileBrowser.Providers.Azure/ # (Fase 6) Implementação Azure Blob
│  ├─ FileBrowser.Infrastructure/  # SQLite, ISecretStore, logging, configurações
│  └─ FileBrowser.App/             # Avalonia: Views, ViewModels, diálogos
└─ tests/
   ├─ FileBrowser.Core.Tests/
   ├─ FileBrowser.Providers.S3.Tests/      # MinIO via Testcontainers
   └─ FileBrowser.Providers.Azure.Tests/   # Azurite via Testcontainers
```

### 2.3 Abstração de provedor (ponto central do projeto)

A UI e o motor de transferências conversam **somente** com estas interfaces. Cada provedor declara o que suporta,
e a UI esconde/desabilita o que não existe.

```csharp
public interface IStorageProvider
{
    ProviderKind Kind { get; }                     // AmazonS3, S3Compatible, AzureBlob
    ProviderCapabilities Capabilities { get; }     // flags: Versioning, Acl, Tags, StorageTiers, Lifecycle...

    Task<IReadOnlyList<StorageContainer>> ListContainersAsync(CancellationToken ct);
    Task CreateContainerAsync(string name, ContainerOptions opt, CancellationToken ct);
    Task DeleteContainerAsync(string name, CancellationToken ct);

    // Listagem hierárquica (prefixo + delimitador) paginada — base da árvore
    IAsyncEnumerable<StorageItem> ListAsync(string container, string prefix, ListOptions opt, CancellationToken ct);

    Task<ItemProperties> GetPropertiesAsync(ItemRef item, CancellationToken ct);
    Task SetMetadataAsync(ItemRef item, ItemMetadata metadata, CancellationToken ct);
    Task DeleteAsync(string container, IReadOnlyList<string> keys, CancellationToken ct);   // lote
    Task CopyAsync(ItemRef source, ItemRef target, CopyOptions opt, CancellationToken ct);  // server-side

    // Transferência em blocos — o motor de fila orquestra; o provedor só sabe fazer cada parte
    Task<IUploadSession>  BeginUploadAsync(ItemRef target, UploadOptions opt, CancellationToken ct);
    Task<Stream>          OpenReadRangeAsync(ItemRef item, long offset, long length, CancellationToken ct);

    Task<Uri> CreateShareUrlAsync(ItemRef item, TimeSpan expiry, SharePermissions perms, CancellationToken ct);
}

// Recursos opcionais via interfaces separadas (o provedor implementa só o que suporta):
// IVersioningFeature, ITaggingFeature, IAclFeature, ITieringFeature, IArchiveRestoreFeature,
// ILifecycleFeature, ICorsFeature, IBucketPolicyFeature, IEncryptionFeature, IWebsiteFeature...
```

### 2.4 Mapeamento S3 × Azure Blob (garante que a abstração serve para os dois)

| Conceito do app | Amazon S3 | Azure Blob Storage |
|---|---|---|
| Conta | Credencial AWS (+ região/endpoint) | Storage Account |
| Container (painel esquerdo) | Bucket | Container |
| Pasta virtual | Prefixo + delimitador `/` (`ListObjectsV2`) | `GetBlobsByHierarchy` (ou diretório real com HNS/ADLS Gen2) |
| Upload grande | Multipart Upload (partes ≥ 5 MB, até 10.000) | Block Blob: `StageBlock` + `CommitBlockList` (até 50.000 blocos) |
| Download paralelo | GET com `Range` | GET com `Range` |
| Cópia server‑side | `CopyObject` / `UploadPartCopy` (> 5 GB) | `StartCopyFromUri` / `SyncCopyFromUri` |
| Metadados | Headers + `x-amz-meta-*` | HTTP properties + metadata |
| Tags | Object tagging | Blob index tags |
| Classe de armazenamento | STANDARD, IA, GLACIER, DEEP_ARCHIVE… | Access tier: Hot, Cool, Cold, Archive |
| Restaurar arquivo morto | `RestoreObject` (dias + tier) | Rehydrate (mudar tier; prioridade Standard/High) |
| Versões | Object versioning + delete markers | Blob versioning + soft delete |
| Link temporário | Presigned URL (máx. 7 dias com IAM user) | SAS token (service/user delegation) |
| Permissões | ACL + Bucket Policy + Public Access Block | RBAC (Entra ID) + nível de acesso público do container + stored access policies |
| Lifecycle | Por bucket | Por storage account (management policy) |
| CORS | Por bucket | Por storage account (service properties) |
| Criptografia | SSE‑S3, SSE‑KMS, SSE‑C | Microsoft‑managed, CMK (Key Vault), CPK |
| Autenticação | Access key, perfil, SSO, AssumeRole, EC2 role | Account key, connection string, SAS, Entra ID (navegador/device code/CLI) |

**Consequências para o design:**
- Lifecycle e CORS ficam em nível de *conta* no Azure → a UI de configuração deve ser associada ao "escopo" que o
  provedor informa (container ou conta), não fixada no bucket.
- ACL não existe no Azure → aba Permissions é renderizada por provedor (ACL no S3, nível de acesso/RBAC no Azure).
- O motor de upload trabalha com "sessão de upload em blocos" genérica — S3 e Azure só diferem no commit final.

### 2.5 Layout da tela principal (nosso app)

```
┌────────────────────────────────────────────────────────────────────────────────────┐
│ [Conta ▾ prod-aws]  Arquivo  Container  Itens  Ferramentas  Ajuda      🔍 busca     │
├───────────────────────┬────────────────────────────────────────────────────────────┤
│ CONTAINERS     [+][🗑] │ ⌂ meu-bucket › imagens › 2026 ›          [Flat] [Filtro]  │
│ 🔎 filtrar...          │ [⬆ Upload][⬇ Download][📁 Nova pasta][🗑][⟳]              │
│ ───────────────────── │ ──────────────────────────────────────────────────────────│
│ ☁ AWS prod            │ Nome                     Tamanho   Modificado   Classe     │
│   ▣ meu-bucket   ◀    │ ▾ 📁 imagens                                               │
│   ▣ logs              │   ▾ 📁 2026                                                │
│   ▣ backups           │       📄 foto1.jpg       2,3 MB   10/12/2026   STANDARD    │
│ ☁ MinIO local         │       📄 foto2.jpg       1,9 MB   10/12/2026   STANDARD    │
│   ▣ dev               │   ▸ 📁 2025                                                │
│ (Azure — fase 6)      │ ▸ 📁 relatorios                                            │
│                       │   📄 readme.txt          1 KB     01/12/2026   STANDARD    │
├───────────────────────┴────────────────────────────────────────────────────────────┤
│ Tarefas (3) | Propriedades | Metadados | Tags | Permissões | Preview | Versões | Log │
│ ⬆ backup.zip   45%  ███████░░░░  12 MB/s   [⏸][✖]                                  │
└────────────────────────────────────────────────────────────────────────────────────┘
```

- **Esquerda:** contas agrupando seus containers (permite várias contas abertas ao mesmo tempo — algo que o
  S3 Browser não faz).
- **Direita:** árvore‑grade (tree + colunas). Pastas expandem sob demanda (lazy load por prefixo, paginado com
  "carregar mais"). Breadcrumb clicável, modo flat, filtro local e busca recursiva no servidor por prefixo/nome.
- **Embaixo:** abas contextuais, redimensionáveis e recolhíveis.

### 2.6 Motor de transferências

- Filas separadas: uploads, downloads, operações (delete, cópia, metadados) — concorrência configurável (padrão 8).
- Cada tarefa grande é dividida em partes; partes também paralelas (padrão 4 por arquivo, parte de 8–16 MB,
  ajustada para respeitar o limite de 10.000 partes do S3).
- Estado persistido no SQLite (tarefa + partes concluídas + UploadId) → retomada após fechar o app ou cair a rede.
- Retry com backoff exponencial + jitter (Polly) para erros transitórios (5xx, throttling, timeout).
- Throttle global de banda (token bucket), checksum (CRC32C/SHA‑256), política de conflito
  (perguntar/sobrescrever/pular/renomear), impedir suspensão do SO durante transferências.
- Notificação de progresso agregada a cada ~250 ms para não travar a UI.

## 3. Fases e entregas

Estimativas para **2 desenvolvedores .NET + 0,5 QA**. Sprints de 2 semanas.

### Fase 0 — Fundação (Sprint 1) — ✅ concluída em 11/12/2026 (ver `03-fase0-decisoes.md`)
- Repositório, solution, CI (build + testes + análise), padrões de código.
- Spike de UI: layout de 3 painéis no Avalonia com árvore‑grade virtualizada exibindo 50 mil itens fictícios.
- Contratos do `FileBrowser.Core` (seção 2.3) revisados com o mapeamento do Azure (seção 2.4).
- Ambiente de testes: MinIO + Azurite via Testcontainers; bucket de testes na AWS em conta sandbox.

**Pronto quando:** app abre com o layout navegável sobre dados fictícios; decisão de controle de árvore tomada.

### Fase 1 — MVP de navegação S3 (Sprints 2–3)
> ✅ **Concluída em 11/12/2026** — ver [resultado e decisões](04-fase1-navegacao-s3.md). Segredos ficaram em
> `IAccountStore` + `ISecretProtector` (DPAPI) e a DI usa só `Microsoft.Extensions.DependencyInjection`.

- Cadastro de contas: Access Key/Secret, perfil do `~/.aws/credentials`, S3‑compatível (endpoint + path‑style).
  Segredos via `ISecretStore`. Teste de conexão no cadastro.
- Painel esquerdo: listar/filtrar buckets, adicionar buckets existentes (o app não cria nem exclui buckets); múltiplas contas.
- Painel direito: árvore com lazy load e paginação ("Carregar mais…" acima de ~5.000 itens por pasta), breadcrumb,
  modo flat, filtro, ordenação por coluna feita no ViewModel.
- `FileBrowser.Infrastructure` (SQLite, `ISecretStore`) e DI com `Microsoft.Extensions.Hosting` (adiados da Fase 0).
- Operações: nova pasta, excluir (lote via `DeleteObjects`), renomear/mover (copy + delete), copiar chave/URL.
- Aba Propriedades e aba Log.

**Pronto quando:** usuário navega um bucket com 100 mil objetos sem travar e executa operações básicas.

### Fase 2 — Transferências (Sprints 4–5)
- Upload/download de arquivos e pastas, multipart nos dois sentidos, drag‑and‑drop com o SO.
- Aba Tarefas: estados (na fila, executando, pausada, falhou, concluída), pausar/retomar/cancelar/repetir, limpar concluídas.
- Persistência e retomada da fila; listagem e limpeza de multipart incompletos.
- Retry, throttle, checksum, política de conflito, filtros de inclusão/exclusão.
- Copiar/mover entre buckets e entre contas (server‑side quando mesma conta/região; streaming quando não).
- Tela de Opções (concorrência, tamanho de parte, banda, retries).

**Pronto quando:** upload de 20 GB sobrevive a queda de rede e reabertura do app; 10 mil arquivos pequenos sobem
com paralelismo e sem vazamento de memória.

### Fase 3 — Metadados, segurança e compartilhamento (Sprints 6–7)
- Abas Metadados (headers + `x-amz-meta-*`, edição em lote), Tags, Permissões (ACL), Preview (imagem, texto, hex, tabela CSV).
- Editor de Bucket Policy (JSON com validação e templates), Public Access Block, Object Ownership.
- Classe de armazenamento (por item/pasta) e criptografia (SSE‑S3/SSE‑KMS; criptografia padrão do bucket).
- Gerador de URLs pré‑assinadas (individual e em lote, exportável).
- Credenciais avançadas: SSO (IAM Identity Center), AssumeRole, MFA/GetSessionToken, variáveis de ambiente.
- Regras padrão de upload (headers, tags, classe, MIME).

### Fase 4 — Recursos avançados do S3 (Sprints 8–9)
- Versionamento: habilitar/suspender, aba Versões, restaurar, baixar, excluir permanente, "mostrar excluídos", restauração em lote.
- Glacier/Deep Archive: solicitar restore (dias + tier) e acompanhar status.
- Configurações do bucket: Lifecycle, CORS, Website, Logging, Object Lock/Retention, Requester Pays,
  Transfer Acceleration, tags de custo — em um **painel único de configurações do container** (não em dezenas de diálogos).
- Folder Sync (local ↔ S3, unidirecional): Analisar → revisar diferenças → Sincronizar; jobs salvos; regras de exclusão.
- Busca recursiva por nome/prefixo, com resultados na própria árvore‑grade.
- Exportar listagem para CSV.

### Fase 5 — Qualidade e release 1.0 (Sprint 10)
- Instalador + auto‑update (Velopack), assinatura de código, ícones e branding.
- Testes de carga (1 milhão de objetos, arquivos de 100 GB), profiling de memória.
- Acessibilidade, atalhos de teclado, temas claro/escuro, i18n (pt‑BR e en).
- Documentação de usuário e de contribuição.

**Marco: Release 1.0 (S3) ≈ 20 semanas.**

### Fase 6 — Azure Blob Storage (Sprints 11–13)
- `FileBrowser.Providers.Azure` implementando o mesmo contrato.
- Contas: connection string, account key, SAS, **Entra ID** (login interativo/device code, `DefaultAzureCredential`);
  listar storage accounts da assinatura (opcional, via Azure Resource Manager).
- Containers, árvore (`GetBlobsByHierarchy`; suporte a ADLS Gen2 com diretórios reais), upload em blocos, download por range.
- Metadados/properties, index tags, access tiers + rehydrate, versioning/soft delete, SAS generator,
  nível de acesso público do container, lifecycle e CORS no escopo da conta.
- Cópia **entre provedores** (S3 ↔ Azure) via streaming pelo motor de transferências.
- Testes de integração com Azurite + conta Azure sandbox.

**Marco: Release 2.0 (multi‑cloud) ≈ 26 semanas.**

### Backlog futuro (pós 2.0)
- CLI própria reaproveitando o `Core` (list, copy, sync, jobs agendados).
- Sync bidirecional e agendado; CDN (CloudFront / Azure Front Door); IAM/Bucket Sharing Wizard.
- Outros provedores: Google Cloud Storage, Cloudflare R2, Backblaze B2 (R2/B2 já funcionam como S3‑compatíveis).
- Security Scan (buckets públicos, sem criptografia, sem versionamento).
- Versão web/servidor compartilhando o `Core`.

## 4. Riscos e mitigações

| Risco | Impacto | Mitigação |
|---|---|---|
| Árvore com milhões de objetos travar a UI | Alto | Virtualização, lazy load por prefixo, paginação, listagem em background com `IAsyncEnumerable` |
| Abstração "vazar" conceitos do S3 e travar o Azure | Alto | Mapeamento da seção 2.4 revisado na Fase 0; capacidades opcionais por interface; testes de contrato rodando contra MinIO **e** Azurite desde cedo |
| Segurança de credenciais | Alto | Cofre do SO, nunca logar segredos, preferir SSO/Entra ID a chaves longas, revisão de segurança antes do 1.0 |
| Custos/limites de API (LIST e requisições) | Médio | Cache de listagem com TTL, `DeleteObjects` em lote, server‑side copy |
| Diferenças entre S3‑compatíveis (MinIO, Wasabi, Ceph) | Médio | Flags de compatibilidade por conta (path‑style, checksums, classes customizadas) |
| Licença/maturidade de controles Avalonia | Médio | Spike na Fase 0 com plano B definido |

## 5. Próximos passos imediatos
1. Validar a stack (seção 2.1) e o nome do produto.
2. Criar o repositório e executar a Fase 0.
3. Provisionar conta AWS sandbox (e, mais à frente, assinatura Azure sandbox) para testes.
4. Detalhar a Fase 1 em histórias com critérios de aceite.
