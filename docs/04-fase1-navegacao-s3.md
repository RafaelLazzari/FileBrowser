# Fase 1 — MVP de navegação S3: resultado e decisões

Concluída em 11/12/2026. Objetivo: cadastrar contas reais, navegar buckets grandes sem travar e fazer as operações
básicas sobre objetos.

![Janela principal](img/fase1-janela-principal.png)

## O que foi entregue

| Área | Entrega |
|---|---|
| Contas | Cadastro, edição e remoção de contas. Quatro tipos: Amazon S3 por chave de acesso, por perfil do AWS CLI (`~/.aws`), por credenciais do ambiente (variáveis, SSO, IAM role) e S3 compatível (endpoint + path‑style). Botão **Testar conexão** no próprio diálogo. |
| Credenciais restritas | Se o usuário IAM não tem `s3:ListAllMyBuckets`, a conta aceita uma lista de **buckets informados** (campo "Buckets" no diálogo, botão **Adicionar bucket** no painel ou **Adicionar bucket existente…** no menu da conta), como os "buckets externos" do S3 Browser. Esses buckets também servem para acessar buckets de outra conta AWS e aparecem junto com os listados. **Remover da lista** tira o bucket só da conta no app, sem excluí-lo. O teste de conexão aprova a credencial mesmo sem essa permissão: mostra um aviso em laranja, não um erro, e verifica cada bucket informado. Chave inválida (`InvalidAccessKeyId`, `SignatureDoesNotMatch`, token expirado) continua sendo erro, com uma mensagem clara. |
| Persistência | Banco SQLite em `%LOCALAPPDATA%\FileBrowser\filebrowser.db` (no Linux/macOS, a pasta de dados local do usuário). A versão do esquema fica em `PRAGMA user_version`. |
| Segredos | A Secret Access Key é cifrada com **DPAPI** (escopo do usuário do Windows, com entropia própria). Em plataformas sem cofre implementado o app **recusa** salvar o segredo em vez de gravá‑lo em texto puro. Na edição, um segredo deixado em branco mantém o salvo. |
| Painel esquerdo | Várias contas e filtro de buckets. O app **não cria nem exclui buckets**: **Adicionar bucket** acrescenta à conta um bucket que já existe, e **Remover da lista** o tira da conta sem alterá-lo na nuvem. Um bucket só entra na lista se existir e abrir com a credencial; se não, uma mensagem diz o motivo (não existe ou sem permissão). |
| Árvore | Carga sob demanda por pasta; **"Carregar mais…"** a cada 5.000 itens por pasta. A carga lê uma página à frente para só mostrar o botão quando realmente há mais itens. Também: breadcrumb, modo flat, filtro por nome no nível atual e ordenação por Nome/Tamanho/Modificado/Classe (pastas sempre primeiro; o segundo clique inverte). |
| Operações | Nova pasta, excluir em lote (pastas com todo o conteúdo), renomear arquivo (copy + delete), renomear pasta (copia cada objeto, inclusive subpastas vazias, depois exclui o prefixo antigo; pede confirmação acima de 1.000 objetos e mostra o progresso na barra de status), copiar chave e copiar URL. Menu de contexto e atalhos: F2, Delete, Ctrl+Shift+N, F5, Backspace, ←/→ e Enter. |
| Propriedades | Mostra na hora os dados da listagem. Depois, sem travar a navegação, chegam os do `HEAD` do objeto: ETag, Content‑Type, versão, cabeçalhos e metadados. Há um *debounce* de 150 ms para quem navega com o teclado. |
| Composição | `Microsoft.Extensions.DependencyInjection` em `App.ConfigureServices`. Os testes de UI usam essa mesma função. |

![Diálogo de conta](img/fase1-conta.png)

## Decisões

| # | Decisão | Motivo |
|---|---|---|
| F1‑1 | `IAccountStore` + `ISecretProtector` em vez de um `ISecretStore` genérico | O segredo vive na mesma linha da conta (BLOB cifrado), o que evita duas fontes de verdade. O protetor fica atrás de uma interface para trocar por Keychain/libsecret na fase multiplataforma. |
| F1‑2 | Plataforma sem cofre → `PlatformNotSupportedException` | Nunca gravar segredo em texto puro. Perfil do AWS CLI e credenciais do ambiente continuam funcionando em qualquer SO. |
| F1‑3 | Só `Microsoft.Extensions.DependencyInjection`, sem `Hosting` | O app desktop não precisa de host genérico. O plano previa `Hosting`, que fica para quando houver serviços em segundo plano (fila de transferências, Fase 2). |
| F1‑4 | `IStorageProviderFactory` por tipo + `StorageProviderRegistry` | O Azure entra como mais uma fábrica, sem tocar na UI. O teste de conexão é igual para todos os provedores (`ListContainers`). |
| F1‑5 | "Carregar mais…" com página lida à frente | O usuário nunca vê um botão que não carrega nada. O enumerador da listagem fica aberto no nó e é descartado ao navegar. |
| F1‑6 | Filtro e ordenação no ViewModel; o `Sorting` do DataGrid é interceptado | A ordenação nativa do DataGrid achataria a hierarquia. Com filtro ou ordenação fora do padrão, a lista visível é reconstruída de uma vez (um evento `Reset`). No caminho padrão as páginas continuam entrando de forma incremental. |
| F1‑7 | Renomear = copiar + excluir no cliente | O S3 não tem rename. Copiar no servidor (`CopyObject`) evita tráfego. Antes de copiar, o destino é verificado para não sobrescrever (arquivo: `Overwrite=false`; pasta: o prefixo novo precisa estar vazio). |
| F1‑8 | `IStorageProvider.GetItemUrl` e `ListOptions.IncludeFolderMarkers` | A URL sai do provedor (virtual‑host na AWS, path‑style em endpoint próprio). Os marcadores permitem mover pastas vazias. Os dois são cobertos pelos testes de contrato. |
| F1‑10 | HTTP 403 `AccessDenied` vira `StorageAccessDeniedException` (credencial válida, sem permissão); os demais 403 de credencial viram erro comum; buckets informados ficam em `AccountDefinition.PinnedContainers` | É genérico (serve para o Azure com SAS por container). Listagem negada com buckets informados não conta como erro. |
| F1‑11 | O app não cria nem exclui buckets | Decisão de produto: criar e excluir buckets é tarefa de administração (IaC ou console). No app o usuário só adiciona buckets existentes, verificados antes de entrar na lista (inclusive os do campo "Buckets", ao salvar a conta). `CreateContainerAsync` e `DeleteContainerAsync` continuam no contrato `IStorageProvider`, para testes e ferramentas futuras. |
| F1‑9 | Conta de demonstração só em Debug (ou com `FILEBROWSER_DEMO=1`) | O build Release abre limpo, mostrando só as contas do usuário. |

## Testes

| Projeto | Novidades |
|---|---|
| `Infrastructure.Tests` (novo) | Ida e volta no SQLite; segredo ausente do arquivo em texto puro; segredo nulo mantém o salvo e vazio remove; ordem de cadastro; reabertura do banco; DPAPI (só no Windows); recusa em plataforma sem cofre. |
| `Presentation.Tests` | Carregar mais (raiz e subpasta, recolher/expandir), filtro, ordenação, nova pasta (inclusive nome inválido), excluir em lote e cancelado, renomear arquivo, conflito e pasta com subpastas vazias, área de transferência. |
| `Testing` (contrato) | `IncludeFolderMarkers` e `GetItemUrl` com acentos e espaços. Os dois rodam no provedor em memória e no MinIO. |
| `App.Tests` | Janela montada pelo DI real (com banco temporário); screenshot do diálogo de conta. |

Inclui também `RestrictedCredentialTests` (listagem negada com e sem buckets informados, adicionar e remover bucket
existente, teste de conexão).

Resultado em 11/12/2026, Release: **85 testes — 73 aprovados, 0 falhas, 12 ignorados** (contrato S3 no MinIO,
porque o Docker não estava rodando nesta máquina; no CI Linux eles são obrigatórios).

## Pendências e riscos

- **Testes no MinIO** ainda não rodaram localmente. Antes de usar com dados reais, inicie o Docker e rode
  `dotnet test`, ou confira o resultado no CI.
- **Bucket com 100 mil objetos**: o critério da fase é atendido por construção (o máximo exibido de uma vez é 5.000
  por pasta, e a grade já foi medida com 50 mil linhas na Fase 0). Ainda falta validar contra um bucket real.
- **Renomear pastas grandes** é lento: são N cópias em sequência. A Fase 2 pode reaproveitar o motor de
  transferências para paralelizar e permitir cancelar.
- **Cofre de segredos fora do Windows** (Keychain/libsecret) fica para a fase multiplataforma. Até lá, use perfil do
  AWS CLI ou variáveis de ambiente no Linux/macOS.
- O aviso NU1507 (dois feeds NuGet nesta máquina) continua sem bloquear o build. Um `nuget.config` no repositório
  resolve, se for desejado.
