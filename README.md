# Conversor GP7

Dois projetos, ambos em C#/.NET:

- `servidor/` — o serviço de conversão (ASP.NET Core). Recebe as planilhas do app em
  `POST /ingest`, converte (encoding, delimitador, cabeçalho, tipos pt-BR) e entrega as linhas
  prontas à **API Central**, que grava no Postgres em `t_<pasta>`. O serviço não tem banco, chave
  nem lista de operações.
- `desktop/ConversorDesktop` — o app Windows (.NET MAUI) que vigia as pastas e envia os arquivos.

## Acesso: só o login

O app envia tudo para `https://conversor.gp7distribuidora.io/ingest` com o **mesmo login** da
API Central: `Authorization: Bearer <token de acesso>` e `X-Empresa-Id: <empresa escolhida>`.
O serviço confere na API Central (`GET /empresas/{id}/conversor/permissao`) se o Conversor está
liberado para aquele usuário naquela empresa (`permitido` e `acoes.usar`); a resposta positiva
fica 1 minuto em cache. Com o mesmo token ele chama as rotas de gravação da API, que conferem a
permissão de novo. Não há URL, chave nem painel a cadastrar.

As chaves `gp7c_...` da versão 1.3 do app não valem mais: o serviço responde pedindo para
atualizar o app.

## Serviço

```powershell
docker compose up -d --build      # .env opcional: só CONVERSOR_API_CENTRAL_URL (padrão: produção)
```

| Rota | Acesso | O que faz | Na API Central |
| --- | --- | --- | --- |
| `GET /health` | livre | saúde do serviço | — |
| `GET /verificar` | login | confere o acesso sem gravar nada | `conversor/permissao` |
| `POST /ingest` | login | `{nome_arquivo, pasta_destino, conteudo_base64}` → `t_<pasta>` | `conversor/gravacao/contexto`, `conversor/gravacoes` (ou `gravacoes/falha`) |
| `GET /tabelas` | login | tabelas geradas e os arquivos de cada uma | `conversor/tabelas-geradas` |
| `GET /modelo-pastas` | login | zip com uma pasta por base do GP7, `LEIA-ME.txt` e `.MODELO - <arquivo>` | `conversor/colunas` |

Fluxo de um envio: o serviço pede à API o **contexto** da pasta (tabela de destino, tipos já
travados da tabela e o padrão global por nome de coluna), converte o arquivo com esses tipos e
manda à API o JSON compactado (gzip) com as colunas, as linhas em formato COPY e as anomalias. Se o
arquivo nem converte (ilegível, vazio), o serviço registra a falha na API.

**API Central fora do ar**: o serviço tenta de novo por alguns segundos (3 tentativas, esperas de 1 s e
3 s) em falta de conexão ou 502/503/504. Se a API continuar fora, responde **503 com `Retry-After: 10`**
(nunca 500) e o app reenvia o arquivo sozinho. Reenviar é seguro: na API o mesmo arquivo substitui as
próprias linhas e o próprio registro, numa transação. 4xx da API (login, permissão, arquivo recusado)
não são repetidos.

Arquivos aceitos: CSV, XLSX, XLSM, XLS e XLSB, até 50 MB por envio. Um arquivo por vez no serviço;
quem chega espera a vez (até 5 minutos, depois 409). Na API, envios para a mesma tabela também
esperam a vez (trava no banco).

### Regras de gravação (API Central, `api/modulos/conversor/gravacao.py`)

- Tabela de destino: `t_` + nome da pasta (minúsculo, não-letras viram `_`).
- **Código da operação (UNB)**: procurado no nome do arquivo entre as operações cadastradas na API
  (`app.empresa.unb`); não há lista fixa.
- **Substituição**: com o código da operação no nome do arquivo, o arquivo novo substitui
  tudo daquela operação; sem código, a tabela inteira; em `t_resumo_tasks` (lotes), só o arquivo
  de mesmo nome. Lotes do mesmo mês (`2026-12a_817260`, `2026-12b_817260`) convivem. Os
  registros trocados ficam como `SUBSTITUIDO` em `tb_controle_arquivos`.
- O tipo de cada coluna fica fixo na tabela (`tb_metadados_colunas`); arquivos novos só alargam
  (ex.: INTEGER → NUMERIC, VARCHAR maior). Valores que não cabem viram NULL e vão para
  `tb_log_anomalias`.
- A API grava com `CONVERSOR_DATABASE_URL` (o dono das tabelas: `gp7_conversor` na VPS, schema
  `conversor`) e dá `GRANT SELECT` nas `t_*` aos papéis de `CONVERSOR_LEITORES` (`gp7_dados`).

### Testes

```powershell
dotnet test tests\ConversorServidor.Testes
```

`tests/ConversorServidor.Testes/Corpus` tem arquivos de referência (CSV em vários encodings e
delimitadores, cabeçalhos sujos, xlsx/xls/xlsb tipados, casos aleatórios) com o resultado
esperado (`*.esperado.json`) gerado pela versão anterior em Python: o motor C# tem de dar
exatamente o mesmo resultado (colunas, tipos, valores, anomalias). A gravação é testada na API
(`api/tests/test_conversor_gravacao.py`).

### Publicar a URL (HTTPS)

A porta do compose fica presa a `127.0.0.1`. O proxy `infra/gp7-proxy` publica
`conversor.gp7distribuidora.io` → `gp7-conversor-api:8000` (rede `gp7conversor_default`).
Publicar: `publicar.bat` (ver `infra/publicar.ps1`). Antes, a API Central precisa estar publicada
com as rotas de gravação e com `CONVERSOR_DATABASE_URL`/`CONVERSOR_LEITORES` no `.env` dela.

## App desktop

```powershell
dotnet build desktop\ConversorDesktop\ConversorDesktop.csproj -f net11.0-windows10.0.19041.0
dotnet run --project desktop\ConversorDesktop\ConversorDesktop.csproj -f net11.0-windows10.0.19041.0
```

Entre com o usuário do GP7, escolha a empresa e adicione as pastas: não há mais nada a
configurar. Endereços diferentes (teste local) ficam em **Configuração avançada**, na tela de
login.

```mermaid
flowchart TD
    A[Entrar com o login do GP7] --> B[Escolher pastas locais]
    B --> C[App monitora pastas e subpastas]
    C --> D{Arquivo CSV ou Excel novo/alterado?}
    D -- Não --> C
    D -- Sim --> E[Validar formato e limite de 50 MB]
    E --> F[POST /ingest com o token do login + empresa]
    F --> G[Serviço confere a permissão na API Central]
    G --> H[Serviço converte; API Central grava em t_pasta]
    H --> I[Atualizar status no desktop]
    I --> C
```

O app roda em segundo plano: fechar a janela só a esconde no ícone da bandeja (botão direito →
**Sair** para encerrar), e o instalador (`desktop\instalador\gerar_instalador.ps1`) o põe para
iniciar com o Windows. A cada minuto o app também verifica as pastas para recuperar eventos que o
Windows possa não ter notificado. Arquivos já enviados só são reenviados se tamanho ou data de
modificação mudarem. Se o token de acesso vencer no meio de um envio, o app renova e tenta de novo.

### Quando a API Central (ou o serviço) cai

O app nunca fala com o banco e nunca desiste: espera a API voltar e continua.

- **Envio**: sem conexão, tempo esgotado, 5xx, 408, 409 ou 429 deixam o arquivo **pendente**. A tela mostra
  "API Central indisponível — aguardando para reenviar" (cabeçalho "Aguardando API", painel Início e ícone
  da bandeja) e o app tenta de novo com espera crescente (2 s, 4 s, 8 s... até 60 s, respeitando o
  `Retry-After`), sem limite de tentativas. Um único relógio vale para todos os pendentes: enquanto a
  espera corre, nenhum outro arquivo gasta pedido. Quando a checagem da tela Início vê a API de volta, os
  pendentes saem na hora.
- **Recusas** continuam definitivas: 413/422 (o arquivo em si) só voltam quando o arquivo mudar; 401/403/404
  voltam na varredura seguinte (1 minuto).
- **Nada se perde ao fechar o app**: o que não foi gravado não entra no histórico local de enviados
  (`conversor.processed_files`), e a varredura da abertura envia de novo.
- **Login**: ao abrir com a sessão salva, entrar com usuário e senha ou escolher a empresa com a API fora,
  o app mostra "API Central indisponível — aguardando..." e tenta de novo sozinho (mesma espera crescente),
  em vez de parar num erro. Senha errada, usuário sem acesso etc. aparecem na hora, como antes.
