# Fase 2 — Transferências: resultado e decisões

Concluída em 11/12/2026. Objetivo: enviar, baixar, copiar e mover arquivos com uma fila confiável, que sobrevive ao
fechamento do app.

![Aba Tarefas](img/transfers-tab.png)

## O que foi entregue

| Área | Entrega |
|---|---|
| Motor | `TransferEngine` (Core): fila com N jobs simultâneos e N partes por job. Upload em partes (multipart no S3, blocos no Azure) e download por intervalos. Novas tentativas com espera exponencial e limite de banda (`TransferOptions`). Pausar, retomar, repetir e cancelar, por job ou para todos. |
| Persistência | Fila gravada no SQLite (`SqliteTransferStore`). Ao reabrir, as transferências pendentes voltam e continuam das partes já concluídas. Antes de retomar, o motor confere a data do arquivo local e o ETag remoto. Se a origem mudou, o job recomeça do zero. |
| Planejamento | `TransferPlanner` expande pastas e aplica filtros de inclusão e exclusão (globs como `*.tmp; **/node_modules/**`). Ele também detecta conflitos no destino, com quatro políticas: sobrescrever, sobrescrever se diferente, pular e renomear. O diálogo de confirmação mostra o total e os conflitos antes de enfileirar. |
| Entradas | Enviar arquivos (Ctrl+U), enviar pasta, baixar (Ctrl+D). Arrastar e soltar do Windows na lista, ou sobre uma pasta da lista. Copiar, recortar e colar (Ctrl+C/X/V) entre pastas, buckets e **contas diferentes**: na mesma conta a cópia é feita no servidor, entre contas passa pelo app em streaming. |
| Aba Tarefas | Grade com progresso, velocidade suavizada, situação e erro. O cabeçalho mostra "Tarefas (n)", ou o número de falhas. O resumo aparece na barra de status enquanto há atividade. Quando um job termina, a árvore é atualizada (com *debounce*). |
| Uploads incompletos | Ferramentas → Uploads incompletos: lista as sessões multipart abandonadas no bucket e permite abortá-las (no S3, elas são cobradas até serem abortadas). |
| Opções | Ferramentas → Opções: tamanho da parte (5 MiB–5 GiB), concorrência, limite de banda, novas tentativas, política de conflito padrão e **regras de upload** (Fase 3). As opções ficam salvas. |

![Confirmação de transferência](img/transfer-request.png) ![Opções](img/options.png)

## Decisões

| # | Decisão | Motivo |
|---|---|---|
| F2‑1 | O motor fica no Core e conhece os provedores só por `IStorageProvider` | Funciona igual para S3, Azure e memória. A cópia entre provedores diferentes não exige código específico (ver Fase 6). |
| F2‑2 | Progresso publicado em janelas de 200 ms e aplicado em lote na thread de UI (`IUiDispatcher`) | Com milhares de jobs a interface não engasga. |
| F2‑3 | Cancelar aborta a sessão multipart e apaga o download parcial | Não deixa lixo cobrado no bucket nem arquivos pela metade no disco. |
| F2‑4 | "Recortar + colar" move só depois de a cópia concluir, e cada recorte é colado uma vez | Uma falha no meio nunca perde a origem. |

## Limitações conhecidas
- A velocidade exibida não cai para zero imediatamente quando um job trava (só na próxima amostra).
- No Azure, a retomada de um upload usa o tipo deduzido da extensão: o Azure não guarda os cabeçalhos de um upload
  ainda não confirmado (ver Fase 6).
