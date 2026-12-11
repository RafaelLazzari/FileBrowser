# Estudo funcional — S3 Browser (CS Browser)

> Referência para o desenvolvimento do nosso app. Levantamento feito em 11/12/2026 com base no site oficial
> (s3browser.com, versão 13.6.9) e em material de terceiros. Onde a fonte é antiga ou incompleta, isso está indicado.

## 1. Visão geral do produto

| Item | Detalhe |
|---|---|
| Nome | S3 Browser — renomeado para **CS Browser** em 2026 |
| Fabricante | Netsdk Software FZE (sem vínculo com a AWS) |
| Plataforma | Somente Windows (7 SP1 → 11; Server 2008 R2 → 2025) |
| Armazenamentos | Amazon S3, S3 Glacier, S3‑compatíveis (Wasabi, MinIO etc.), S3 China, GovCloud, European Sovereign Cloud |
| Modelo comercial | Free (uso pessoal) e Pro (US$ 49,99–59,99, licença vitalícia por máquina + 1 ano de updates) |
| Escala declarada | Arquivos de até 5 TB, buckets com milhões de objetos |

**Proposta de valor:** um "Windows Explorer para o S3" — navegação familiar, transferências robustas em fila,
e uma GUI para praticamente toda configuração de bucket que normalmente exigiria o console da AWS ou a CLI.

## 2. Layout da janela principal

```
┌──────────────────────────────────────────────────────────────────────────────┐
│ Menu: Accounts | Buckets | Files | Tools | Help                              │
├──────────────────────┬───────────────────────────────────────────────────────┤
│ [New bucket][Delete] │ Caminho: meu-bucket/pasta/subpasta/          [filtro] │
│ ──────────────────── │ [Upload][Download][New Folder][Delete][Refresh]       │
│ (filtro de buckets)  │ ───────────────────────────────────────────────────── │
│ ▸ bucket-a           │ Nome            Tamanho  Tipo   Modificado  Classe     │
│ ▸ bucket-b  (☁ CF)   │ 📁 imagens                                          │
│ ▸ bucket-c           │ 📄 relatorio.pdf 2,1 MB  PDF   10/12/2026  STANDARD   │
│ ▸ ext: bucket-x/p/   │ 📄 backup.zip   4,3 GB  ZIP   09/12/2026  GLACIER    │
│                      │                                                       │
├──────────────────────┴───────────────────────────────────────────────────────┤
│ Tabs: Tasks | Permissions | Http Headers | Tags | Properties | Preview |     │
│       Versions | Event Log                                                   │
│  (conteúdo da aba referente ao bucket/arquivo selecionado ou à fila)         │
└──────────────────────────────────────────────────────────────────────────────┘
```

### 2.1 Painel esquerdo — Buckets
- Lista todos os buckets da conta ativa (`ListBuckets`), mais os **External Buckets** (buckets/pastas de terceiros
  compartilhados com o usuário, adicionados por caminho `bucket/prefixo`).
- Botões: *New bucket*, *Delete bucket*. Filtro por nome, data de criação e região.
- Ícone especial para buckets usados como origem do CloudFront.
- **Menu de contexto / menu Buckets** (é o "hub" de configuração do bucket):
  Create, Delete, Refresh, *Copy all files to*, *Download all files to*, Edit Permissions (ACL), Add External Bucket,
  Bucket Sharing Wizard, Edit Bucket Policy, Logging, Website Configuration, Versioning, Transfer Acceleration,
  Cross‑Region Replication, Lifecycle, Cost Allocation Tags, CORS, Generate Web URLs, Change Storage Class,
  Server‑Side Encryption, CloudFront (nova distribuição, editar, invalidar, CloudFront Manager), Properties.

### 2.2 Painel direito — Arquivos e pastas
- Lista o conteúdo do prefixo atual (pastas virtuais via delimitador `/`), com barra de caminho.
- Botões: Upload, Download, New Folder, Delete, Refresh.
- **Modo flat** para buckets grandes (lista todas as chaves sem hierarquia) e paginação (página padrão de 1000).
- Filtro de exibição por nome, caminho, data/hora, classe de armazenamento e tamanho.
- Drag‑and‑drop com o Windows Explorer (upload/download) e dentro do próprio S3 (copiar/mover).
- **Menu de contexto / menu Files:** Download, Upload, Copy, Paste, Rename, Delete, Edit Permissions, Edit HTTP Headers,
  Edit Object Tags, Server‑Side Encryption, Change Storage Class, Generate Web URL, Copy URL/Key/Path,
  Open/Edit direto do S3, Advanced → *Export File List* (CSV/XML), Properties.

### 2.3 Painel inferior — Abas
| Aba | Conteúdo |
|---|---|
| **Tasks** | Fila de transferências e operações: Running, Queued, Stopped, Failed. Pausar/retomar, cancelar, repetir. A fila é persistida entre execuções. |
| **Permissions** | Editor de ACL do bucket/arquivo/pasta (grantees × READ/WRITE/READ_ACP/WRITE_ACP/FULL_CONTROL). Atalho para o Bucket Sharing Wizard. |
| **Http Headers** | Metadados do objeto (Content-Type, Cache-Control, Content-Disposition, x-amz-meta-*). Add/Edit/Delete + *Apply changes*. Funciona em lote. |
| **Tags** | Tags do objeto (chave/valor). |
| **Properties** | Detalhes: tamanho, ETag, data, classe, criptografia, status de restore do Glacier, URL. |
| **Preview** | Visualizador de imagem (zoom/pan), texto paginado, hex, tabela (CSV/Parquet). Limite padrão de 100 MB. |
| **Versions** | Versões do objeto selecionado: Download, Restore, Delete permanente, agrupar por chave, "mostrar só excluídos", restaurar do Glacier. |
| **Event Log** | Log das operações do app e chamadas ao S3 (verbosidade configurável, retenção de 30 dias). |

### 2.4 Menus superiores
- **Accounts:** conta atual, Add new account (Ctrl+Alt+N), Manage accounts (Ctrl+Alt+M), trocar de conta, Exit.
- **Buckets / Files:** ver 2.1 e 2.2.
- **Tools:** Default HTTP Headers, Default Object Tags, Uploading Filters, Compression and Encryption, Access Manager (IAM),
  Bucket Sharing Wizard, CloudFront Manager, Folder Sync Tool, Options.
- **Help:** ajuda online, checar atualização, ativar Pro, sobre.

Outros: temas Light/Dark/System, ícone na bandeja do sistema, atalhos de teclado em praticamente tudo.

## 3. Gestão de contas e credenciais

**Tipos de conta suportados:**
- Amazon S3 com Access Key + Secret Key
- S3‑compatível (endpoint customizado — MinIO, Wasabi, Ceph etc.), com classes de armazenamento customizáveis
- AWS China, GovCloud (incl. FIPS), European Sovereign Cloud
- Via **IAM Role de EC2**, **AssumeRole (STS)**, **GetSessionToken (STS)** (MFA), **SSO (IAM Identity Center)**
- Credenciais de **variáveis de ambiente** ou do arquivo **~/.aws/config / credentials**

**Segurança das credenciais:** chaves gravadas em disco criptografadas (AES‑256‑CBC + HMAC‑SHA256, chave derivada por
PBKDF2‑SHA256); opção de **senha mestra**. Exportação como arquivo criptografado ou como `credentials` da AWS (texto plano).

**Configurações por conta:** listar buckets ao abrir; lista de buckets externos; validação TLS (global/forçar/ignorar);
proxy (global, direto, autodetectar, manual com autenticação); dual‑stack IPv4/IPv6; Transfer Acceleration.
Contas podem ser organizadas em pastas, reordenadas, importadas e exportadas.

## 4. Motor de transferências (Tools → Options)

| Parâmetro | Padrão |
|---|---|
| Multipart upload | Ligado, parte de 8 MB, partes em paralelo |
| Multipart download | Ligado, parte de 100 MB (ranged GET em paralelo) |
| Uploads / downloads / outras tarefas simultâneas | 8 / 8 / 8 (Free: 2) |
| Limite de banda | KB/s por thread |
| Retentativas | 3 tentativas, 1 s entre elas; retry automático em erro de rede transitório |
| Integridade | Checksum no upload ligado (SHA‑256 padrão; CRC32, CRC32C, CRC64NVME, SHA‑1); no download opcional; modo Flexible/Strict |
| Conflito de nome | Perguntar, sobrescrever, pular ou renomear |
| ACL no upload | Herdar do bucket; preservar ACL existente ao sobrescrever |
| Outros | Pausar/retomar multipart; listar/retomar/cancelar multipart incompletos; fila persistida; impedir suspensão do Windows durante tarefas; checar espaço em disco antes de baixar; compressão e criptografia AES‑256 no cliente antes do upload |

**Regras automáticas de upload:** cabeçalhos HTTP padrão, tags padrão, Content‑Type forçado, classe de armazenamento e
criptografia aplicadas automaticamente por regra (ex.: por extensão).

## 5. Inventário de funcionalidades

### 5.1 Buckets
Criar/excluir, filtro, modo flat, paginação, Requester Pays, Transfer Acceleration, classe padrão por bucket,
**Bucket Policy** (editor JSON), **CORS**, **Logging**, **Static Website Hosting**, **Cross‑Region Replication**,
**Public Access Block**, **Object Ownership**, **criptografia padrão**, **Intelligent‑Tiering**, **Cost Allocation Tags**,
**Lifecycle** (expiração e transição), **Object Lock / Legal Hold / Retention**, **Security Scan** (detecta buckets
desprotegidos e corrige em um clique), copiar/baixar bucket inteiro (Pro).

### 5.2 Objetos
Upload, download, copiar, mover, renomear (copy + delete), excluir em lote (`DeleteObjects`), pastas virtuais,
copiar entre buckets e **entre contas**, filtros de inclusão/exclusão em upload/download, abrir/editar direto do S3
(baixa para temp, monitora alteração e reenvia), exportar listagem para CSV/XML, copiar chave/URL/caminho.

### 5.3 Permissões e compartilhamento
- Editor de ACL (individual e em lote), "tornar público".
- **Bucket Sharing Wizard:** escolhe bucket ou pasta → nome do usuário IAM → permissões (upload/download/delete) →
  cria o bucket (se preciso), o usuário IAM, uma *inline policy* restrita ao bucket/prefixo e uma access key, que é
  exibida uma única vez. Requer `iam:CreateUser`, `iam:PutUserPolicy`, `iam:CreateAccessKey`, `s3:ListBucket`.
- Access Manager (IAM): gestão de usuários e chaves.
- **Web URL Generator:** URLs pré‑assinadas com expiração, em lote.

### 5.4 Metadados
Editor de HTTP headers e `x-amz-meta-*` (em lote), headers padrão no upload, override de MIME, tags de objeto e tags padrão.

### 5.5 Classes de armazenamento e Glacier
Trocar classe por arquivo, pasta ou bucket inteiro; aplicar automaticamente no upload. STANDARD, STANDARD_IA,
ONEZONE_IA, INTELLIGENT_TIERING, GLACIER_IR, GLACIER, DEEP_ARCHIVE, REDUCED_REDUNDANCY.
**Restore do Glacier:** dias + tier (Expedited 1–5 min, Standard 3–5 h, Bulk 5–12 h; Deep Archive Standard ≤12 h,
Bulk ≤48 h); status exibido em Properties ("Restore in progress" / "Restored until…").

### 5.6 Versionamento
1. Buckets → Edit Versioning Settings (Ctrl+Shift+V): habilitar/suspender; MFA Delete opcional.
2. Aba Versions: lista versões; "Group by key" alterna visão agrupada/flat.
3. Restore = copia a versão escolhida como nova versão atual.
4. Filtro "Show only deleted files" mostra itens com delete marker (em cinza); restaurar em lote via
   "Select most recent versions" → Restore.
5. Download de versões, exclusão permanente (irreversível, com confirmação).

### 5.7 Criptografia e integridade
SSE‑S3, SSE‑KMS, SSE‑C, criptografia padrão do bucket, compressão + AES‑256 no cliente, checksums (seção 4).

### 5.8 Folder Sync Tool
- Sincronização **unidirecional** (espelho) entre pasta local ↔ pasta S3 (ou S3 ↔ S3).
- Comparação por tamanho + data, ou por hash.
- Fluxo: escolher origem (1) e destino (2) → **Analyze** → resultado filtrável em New / Changed / Deleted / All /
  Excluded → ajustes por clique direito (excluir do sync, regra customizada) → **Synchronize** envia tudo à fila Tasks.
- Opções: só novos, só alterados, ambos; propagar exclusões; pular pastas vazias; cache de metadados.
- Regras de exclusão com condições (nome, caminho relativo com `*`/`**`, tamanho, data, tipo, conteúdo duplicado).
- Jobs salvos como abas; executáveis via linha de comando.

### 5.9 CloudFront
CloudFront Manager: criar/editar/excluir distribuições; invalidação de arquivos/pastas/bucket.

### 5.10 Linha de comando (s3cmd do produto)
list, download (com filtros e dry‑run), sync (com resumo), run‑sync‑job, seleção de conta.

### 5.11 Diversos
Event Log com arquivo, diagnóstico para suporte, update automático, proxy global/por conta, ignorar validação TLS,
temas, bandeja do sistema.

## 6. Free × Pro (o que o mercado considera "premium")

| Somente Pro | Limitação do Free |
|---|---|
| Copiar/mover/baixar bucket inteiro | 2 tarefas simultâneas por fila |
| Classe de armazenamento / SSE em bucket inteiro | Até 2 contas S3‑compatíveis |
| Restaurar versões e operações em lote de versões | Até 5 regras automáticas por tipo |
| Invalidação CloudFront em lote | Compressão apenas no nível padrão |
| Uso comercial | Uso pessoal somente |

## 7. Pontos fortes e fracos (oportunidades para o nosso app)

**Fortes — devemos igualar:**
- Layout de três áreas (buckets | conteúdo | abas de detalhe) extremamente produtivo.
- Fila de tarefas robusta (paralelismo, multipart, retry, persistência, pausa).
- Cobertura ampla de configurações de bucket via GUI.
- Suporte a todos os mecanismos de credencial da AWS e a S3‑compatíveis.

**Fracos — onde podemos ser melhores:**
- **Só Windows** → nosso app pode ser multiplataforma.
- **Só S3** → nosso diferencial é **multi‑cloud** (S3 + Azure Blob, depois outros) com a mesma experiência.
- Painel direito é lista plana por pasta; não há **árvore de diretórios** expansível → nosso layout pede árvore.
- Sem busca recursiva/global por nome dentro do bucket (apenas filtro da listagem carregada).
- Sync apenas unidirecional.
- UI datada, dezenas de diálogos modais; edição de configuração de bucket muito fragmentada.
- Cópia entre contas/provedores feita via download+upload pelo cliente — podemos otimizar (server‑side copy quando possível).

## Fontes
- https://s3browser.com/ (release notes 13.6.x)
- https://s3browser.com/s3-browser-free-vs-pro.aspx
- https://s3browser.com/buypro.aspx
- https://s3browser.com/amazon-s3-accounts.aspx
- https://s3browser.com/options.aspx
- https://s3browser.com/s3browser-first-run.aspx
- https://s3browser.com/amazon-s3-folder-sync.aspx
- https://s3browser.com/amazon-s3-versioning.aspx
- https://s3browser.com/features-preview-amazon-s3-files.aspx
- https://s3browser.com/iam-bucket-sharing-wizard.aspx
- https://www.nakivo.com/blog/overview-of-amazon-s3-browser-windows/ (descreve a v8.9.5 — menus podem ter mudado)
