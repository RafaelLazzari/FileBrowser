<img src="docs/img/icone.svg" width="96" alt="Ícone do FileBrowser">

# FileBrowser

[![Última versão](https://img.shields.io/github/v/release/RafaelLazzari/FileBrowser?label=vers%C3%A3o)](https://github.com/RafaelLazzari/FileBrowser/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/RafaelLazzari/FileBrowser/total?label=downloads)](https://github.com/RafaelLazzari/FileBrowser/releases)
![Windows 10/11](https://img.shields.io/badge/Windows-10%20%7C%2011%20x64-0078D6)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)
[![Licença MIT](https://img.shields.io/badge/licen%C3%A7a-MIT-green)](LICENSE)

**Cliente desktop gratuito para Amazon S3, serviços compatíveis com S3 (MinIO, Wasabi, Ceph, Cloudflare R2…) e
Azure Blob Storage.** Navegue pelos seus buckets e containers como no Explorer do Windows, envie e baixe arquivos
com uma fila que sobrevive ao fechamento do app, copie entre contas e entre nuvens, edite metadados e tags, veja
versões, gere links de compartilhamento e muito mais.

*Free desktop client for Amazon S3, S3‑compatible storage and Azure Blob Storage (Windows). The interface is in
Portuguese, with English available for the main window.*

![Janela principal](docs/img/janela-principal.png)

## ⬇️ Download

| Arquivo | Para quem |
|---|---|
| **[FileBrowserApp-win-Setup.exe](https://github.com/RafaelLazzari/FileBrowser/releases/latest/download/FileBrowserApp-win-Setup.exe)** | **Recomendado.** Instalador: instala só para o seu usuário (não pede administrador), cria o atalho no menu Iniciar e se atualiza sozinho. |
| [FileBrowserApp-win-Portable.zip](https://github.com/RafaelLazzari/FileBrowser/releases/latest/download/FileBrowserApp-win-Portable.zip) | Versão portátil: descompacte numa pasta e execute `FileBrowser.exe`. Não instala nada. |
| [Todas as versões](https://github.com/RafaelLazzari/FileBrowser/releases) | Versões anteriores, notas de cada versão e os pacotes de atualização (`.nupkg`, `releases.win.json`), que o próprio app usa. |

**Requisitos:** Windows 10 ou 11 de 64 bits. Não é preciso instalar o .NET: ele já vem dentro do pacote.

> **Aviso do Windows SmartScreen.** O instalador ainda não tem assinatura digital de código, então na primeira
> execução o Windows pode mostrar "O Windows protegeu o computador". Clique em **Mais informações → Executar assim
> mesmo**. O instalador é gerado de forma pública pelo [workflow de release](.github/workflows/release.yml) deste
> repositório, a partir do código que está aqui.

### Instalar, atualizar e desinstalar
- **Instalar:** execute o `Setup.exe`. O app é instalado em `%LOCALAPPDATA%\FileBrowserApp` e abre ao terminar.
- **Atualizar:** em **Ajuda → Verificar atualizações** o app procura uma versão nova nas releases deste repositório,
  baixa só a diferença e reinicia já atualizado.
- **Desinstalar:** em **Configurações do Windows → Aplicativos → Aplicativos instalados → FileBrowser**.
  As suas contas e configurações ficam em `%LOCALAPPDATA%\FileBrowser` e **não** são apagadas ao desinstalar. Para
  removê-las também, apague essa pasta.

## Primeiros passos

1. Abra o app e clique em **+ Conta** (ou **Contas → Adicionar conta**, `Ctrl+Alt+N`).
2. Escolha o tipo de conta, preencha os dados e use **Testar conexão**.
3. Salve. Os buckets ou containers aparecem à esquerda; clique em um para ver as pastas e os arquivos à direita.
4. Selecione arquivos e use os botões **Enviar**, **Baixar**, **URL**, **Buscar**, o menu de contexto (botão direito)
   ou os [atalhos de teclado](#atalhos-de-teclado). As abas de baixo mostram os detalhes do item selecionado.

Para conhecer o app sem uma conta na nuvem, abra-o com a variável de ambiente `FILEBROWSER_DEMO=1`: aparece uma conta
de demonstração em memória, com buckets de exemplo (um deles com 50 mil arquivos).

```powershell
$env:FILEBROWSER_DEMO = '1'; & "$env:LOCALAPPDATA\FileBrowserApp\current\FileBrowser.exe"
```

### Tipos de conta

| Tipo | O que informar |
|---|---|
| **Amazon S3 — chave de acesso** | Access Key ID, Secret Access Key e região. |
| **Amazon S3 — perfil do AWS CLI** | O nome de um perfil de `~/.aws/credentials` ou `~/.aws/config`, inclusive perfis **SSO** (o login abre no navegador quando o token expira). |
| **Amazon S3 — credenciais do ambiente** | Nada: usa variáveis de ambiente, SSO ou o papel IAM da máquina, na ordem padrão da AWS. |
| **S3 compatível** | Endpoint (ex.: `https://s3.wasabisys.com`, `http://localhost:9000`), endereçamento por caminho (path‑style) e as chaves. |
| **Assumir papel (S3)** | Em qualquer conta S3: ARN do papel, External ID e, se exigido, o ARN do dispositivo **MFA**. O código MFA é pedido ao conectar e as credenciais temporárias são renovadas sozinhas. |
| **Azure — cadeia de conexão** | A cadeia de conexão da conta de armazenamento (inclui o emulador Azurite: `UseDevelopmentStorage=true`). |
| **Azure — nome da conta e chave** | Nome da conta de armazenamento e uma das chaves de acesso. |
| **Azure — token SAS** | Nome da conta (ou URL do serviço) e o token SAS, de conta ou de um único container. |
| **Azure — login Microsoft Entra ID** | Nome da conta. Usa o login já feito no Azure CLI, no Visual Studio ou no PowerShell, ou abre o navegador. Aceita tenant próprio. |

**Credencial sem permissão de listar buckets?** Comum em usuários IAM restritos (sem `s3:ListAllMyBuckets`) ou SAS de
um só container. Informe os nomes no campo **Buckets / containers** da conta, ou use **Adicionar bucket** no painel.
Cada um é verificado antes de entrar na lista. O mesmo campo serve para abrir buckets de outra conta AWS.

**Seus segredos ficam protegidos.** Chaves, SAS e cadeias de conexão são cifrados com a proteção de dados do Windows
(DPAPI): só o seu usuário do Windows, nesta máquina, consegue lê-los. Nada é gravado em texto puro, e nada é enviado
para lugar nenhum além do próprio serviço de nuvem.

## Funcionalidades

### Navegação
- Várias contas ao mesmo tempo, S3 e Azure lado a lado, com filtro de buckets.
- Árvore de pastas carregada sob demanda, com **"Carregar mais…"** a cada 5.000 itens: pastas com centenas de milhares
  de arquivos abrem sem travar.
- Caminho clicável (breadcrumb), modo **Flat** (todos os arquivos de todas as subpastas), filtro por nome e ordenação
  por nome, tamanho, data ou classe.
- Nova pasta, renomear arquivo ou pasta inteira, excluir em lote, copiar chave e copiar URL.

### Transferências
- Envio e download de arquivos e pastas inteiras, inclusive **arrastando do Windows** para a lista.
- Arquivos grandes vão em partes em paralelo (multipart no S3, blocos no Azure), com novas tentativas automáticas e
  limite de banda opcional.
- **Fila persistente:** feche o app no meio de um envio e, ao reabrir, ele continua de onde parou.
- Pausar, retomar, repetir e cancelar, por item ou todos. Aba **Tarefas** com progresso, velocidade e erros.
- Filtros de inclusão/exclusão (`*.tmp; **/node_modules/**`) e tratamento de conflitos: sobrescrever, sobrescrever se
  diferente, pular ou renomear. Antes de começar, o app mostra o total e os conflitos encontrados.
- **Copiar, recortar e colar** (`Ctrl+C`, `Ctrl+X`, `Ctrl+V`) entre pastas, buckets, contas e **entre S3 e Azure**.
  Dentro da mesma conta a cópia é feita no servidor, sem passar pelo seu computador.
- Lista e limpeza de **uploads incompletos**, que no S3 continuam sendo cobrados até serem abortados.

### Arquivos
- **Metadados:** Content-Type, Cache-Control, Content-Disposition, Content-Encoding e metadados personalizados.
- **Tags** (até 10 por arquivo).
- **Preview:** imagens, texto, CSV/TSV em forma de tabela e visualização hexadecimal.
- **Versões:** histórico do arquivo, com restaurar, baixar ou apagar uma versão.
- **Links de compartilhamento** (`Ctrl+L`): URLs pré-assinadas (S3) ou SAS (Azure), para download ou envio, com
  validade escolhida. Para vários arquivos ou pastas inteiras, com exportação em CSV.
- **Classe de armazenamento / camada** (Standard, IA, Glacier…; Hot, Cool, Cold, Archive) e **criptografia** (SSE-S3,
  SSE-KMS), em lote.
- **Restaurar do Glacier / reidratar do Archive**, com dias e velocidade.
- **Regras de upload** (em Opções): por padrão de nome, defina Content-Type, Cache-Control, classe, criptografia e
  metadados dos arquivos enviados.

![Preview de CSV](docs/img/detail-preview-csv.png)

### Ferramentas
- **Busca recursiva** (`Ctrl+F`) por nome (texto ou curinga), tamanho, data e classe, com **Ir para o item**.
- **Sincronizar pasta** entre o seu computador e o bucket, nos dois sentidos, com espelhamento opcional. Sempre mostra
  o plano antes de mudar qualquer coisa.
- **Exportar lista para CSV** (abre direto no Excel).
- **Configuração do bucket** (somente leitura): versionamento, criptografia, acesso público, política, CORS, ciclo de
  vida, tags e log. Seções sem permissão são indicadas e não impedem a leitura das demais.
- Tema **claro, escuro** ou o do sistema; idioma **português** ou **inglês**.

![Tema escuro em inglês](docs/img/main-dark-english.png)

### O que o app deliberadamente não faz
Ele **não cria nem exclui buckets/containers** e **não altera permissões, políticas ou configurações** de bucket ou de
conta. Essas são tarefas de administração, melhor feitas no console da nuvem ou em infraestrutura como código. Assim,
dá para entregar o FileBrowser a quem só precisa trabalhar com os arquivos, sem risco de apagar um bucket inteiro.

## Atalhos de teclado

| Atalho | Ação | | Atalho | Ação |
|---|---|---|---|---|
| `Ctrl+Alt+N` | Adicionar conta | | `Ctrl+C` / `Ctrl+X` / `Ctrl+V` | Copiar / recortar / colar |
| `F5` | Atualizar | | `Ctrl+F` | Buscar |
| `Ctrl+Shift+N` | Nova pasta | | `Ctrl+L` | Links de compartilhamento |
| `F2` | Renomear | | `Enter` / `Backspace` | Abrir pasta / voltar |
| `Delete` | Excluir | | `←` / `→` | Recolher / expandir pasta |
| `Ctrl+U` | Enviar arquivos | | `F1` | Lista de atalhos |
| `Ctrl+D` | Baixar | | | |

## Limitações conhecidas
- **Só há pacote para Windows.** O código usa Avalonia e compila para Linux e macOS, mas o cofre de segredos existe
  apenas no Windows. Nos outros sistemas o app se recusa a salvar chaves em vez de gravá-las sem proteção (perfis do
  AWS CLI, credenciais do ambiente e Entra ID funcionam).
- A tradução para inglês cobre a janela principal; os diálogos ainda estão em português. A troca de idioma vale na
  próxima abertura.
- O suporte ao Azure foi testado contra o emulador Azurite. Versões e a camada Archive dependem do serviço real.
- No Azure, um envio retomado depois de reabrir o app recupera o tipo do arquivo pela extensão, mas não reaplica
  Cache-Control nem metadados das regras de upload.

Encontrou um problema ou tem uma sugestão? Abra uma [issue](https://github.com/RafaelLazzari/FileBrowser/issues).

## Para desenvolvedores

### Compilar e executar

Requisitos: [.NET SDK 10](https://dotnet.microsoft.com/download). Docker é opcional (testes de integração).

```powershell
git clone https://github.com/RafaelLazzari/FileBrowser.git
cd FileBrowser
dotnet build
dotnet run --project src/FileBrowser.App
```

Em Debug o app já abre com a conta de demonstração.

### Testes

```powershell
dotnet test
```

Os testes de integração rodam contra emuladores reais: **Azurite** para o Azure e **MinIO** para o S3, iniciados pelo
Testcontainers quando há Docker; sem Docker, eles são pulados. A imagem oficial do MinIO saiu do Docker Hub, então os
testes de S3 estão sendo pulados até a troca por outro emulador. O Azure também pode ser testado com um Azurite local
(é o que o CI faz, com `build/start-azurite.ps1`):

```powershell
npx azurite-blob --inMemoryPersistence --skipApiVersionCheck
```

```powershell
$env:FILEBROWSER_AZURITE_CONNECTION = 'UseDevelopmentStorage=true'; dotnet test
```

A suíte também inclui testes de interface (Avalonia headless, com screenshots) e testes de carga (200 mil arquivos,
20 mil transferências na fila).

### Gerar o instalador e publicar uma versão

```powershell
./build/package.ps1 -Version 0.3.0 -UpdateUrl https://github.com/RafaelLazzari/FileBrowser
```

O script publica o app self-contained e gera, com o [Velopack](https://velopack.io), o instalador, o pacote portátil
e os pacotes de atualização em `artifacts/installer`.

Para publicar uma versão, basta criar e enviar uma tag. O workflow [release.yml](.github/workflows/release.yml) roda
os testes, gera os pacotes (com delta em relação à versão anterior) e cria a release com os downloads:

```powershell
git tag v0.3.0; git push origin v0.3.0
```

### Arquitetura

```
src/
  FileBrowser.Core               contratos (IStorageProvider), modelos e o motor de transferências — sem SDK nem UI
  FileBrowser.Providers.S3       Amazon S3 e compatíveis (AWSSDK.S3 v4, STS/AssumeRole, SSO)
  FileBrowser.Providers.Azure    Azure Blob Storage (Azure.Storage.Blobs, Azure.Identity)
  FileBrowser.Providers.InMemory provedor em memória e dados de demonstração
  FileBrowser.Infrastructure     contas, fila e configurações em SQLite; segredos cifrados com DPAPI
  FileBrowser.Presentation       ViewModels (CommunityToolkit.Mvvm), sem dependência de Avalonia
  FileBrowser.App                aplicativo Avalonia 12, composição com injeção de dependência
tests/
  FileBrowser.Testing            testes de contrato que todo provedor precisa passar
  FileBrowser.*.Tests            testes de cada projeto, de integração e de interface
build/package.ps1                empacotamento com Velopack
build/gerar-icone.cs             gera o ícone (SVG e .ico): dotnet run build/gerar-icone.cs -- <pasta>
```

Cada nuvem é um `IStorageProvider`. A interface e o motor de transferências só conhecem esse contrato: é por isso que
copiar entre S3 e Azure não exige código específico, e que um novo provedor entra sem mexer na interface. Os dados
locais (contas, fila de transferências e configurações) ficam num banco **SQLite** em
`%LOCALAPPDATA%\FileBrowser\filebrowser.db`.

### Documentação do projeto
- [Estudo funcional de referência](docs/01-estudo-s3browser.md) e [plano de desenvolvimento](docs/02-plano-desenvolvimento.md)
- [Fase 0: decisões de arquitetura](docs/03-fase0-decisoes.md)
- [Fase 1: navegação S3](docs/04-fase1-navegacao-s3.md)
- [Fase 2: transferências](docs/05-fase2-transferencias.md)
- [Fases 3 e 4: objetos, credenciais avançadas, versões, busca e sincronização](docs/06-fase3-fase4-objetos.md)
- [Fase 5: instalador, atualização, temas, idioma, acessibilidade e carga](docs/07-fase5-qualidade-distribuicao.md)
- [Fase 6: Azure Blob Storage](docs/08-fase6-azure-blob.md)

### Tecnologias
.NET 10 · Avalonia 12 · CommunityToolkit.Mvvm · AWS SDK for .NET v4 · Azure SDK for .NET · SQLite · Velopack ·
xUnit v3 · Testcontainers

## Licença

Distribuído sob a [licença MIT](LICENSE): você pode usar, copiar, modificar e redistribuir o FileBrowser, inclusive
em projetos comerciais, desde que mantenha o aviso de copyright. O software é fornecido "como está", sem garantias.
