# Conversor GP7

O conversor desktop para Windows está em `desktop/ConversorDesktop` e é feito
com .NET MAUI. Ele solicita a URL da API e a chave de acesso, permite escolher
pastas locais para monitorar e envia automaticamente arquivos CSV/Excel novos
ou alterados como JSON autenticado com Bearer.

## Serviço (API de gravação + painel de chaves)

`control.py` sobe a API e o painel web. Para rodar:

```powershell
copy .env.example .env      # preencha DB_URI e CONVERSOR_ADMIN_TOKEN
docker compose up -d --build
```

- Painel: `http://127.0.0.1:8020/painel` — entra com o `CONVERSOR_ADMIN_TOKEN`.
  Mostra a **URL de gravação** e permite **criar e revogar chaves de acesso**.
  Cada chave (`gp7c_...`) aparece uma única vez, na criação; o banco guarda só o
  SHA-256 dela (tabela `tb_conversor_chaves`, criada sozinha no `DB_URI`).
- Gravação: `POST /ingest` com `Authorization: Bearer <chave>`, JSON com
  `nome_arquivo`, `pasta_destino` e `conteudo_base64`. O arquivo passa pelo
  mesmo `IngestionEngine` do monitor de pastas: tabela `t_<pasta>`, mesmas regras
  de tipagem, rastreio, metadados e idempotência.
- `GET /verificar` confere a chave sem gravar (o app usa ao salvar a conexão).
- `GET /modelo-pastas` (mesma chave) devolve um .zip com uma pasta por base lida pelo GP7
  (`t_bees_force`, `t_loja_ideal`, `t_resumo_tasks`...), cada uma com `LEIA-ME.txt` e
  `.MODELO - <arquivo>` com as colunas atuais da tabela (`modelo_pastas.py`). O botão
  **Baixar pasta modelo** do app extrai na pasta escolhida; os modelos começam com "."
  e o app não os envia.
- `GET /tabelas` (mesma chave) lista as tabelas geradas (`tb_controle_arquivos`) com os
  arquivos de cada uma; é a aba **Tabelas geradas** do app.
- `/admin/*`, `/status`, `/anomalias` e `/rescan` exigem o token de administrador.
- `CONVERSOR_PUBLIC_URL` define o endereço mostrado no painel (ex.:
  `https://conversor.gp7distribuidora.io`). `CONVERSOR_API_KEY`, se definido,
  continua aceito como chave fixa (legado).

Arquivos aceitos: CSV, XLSX, XLS, XLSM e XLSB, até 50 MB por envio.

### Publicar a URL (HTTPS)

A porta do compose fica presa a `127.0.0.1`. Para gravar de outros computadores,
o proxy `infra/gp7-proxy` já tem o bloco `conversor.gp7distribuidora.io`:

1. Criar o registro A `conversor` → IP da VPS no DNS do domínio.
2. Subir este projeto na VPS (`/opt/gp7-conversor`) com `docker compose up -d --build`
   (cria a rede `gp7conversor_default`).
3. Atualizar o proxy: `docker compose up -d` e `caddy reload` em `/opt/gp7-proxy`.

## Fluxo de monitoramento

```mermaid
flowchart TD
    A[Configurar URL e chave da API] --> B[Escolher pastas locais]
    B --> C[App monitora pastas e subpastas]
    C --> D{Arquivo CSV ou Excel novo/alterado?}
    D -- Não --> C
    D -- Sim --> E[Validar formato e limite de 50 MB]
    E --> F[Enviar arquivo para POST /ingest com Bearer]
    F --> G[Pipeline atual converte e normaliza]
    G --> H[Gravar no PostgreSQL em t_pasta]
    H --> I[Atualizar status no desktop]
    I --> C
```

O app tem três abas: **Tabelas geradas**, **Logs** (histórico local, um arquivo por dia em
`%LOCALAPPDATA%\...\logs`) e **Configuração**. Ele roda em segundo plano: fechar a janela só a
esconde no ícone da bandeja (clique para abrir, botão direito → **Sair** para encerrar), e o
instalador (`desktop\instalador\gerar_instalador.ps1`) o põe para iniciar com o Windows,
escondido (`--segundo-plano`). Abrir o app de novo só mostra a janela da instância que já roda. As pastas
selecionadas e o histórico de arquivos enviados são salvos no Windows; a cada
minuto o app também verifica as pastas para recuperar eventos que o Windows
possa não ter notificado. Arquivos já enviados só são reenviados se tamanho ou
data de modificação mudar. O serviço API precisa estar acessível para que os
envios sejam gravados; falhas ficam visíveis no status do aplicativo e são
tentadas novamente na próxima verificação.

## Executar o app desktop

No Windows com o workload MAUI instalado:

```powershell
dotnet build desktop\ConversorDesktop\ConversorDesktop.csproj -f net11.0-windows10.0.19041.0
dotnet run --project desktop\ConversorDesktop\ConversorDesktop.csproj -f net11.0-windows10.0.19041.0
```

No app, cole a URL de gravação e a chave criadas no painel (a rota `/ingest` é
acrescentada se omitida) e clique em **Salvar e testar conexão**; depois adicione
as pastas. O botão **Abrir painel de chaves** abre o `/painel` do mesmo serviço. A chave é armazenada no
cofre seguro do Windows; `DB_URI` nunca é solicitado nem enviado pelo cliente
desktop. Use o botão de monitoramento para pausar ou retomar o envio.
