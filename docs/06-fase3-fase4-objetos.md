# Fases 3 e 4 — Objetos, credenciais avançadas, versões, busca e sincronização

Concluídas em 11/12/2026.

## Fase 3 — Recursos de objeto

| Área | Entrega |
|---|---|
| Aba Metadados | Edita Content-Type, Cache-Control, Content-Disposition, Content-Encoding e metadados de usuário (limite de 2 KB, chaves ASCII). No S3, salvar copia o objeto sobre ele mesmo e mantém a classe e a criptografia. No Azure, a alteração é feita no lugar. |
| Aba Tags | Até 10 tags (chave até 128 caracteres, valor até 256). Gravar uma lista vazia remove as tags. |
| Aba Permissões | **Somente leitura.** No S3 mostra a ACL com nomes legíveis (Proprietário, Todos, Usuários autenticados) e avisa quando o bucket usa *Object Ownership* sem ACL. No Azure mostra o acesso público do container e as políticas de SAS armazenadas. |
| Aba Preview | Imagens até 20 MB. Texto até 512 KB (UTF-8, UTF-16 ou Latin-1). CSV/TSV como tabela de até 1.000 linhas, com separador detectado. Hexadecimal dos primeiros 16 KB. O modo pode ser trocado. Objetos arquivados (Glacier ou Archive) mostram um aviso em vez do conteúdo. |
| URLs de compartilhamento | Ctrl+L: URLs pré-assinadas (S3, até 7 dias) ou SAS (Azure) para um ou vários arquivos, inclusive pastas inteiras. Podem ser para download ou para envio (PUT). Botões para copiar uma ou todas e para exportar em CSV. |
| Classe de armazenamento e criptografia | Mudança em lote (S3: cópia no lugar, recusada acima de 5 GB; Azure: troca de camada). Criptografia SSE-S3 ou SSE-KMS com chave escolhida. |
| Credenciais avançadas (S3) | **AssumeRole** (ARN do papel, External ID), **MFA** (o código é pedido ao conectar e a cada renovação, sem travar a interface) e **perfis SSO** do `~/.aws/config` (o login abre no navegador quando o token expira). As credenciais temporárias são renovadas antes de expirar. |
| Regras de upload | Em Opções → Regras de upload: um padrão (glob) define Content-Type, Cache-Control, classe, criptografia e metadados dos arquivos enviados. Todas as regras que casam são aplicadas em ordem, e a de baixo prevalece. |

![Aba Metadados](img/detail-metadata.png)
![Preview de CSV](img/detail-preview-csv.png)
![URLs de compartilhamento](img/dialog-share-urls.png)

## Fase 4 — Versões, Glacier, configuração, sincronização e busca

| Área | Entrega |
|---|---|
| Aba Versões | Histórico do objeto (inclusive *delete markers* no S3), com três ações: restaurar uma versão (copia-a como atual), baixar uma versão e apagar uma versão (permanente, pede confirmação). Depois de restaurar, a seleção é mantida. |
| Restaurar do Glacier | Pedido em lote para GLACIER e DEEP_ARCHIVE, com dias (1–365) e velocidade (Standard, Expedited, Bulk). No Azure, reidrata da camada Archive para Hot. O andamento aparece nas Propriedades. |
| Configuração do bucket | **Somente leitura**: região, versionamento, criptografia padrão, bloqueio de acesso público, Object Ownership, política (JSON formatado), CORS, ciclo de vida, tags e log de acesso. Seções sem permissão aparecem como "Sem permissão (ação)" e não impedem a leitura das demais. |
| Sincronizar pasta | Ferramentas → Sincronizar pasta, pasta local ↔ bucket nos dois sentidos. Compara por tamanho e data, com tolerância de 2 s, ou só por tamanho. Aceita filtros e espelhamento (apagar no destino o que não existe na origem, com confirmação). O botão **Analisar** mostra o plano antes de qualquer mudança. As cópias entram na fila de Tarefas. |
| Busca recursiva | Ctrl+F: busca por nome (texto ou glob), tamanho, data e classe na pasta atual e subpastas. Para em 10.000 resultados. **Ir para o item** abre a pasta e seleciona o arquivo. Os resultados podem ser exportados em CSV. |
| Exportar lista | Arquivos → Exportar lista para CSV (chave, tipo, tamanho, data UTC, classe, ETag), em UTF-8 com BOM para abrir direto no Excel. |

![Versões](img/detail-versions.png)
![Busca](img/dialog-search.png)
![Configuração do bucket](img/dialog-bucket-config.png)
![Sincronizar pasta](img/dialog-folder-sync.png)

## Decisões

| # | Decisão | Motivo |
|---|---|---|
| F3‑1 | Permissões, política e configuração do bucket são somente leitura | Mesma linha da decisão F1‑11: administração de bucket fica no console ou em IaC. `SetVersioningEnabledAsync` lança `NotSupportedException`. |
| F3‑2 | As abas de detalhe só carregam quando ficam visíveis (`DetailPaneViewModel.SetActive`) | Navegar com o teclado não dispara uma requisição por aba para cada item. |
| F3‑3 | O MFA é pedido por um callback assíncrono passado à fábrica S3 | O SDK pode renovar as credenciais em qualquer thread: o diálogo é aberto na thread de UI sem bloquear a renovação. |
| F4‑1 | A sincronização analisa primeiro e só executa depois de confirmar | Espelhar apaga dados: o usuário sempre vê o plano antes. |
| F4‑2 | Operações em lote expandem pastas com teto de 10.000 arquivos | Evita disparar, sem querer, milhões de cópias no servidor. |
