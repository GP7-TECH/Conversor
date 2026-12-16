# Conversor GP7: plano de evolução

Data: 14/12/2026. Situação: análise concluída; nenhum código foi alterado.

## 1. O que existe hoje

| Parte | Onde | Tecnologia | O que faz |
|---|---|---|---|
| App desktop | `conversor/desktop/ConversorDesktop` | .NET 11 MAUI (C#), só Windows | Monitora pastas (`FileSystemWatcher`, 2 s de espera para o arquivo estabilizar), envia o arquivo **bruto em Base64** para `POST /ingest`, guarda a lista de arquivos já enviados (`Preferences`), tem as abas Tabelas geradas, Logs (arquivo local) e Configuração, além de um ícone na bandeja e do download da pasta modelo |
| Instalador | `conversor/desktop/instalador` | `dotnet publish` self-contained e IExpress | Gera `ConversorGP7-Setup-<versão>.exe`, instala em `%LOCALAPPDATA%` sem pedir administrador, cria atalhos e inicia com o Windows (`--segundo-plano`). Versão atual: 1.3 |
| Serviço do conversor | `conversor/control.py` | FastAPI (separado da API Central) | `/ingest`, `/verificar`, `/tabelas`, `/modelo-pastas`, `/status`, `/anomalias`, `/rescan`, painel `/painel` de chaves |
| Motor de conversão | `conversor/conversor_db.py` e `conversor/livefolder/` | Polars, pandas e SQLAlchemy | Detecta encoding e delimitador, limpa cabeçalhos, infere tipos (pt-BR), trava o tipo por tabela (`tb_metadados_colunas`), grava em `t_<pasta>` (append + delete pelo arquivo de origem), registra `tb_controle_arquivos` e `tb_log_anomalias` |
| API Central | `api/` | FastAPI async e PostgreSQL | JWT de 30 min, refresh de 30 dias com sessão no banco e `token_version`, vínculos usuário-empresa, cargos (`app.cargos`) com módulos (`app.modulos` e `app.cargo_modulos`), `require_module`, aprovação de pendentes, auditoria por requisição (`app.auditoria`) |

Banco: o conversor grava no **mesmo banco `gp7`** da API Central (tabelas `t_*` no schema `public`). Isso facilita levar a gravação para dentro da API Central.

### Pontos que já funcionam e serão preservados
- Todo o pipeline `livefolder/` (inferência de tipos, travamento de schema, anomalias), com testes em `conversor/tests`.
- Nomeação da tabela pela pasta (`t_<pasta>`) e a coluna `arquivo_origem` com delete-by-origem, que já evita duplicar linhas ao reenviar.
- Pasta modelo (`modelo_pastas.py`), ícone na bandeja, início com o Windows, instalador sem administrador.
- Identidade visual (paleta do site GP7, fontes Sora) do app MAUI.

### Lacunas frente ao pedido
| Requisito | Hoje |
|---|---|
| Login por usuário | Chave fixa por máquina (`tb_conversor_chaves`), sem identificar a pessoa |
| Permissões no servidor | Só "chave válida ou não" |
| Solicitação de acesso e aprovação pelo DEV | Não existe |
| Conversão para JSON no cliente | O cliente manda o arquivo bruto; quem converte é o servidor |
| Id único de operação, idempotência, confirmação explícita | Lock global (409 se outra gravação estiver em andamento) e o retorno `ok: true` |
| Fila local resiliente a reinício e reenvio automático | Não existe: falhou, fica só no log |
| Abas Início e Logs com filtros, exportação e auditoria | Log local em texto, sem filtros |
| Tabelas: editar, excluir, pausar | Somente leitura |
| Histórico mensal | Não existe |
| Atualização automática | Não existe (reinstalar manualmente) |

## 2. Decisões de arquitetura (confirmadas em 14/12/2026)

**D1. App desktop: manter .NET MAUI.** O pedido fala em PySide6 "caso compatível com a estrutura existente", e a estrutura existente é MAUI, com instalador self-contained já funcionando. Reescrever em PySide6 jogaria fora o app e o instalador e exigiria empacotar Python (PyInstaller), sem ganho funcional. Watchdog e pandas ficam no servidor, onde já estão.

**D2. Gravação dentro da API Central.** Novos endpoints em `api/` (FastAPI) com JWT e o módulo `conversor`, reusando `conversor/livefolder` como biblioteca. O `control.py` e as chaves fixas ficam ativos durante a transição e são desligados quando todos os PCs estiverem na versão nova.

**D3. JSON no cliente, tipagem no servidor.** O app lê XLSX/XLS (ExcelDataReader) e CSV, e monta um JSON com cabeçalhos e linhas **como texto**, mais metadados (id da operação, SHA-256, nome, tabela, usuário). O servidor aplica limpeza, inferência e travamento de tipos com o pipeline atual. Assim a regra de tipos continua num lugar só e não é duplicada em C#.

## 3. Endpoints

### Já existem e serão usados como estão
| Endpoint | Uso no conversor |
|---|---|
| `POST /auth/login` (login por e-mail ou usuário) | Tela de login |
| `POST /auth/refresh` | Renovar o token sem pedir a senha |
| `POST /auth/logout` | Sair |
| `GET /auth/me` | Usuário conectado |
| `GET /empresas` | Escolher a empresa, se o usuário tiver mais de uma |
| `GET /empresas/{id}/acesso/meu` | Cargo e módulos (o app sabe se `conversor` está liberado) |
| `GET /empresas/{id}/acesso/cargos` | Lista de cargos (a regra do Conversor por cargo fica em `/conversor/autorizacoes/cargos`) |
| `GET /empresas/{id}/acesso/pendentes` e `POST .../aprovar` | Já existentes para aprovar vínculos (servem de modelo) |

### A criar na API Central (prefixo `/empresas/{company_id}/conversor`)
| Método e rota | Permissão | Finalidade |
|---|---|---|
| `GET /permissao` | autenticado | O que o usuário pode fazer (usar, editar tabelas, limpar logs, administrar) |
| `POST /solicitacoes` | autenticado | Pedir acesso ao conversor |
| `GET /solicitacoes` e `POST /solicitacoes/{id}/decidir` | DEV | Aprovar ou negar |
| `GET /autorizacoes` | DEV | Cargos com a regra de cada um e usuários com o acesso efetivo e de onde ele vem |
| `PUT/DELETE /autorizacoes/usuarios/{user_id}` | DEV | Liberar, negar ou revogar por usuário (acima do cargo); DELETE volta a valer o cargo |
| `PUT/DELETE /autorizacoes/cargos/{cargo_id}` | DEV | Liberar ou negar por cargo |
| `GET /uso` | DEV | Histórico de uso e de administração (filtros: usuário, período, tipo) |
| `POST /operacoes` | módulo `conversor` | Recebe o JSON com `operacao_id` (UUID do cliente). Idempotente: o mesmo id não grava duas vezes |
| `GET /operacoes/{operacao_id}` | módulo `conversor` | Estado da operação: `recebida`, `gravando`, `gravada` (com linhas e hash), `erro` |
| `GET /operacoes` | módulo `conversor` (DEV vê todas) | Histórico com filtros de usuário, tabela, período e status |
| `GET /tabelas`, `PATCH /tabelas/{id}`, `DELETE /tabelas/{id}` | módulo; editar e excluir conforme o cargo | Cadastro de tabelas, pausar ou retomar, renomear, excluir (exclusão física com confirmação e checagem de dependências: views, FKs e uso pela API) |
| `GET /tabelas/{id}/historico` | módulo | Processamentos e meses fechados |
| `GET /logs`, `GET /logs/exportar`, `POST /logs/limpar` | módulo; limpar só para DEV | Logs centrais. A limpeza afeta só os registros operacionais, nunca a auditoria |
| `GET /modelos` e `GET /modelos/{tabela}` | módulo | Modelos (substitui `/modelo-pastas`) |
| `GET /versao` | público | Versão mínima e atual do app e link do instalador (atualização automática) |

**Confirmação explícita de gravação:** a resposta de `POST /operacoes` só traz `"gravada": true` com `linhas_gravadas` e `sha256` depois do `COMMIT`. O app só apaga o JSON temporário quando recebe esse retorno ou quando `GET /operacoes/{id}` responde `gravada`. Um HTTP 200 sem esse campo não conta como confirmação.

### Tabelas novas (migração `api/creats_sql/app/047_conversor.sql`)
- `app.conversor_tabela`: nome físico, nome de exibição, padrão do nome do arquivo, situação (ativa ou pausada), configurações e último resultado.
- `app.conversor_operacao`: `operacao_id` UUID único, usuário, empresa, arquivo, SHA-256, tabela, etapa, status, linhas, mensagem, datas.
- `app.conversor_log`: registros por etapa (nível ERRO, AVISO, OK ou LIMPA).
- `app.conversor_permissao` (regras por cargo e por usuário, com o nível), `app.conversor_solicitacao` (pedidos de acesso) e `app.conversor_evento` (histórico de uso; só se acrescenta).
- `app.conversor_fechamento_mensal`: mês fechado por tabela. A chave única `(tabela, ano_mes)` impede que o fechamento rode duas vezes.
- **Mudança na Etapa 2:** a liberação por cargo fica em `app.conversor_permissao`, não em `app.modulos`. Motivo: o Conversor tem níveis (operador e gestor) e não é uma tela do site; pôr em `app.modulos` faria a opção aparecer no menu de módulos do site sem efeito. O cargo ADM recebe o nível gestor na migração. Proprietário e DEV têm nível admin pelo perfil. Um cargo "Operação" não foi criado automaticamente: cargo sem módulos libera todas as telas do site (regra de `access_scope.py`), então o DEV deve criá-lo no Painel DEV com os módulos certos e depois liberá-lo no Conversor.

## 4. Fluxo no app (fila local resiliente)

Cada arquivo vira um item numa fila local em SQLite (`%LOCALAPPDATA%\Conversor GP7\fila.db`), que sobrevive a reinícios do app ou do PC:

`detectado → estável → convertido (JSON temporário + SHA-256) → enviado → confirmado → limpo`

- Se o mesmo SHA-256 já foi confirmado, o arquivo é ignorado e o log registra que ele já tinha sido processado.
- O `operacao_id` é gerado uma única vez por item e reaproveitado em toda nova tentativa, por isso o servidor nunca grava duas vezes.
- Falha de rede ou 5xx: novas tentativas com espera crescente (quantidade e intervalo nas Configurações). Ao reabrir o app, ele primeiro consulta `GET /operacoes/{id}` dos itens que estavam em `enviado`.
- Falha de validação (4xx): o arquivo é copiado para a pasta de erros, o item fica disponível para "Reprocessar" e não entra no reenvio automático.
- O arquivo original é mantido por padrão e só é apagado após a confirmação, se isso estiver habilitado.
- O token de refresh fica no `SecureStorage` (DPAPI do Windows). Nenhuma senha ou chave é gravada em texto aberto.

## 5. Histórico mensal

Hoje cada tabela acumula todos os arquivos. Proposta: no primeiro processamento de um mês novo (ou numa tarefa diária no worker da API, `api/worker.py`), para cada tabela ativa com dados do mês anterior:
1. Grava em `app.conversor_fechamento_mensal (tabela, ano_mes)`. Se o registro já existir, nada é feito.
2. Copia as linhas do mês anterior para `<tabela>_<AAAA>_<MM>` (ex.: `d_02_03_04_2026_11`) na mesma transação.
3. A tabela principal mantém o nome e segue para o mês novo.

Fuso: `America/Belem` (o mesmo `TZ` do serviço atual).

**Decidido:** as linhas do mês fechado continuam na tabela principal; o fechamento só cria a cópia histórica.

## 6. Etapas e entregas

| Etapa | Entrega | Como testar |
|---|---|---|
| 2 | Migração 047, módulo `conversor`, endpoints de permissão e solicitação, tela de login no app (com refresh e logout) | pytest na API (permissão negada, solicitação, revogação), login real no app |
| 3 | Navegação em 5 abas (Início, Conversão, Tabelas, Logs, Configurações), reaproveitando o XAML e o estilo atuais | Execução manual e captura de tela |
| 4 | Fila SQLite, leitura de XLSX, XLS e CSV para JSON e detecção de duplicados | Testes xUnit com os arquivos reais de `conversor/tests` |
| 5 | `POST/GET /operacoes` idempotentes, reaproveitando `livefolder`, e confirmação explícita | pytest: reenvio do mesmo id, queda no meio, reprocessamento |
| 6 | Tabelas (editar, pausar, excluir com confirmação), histórico mensal, logs com filtros e exportação | pytest do fechamento (rodar duas vezes não duplica), filtros |
| 7 | Configurações de pastas, limpeza, retenção e recuperação na abertura do app | Matar o app no meio do envio e reabrir |
| 8 | Instalador com verificação da API, atualização automática via `GET /versao`, versão exibida e README | Instalar num PC limpo |

## 7. Riscos
- **Tamanho do JSON:** arquivos de 50 MB podem gerar JSON de 2 a 4 vezes maior. Mitigação: envio com gzip e limite no servidor.
- **Diferenças de leitura:** a leitura de XLS em C# pode divergir do openpyxl/xlrd (datas como número serial). Mitigação: o cliente manda o texto formatado e um teste de regressão compara com os arquivos reais.
- **Convivência com as versões 1.2 e 1.3:** `/ingest` fica ativo até a migração terminar.
- **Python não está no PATH desta máquina:** os testes Python precisam do venv ou do Docker (`testar_local.ps1`).

## 8. Andamento

### Etapa 2: concluída em 14/12/2026
**API Central** (módulo `api/modulos/conversor`, seguindo a regra de módulos: só importa `core`):
- Ordem da decisão de acesso: proprietário/DEV → regra do usuário → regra do cargo → bloqueado. É conferida a cada requisição, sem cache: uma revogação vale na hora.
- Níveis e ações: `operador` (usar), `gestor` (+ editar tabelas, ver e exportar os logs de todos), `admin` (+ excluir tabelas, limpar logs, administrar). As etapas seguintes usam a porta `conversor.exigir(db, user, empresa, ação)`.
- Pedido de acesso: no máximo um pendente por pessoa (índice único parcial); aprovar cria a regra do usuário; liberar ou negar alguém direto encerra o pedido pendente.
- Histórico (`app.conversor_evento`): acessos (um por 10 min), acessos negados, pedidos, decisões e mudanças de regra, com autor e IP.
- Migração `047_conversor.sql`, testada com ROLLBACK numa cópia do banco real (ADM → gestor pelo cargo; APR, diretor, GC, GV e RN ficam bloqueados até o DEV liberar).
- Testes: `api/tests/test_conversor_acesso.py` (8 testes). Suíte completa: 576 passaram, 20 pulados.

**App desktop** (`conversor/desktop/ConversorDesktop`):
- `Services/ApiCentral.cs`: HTTP com a API Central; em caso de 401, renova o token uma vez e repete a chamada; mensagens de erro em português.
- `Services/Sessao.cs`: login, refresh token no cofre do Windows (a senha nunca é gravada), escolha da empresa, consulta de permissão a cada 5 min (se for revogada, o monitoramento para e o app volta ao login), logout.
- `LoginPage`: login, escolha de empresa, tela de "acesso pendente" com o pedido ao DEV e o status do pedido. Configuração avançada só para apontar outra API (teste local); o padrão é `https://api.gp7distribuidora.io`.
- `MainPage`: sem login liberado, não monitora nem envia; o cabeçalho mostra o usuário, o nível e o botão Sair.
- Estilos movidos para `Resources/Styles/Gp7.xaml` (compartilhados entre as telas).

**Transição:** até a Etapa 5, o envio dos arquivos continua pelo `/ingest` do `control.py`, com a chave da aba Configuração. Ou seja, nesta versão é preciso o login **e** a chave antiga. A chave sai quando o envio passar para `/conversor/operacoes`.

**Para publicar a Etapa 2:** rodar `api/migrate.py` (aplica a 047) e reiniciar a API. O painel do DEV para as autorizações será feito na Etapa 6; até lá, a administração é feita pelos endpoints acima.

### Etapa 3: concluída em 15/12/2026 (falta conferir a tela principal com login, ver abaixo)
**App desktop**, cinco abas no lugar das três antigas:
- **Início** (`MainPage.Inicio.cs`): usuário, empresa e nível; status do monitoramento; arquivos processados, conversões, enviados à API e erros (de hoje em destaque e o total desde a instalação); última execução com o resultado; conexão com a API Central (checada a cada minuto, com tempo de resposta e botão Testar).
- **Conversão**: pastas monitoradas e botão de iniciar ou parar (saíram da aba Configurações), mais um resumo de como funciona.
- **Tabelas**: a lista anterior, sem mudança.
- **Logs**: níveis novos AVISO e LIMPA além de ERRO, OK e INFO; filtros Todos, Erros, Avisos, OK e Limpeza; busca por texto; contador. Os filtros por usuário, tabela e período e a exportação ficam para a Etapa 6, quando os logs vierem da API.
- **Configurações**: Conta (usuário, empresa, API Central e versão), Conexão de envio (a chave antiga, marcada como temporária) e Pasta modelo.

Os números do painel vêm de `Services/Estatisticas.cs`, gravados nas preferências do app. Uma falha conta uma vez por versão do arquivo: as novas tentativas automáticas não inflam o número de erros. Por enquanto "Conversões" conta os arquivos que o serviço converteu e gravou; na Etapa 4 passa a contar a conversão para JSON feita no próprio app.

**Correções que apareceram ao abrir o app:**
- A Etapa 2 fazia o app fechar ao abrir (estouro de pilha): a cor `Card` (`Colors.xaml`) e o estilo `Card` (`Gp7.xaml`) tinham a mesma chave, e o estilo passou a referenciar a si mesmo. A cor foi renomeada para `CardBg`.
- O botão Iniciar monitoramento perdia o gradiente ao pausar (procurava `GradBtn` nos recursos da página, que foram para o app).
- O fim de sessão vindo de uma thread de envio mexia na tela fora da thread principal.
- A versão exibida era 1.0.0.1; agora é a do `.csproj` (`Services/Versao.cs`).

**Verificado:** o app compila sem avisos e a tela de login abre e aparece corretamente. **Ainda não verificado:** as cinco abas com um usuário logado, porque isso precisa da API nova rodando (Docker local) e de um banco de teste.

## Mudança de rumo (16/12/2026): serviço em C#, envio só com o login

A pedido, o serviço deixou de ser Python e o envio passou a usar só o login, **sem** levar a gravação
para dentro da API Central (D2 fica superada):

- `control.py`, `conversor_db.py`, `chaves.py`, `modelo_pastas.py`, `livefolder/`, o painel de chaves e
  os testes Python foram removidos. No lugar, `conversor/servidor` (ASP.NET Core, .NET 10) com o mesmo
  contrato: `/ingest`, `/verificar`, `/tabelas`, `/modelo-pastas`, `/status`, `/anomalias`, `/health`.
  Saíram `/painel`, `/admin/*`, `/rescan` e o monitor de pasta no servidor (`conversor-pasta`).
- O motor foi portado com o mesmo comportamento: os testes comparam o resultado C# com o que o Python
  gerava num corpus de referência (`tests/ConversorServidor.Testes/Corpus`), e um teste ponta a ponta
  gravou o mesmo cenário (substituição por UNB, lotes, tabela inteira, evolução de tipos, erros) pelos
  dois serviços em bancos separados, com esquema, dados, controle, anomalias e GRANTs idênticos.
- Acesso: `Authorization: Bearer <token da API Central>` + `X-Empresa-Id`; o serviço confere em
  `GET /empresas/{id}/conversor/permissao` (`permitido` e `acoes.usar`), com cache de 1 minuto.
  A tabela `tb_conversor_chaves` não é mais usada (fica no banco, sem efeito).
- App 1.4: a aba Configurações perdeu "Conexão de envio" (URL e chave); o endereço é fixo
  (`https://conversor.gp7distribuidora.io`), com troca só em "Configuração avançada" no login.
  O app 1.3 deixa de gravar assim que o serviço novo for publicado, até ser atualizado.

### Ajuste (16/12/2026): o serviço não conecta no banco

Pedido seguinte: o serviço do Conversor usa só a API, sem conexão com o banco e sem lista fixa de UNB.

- O serviço C# (`conversor/servidor`) só converte. A gravação passou para a API Central
  (`api/modulos/conversor/gravacao.py`), em rotas novas de `/empresas/{id}/conversor`:
  `gravacao/contexto`, `gravacoes`, `gravacoes/falha`, `tabelas-geradas` e `colunas`, todas com
  `exigir(..., 'usar')`. O serviço chama com o mesmo token do usuário.
- A API grava com uma conexão própria, `CONVERSOR_DATABASE_URL` (o dono das tabelas, `gp7_conversor`;
  ALTER TABLE exige ser o dono), e dá `GRANT SELECT` aos papéis de `CONVERSOR_LEITORES`.
- UNB: a API procura no nome do arquivo os códigos cadastrados em `app.empresa.unb`.
  `UNB_CODIGOS_ARQUIVO`, `DB_URI`, `CONVERSOR_API_KEY` e `CONVERSOR_ADMIN_TOKEN` saíram do serviço;
  `/status` e `/anomalias` também (o diagnóstico fica no banco/na API).
- Conferido de ponta a ponta: API Central (código novo) num banco descartável, conta real, serviço C#
  apontando para ela e o mesmo cenário de 53 envios do teste anterior. Esquema, dados, controle,
  anomalias, metadados e GRANTs saíram idênticos aos do serviço Python.
