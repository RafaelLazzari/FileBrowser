# Fase 6 — Azure Blob Storage

Concluída em 11/12/2026. Novo projeto `FileBrowser.Providers.Azure` (Azure.Storage.Blobs 12.30.2 e
Azure.Identity 1.21.0), registrado como mais uma fábrica: a interface só ganhou os campos do Azure no editor de conta.

![Conta Azure](img/account-azure.png)

## O que foi entregue

| Área | Entrega |
|---|---|
| Tipos de conta | **Cadeia de conexão** (inclui Azurite: `UseDevelopmentStorage=true`), **nome da conta + chave**, **token SAS** (de conta ou de um só container; neste caso, informe o container em "Buckets") e **login Microsoft Entra ID** (reaproveita o login do Azure CLI, Visual Studio ou PowerShell, ou abre o navegador; aceita tenant e URL de serviço próprios). A chave, a cadeia de conexão e o SAS são cifrados com DPAPI, como os segredos do S3. |
| Contrato completo | Listagem hierárquica e recursiva, pastas, propriedades, metadados (alterados no lugar), cópia no servidor, exclusão em lote paralela, upload simples e em blocos (até 50.000 blocos) com retomada, leitura por intervalo, URL do item e uploads incompletos. |
| Recursos | Tags de índice (até 10). Camadas Hot, Cool, Cold e Archive, e reidratação de Archive (Expedited = prioridade alta). Versões (listar, restaurar, baixar, apagar). Permissões (acesso público e políticas de SAS do container) e configuração (conta, container, criptografia, CORS, exclusão reversível, site estático, log), tudo somente leitura. |
| URLs | SAS assinada localmente com chave. Com Entra ID, SAS de delegação de usuário (máximo de 7 dias). |
| S3 ↔ Azure | Copiar e colar entre uma conta S3 e uma Azure funciona pelo motor de transferências (leitura em streaming e upload em blocos), nos dois sentidos, inclusive mover. |
| Testes | `FileBrowser.Providers.Azure.Tests`: os mesmos testes de contrato do S3, mais testes específicos do Azure e de cópia entre provedores, contra o **Azurite**. O Azurite vem por Testcontainers (com Docker) ou de uma instância já em execução indicada por `FILEBROWSER_AZURITE_CONNECTION`. Os testes unitários (ids de bloco, montagem do cliente, SAS local, tradução de erros) rodam sem rede. |

## Diferenças em relação ao S3 (e como foram tratadas)

| Azure | Tratamento |
|---|---|
| Nome de blob não pode terminar em "/" | A pasta vazia segue a convenção do Data Lake Gen2: blob vazio `pasta` com metadado `hdi_isfolder=true`. Assim as pastas criadas aqui e as de contas com namespace hierárquico aparecem igual. Excluir a pasta `x/` só apaga o blob `x` se ele for mesmo um marcador, nunca um arquivo homônimo. |
| Excluir container com blobs não dá erro | O provedor verifica antes e devolve conflito, igual ao S3 (o app, de qualquer forma, não exclui containers). |
| Não existe "abortar upload" | Blocos não confirmados somem ao confirmar uma lista de blocos, ou em 7 dias. Se o blob ainda não existe, o provedor confirma uma lista vazia e apaga o blob. Se existe e foi montado por blocos, confirma de novo os mesmos blocos, sem mudar o conteúdo. Se foi gravado de uma vez, ele **não é tocado** e os blocos expiram sozinhos: o arquivo nunca corre risco. |
| Cabeçalhos de um upload em blocos só são gravados no commit | Na retomada após reabrir o app, o Content-Type é deduzido da extensão. Cache-Control e metadados das regras de upload não são reaplicados nesse caso. |
| Uploads incompletos | São listados os blobs que ainda não existem e só têm blocos pendentes. Uma regravação, ainda não concluída, de um arquivo que já existe não aparece na lista (expira em 7 dias). |
| Versionamento é uma configuração da conta (plano de gerenciamento) | A aba Versões lista o que houver, mas o status "ativado/desativado" não é lido. |
| Falha de rede vem como `AggregateException` depois das novas tentativas | É traduzida para "Falha de rede após N tentativas". As novas tentativas foram reduzidas a 3, de 0,5 s a 5 s. |

## Validação
- 36 testes do Azure aprovados contra o Azurite 3.35 (o contrato completo, mais recursos e cópia entre provedores).
- Os testes encontraram e corrigiram três defeitos antes da entrega: o marcador de pasta, o aborto que apagaria um
  arquivo existente e a falha de rede não traduzida.
- **Não testado contra uma conta Azure real** (só Azurite). Entra ID, SAS de delegação de usuário e reidratação de
  Archive dependem do serviço real; o Azurite não implementa versões nem a camada Archive.
