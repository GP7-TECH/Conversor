"""Modelo de pastas do conversor: um .zip com uma pasta por tabela lida pelo GP7, cada uma com
LEIA-ME.txt e um modelo do arquivo esperado.

O app desktop baixa (GET /modelo-pastas) e extrai na pasta que o usuário vai monitorar. A regra que
o modelo explica é a do IngestionEngine (conversor_db.py):
  - a tabela é t_<nome da pasta do arquivo>;
  - gravar um arquivo apaga antes as linhas que vieram de um arquivo com o MESMO nome.
Os modelos começam com "." para o app não enviá-los (IsSupported ignora esses nomes).

As colunas saem do banco na hora (information_schema), então o modelo acompanha a tabela de verdade.
"""
from __future__ import annotations

import csv
import io
import zipfile

from openpyxl import Workbook
from openpyxl.styles import Font, PatternFill
from sqlalchemy import text

# Colunas que o próprio conversor acrescenta (e lixo de CSV com linha "sep=;"): não vão no modelo.
_AUTOMATICAS = ("arquivo_origem", "unb_arquivo", "arquivo_atualizado_em", "sep", "coluna_sem_nome_1")

_TIPOS = {"integer": "número inteiro", "smallint": "número inteiro", "bigint": "número inteiro",
          "numeric": "número decimal", "double precision": "número decimal", "real": "número decimal",
          "date": "data (dd/mm/aaaa)", "timestamp without time zone": "data e hora", "boolean": "sim/não",
          "text": "texto", "character varying": "texto"}

PASTAS = [
    {"pasta": "Bees_Force", "tabela": "t_bees_force", "formato": "xlsx",
     "arquivos": ["2026-12_817260.xlsx", "2026-12_835242.xlsx", "2026-12_1027263.xlsx"],
     "origem": "Exportação de tarefas do BEES Force, um arquivo por operação e por mês.",
     "nomes": "AAAA-MM_<UNB>.xlsx (ex.: 2026-12_817260.xlsx). Reenviar o mesmo nome substitui aquele mês daquela "
              "operação; mês novo = arquivo novo, e o histórico dos meses anteriores fica.",
     "atencao": "O Excel corta a exportação em 150.000 linhas: se chegar perto disso, divida o mês "
                "(ex.: 2026-12a_817260.xlsx e 2026-12b_817260.xlsx).",
     "usado": "Remuneração (pontos Force validados), Tarefas, Loja Ideal, Score5 e catálogo de metas do Painel."},
    {"pasta": "cesta_pdt", "tabela": "t_cesta_pdt", "formato": "xlsx", "arquivos": ["base.xlsx"],
     "origem": "Cadastro de produtos: código, categoria, família, marca, retornável e segmento.",
     "usado": "Volume (painel e dia a dia), Coberturas, Crítica, Multipack, SKU por PDV, Loja Ideal."},
    {"pasta": "cestas_produos", "tabela": "t_cestas_produos", "formato": "xlsx", "arquivos": ["base.xlsx"],
     "origem": "Produtos por cesta (código abreviado, embalagem consolidada, cesta).",
     "usado": "Tarefas (produtos de cada tarefa)."},
    {"pasta": "Cliente preço", "tabela": "t_cliente_preço", "formato": "csv",
     "arquivos": ["Relatorio_Localizacoes.csv"],
     "origem": "Relatório de localizações/segmento de preço dos clientes (CSV separado por ponto e vírgula).",
     "usado": "Bot Cora (tabela de preços por cliente)."},
    {"pasta": "D&D dezembro", "tabela": "t_d_d_dezembro", "formato": "xlsx",
     "arquivos": ["817260.xlsx", "835242.xlsx", "1027263.xlsx"],
     "origem": "Histórico de volume dia a dia de dezembro (HL) dos anos anteriores: coluna 'ano' com o dia "
               "do mês (1 a 31) e uma coluna por ano.",
     "nomes": "<UNB>.xlsx — o nome TEM de começar com o código da operação: é dele que sai a UNB.",
     "usado": "Volume dia a dia (comparativo com dezembro dos anos anteriores)."},
    {"pasta": "idade", "tabela": "t_idade", "formato": "xlsx",
     "arquivos": ["817260.xlsx", "835242.xlsx", "1027263.xlsx"],
     "origem": "Estoque por validade (local, rua, produto, quantidade, vencimento), um arquivo por operação.",
     "nomes": "<UNB>.xlsx — o nome TEM de começar com o código da operação. Use sempre .xlsx: "
              "817260.csv e 817260.xlsx são nomes diferentes e as duas cargas somariam.",
     "usado": "Grade de estoque e Crítica (idade do produto)."},
    {"pasta": "INFO PDV", "tabela": "t_info_pdv", "formato": "xlsx", "arquivos": ["BASE PDVS.xlsx"],
     "origem": "Base de PDVs: código UNB+PDV, nome, cidade, segmentação, cadastro e próxima visita.",
     "usado": "Tarefas e Loja Ideal (dados do cliente)."},
    {"pasta": "loja ideal", "tabela": "t_loja_ideal", "formato": "xlsx", "arquivos": ["loja ideal.xlsx"],
     "origem": "Relatório do programa Loja Ideal por PDV (execução, sortimento, faturamento, pontos).",
     "usado": "Loja Ideal."},
    {"pasta": "PDV CRITICO N.IDADE", "tabela": "t_pdv_critico_n_idade", "formato": "xlsx",
     "arquivos": ["BASE CLIENTES CRITICOS.xlsx"],
     "origem": "PDVs críticos que não podem receber produto com idade acima do limite (unb, pdv, idade).",
     "usado": "Crítica de vendas."},
    {"pasta": "planificador S5", "tabela": "t_planificador_s5", "formato": "xlsx",
     "arquivos": ["planificador_S5.xlsx"],
     "origem": "Planificador do Score5 por PDV (KPIs, visitas, tasks).",
     "usado": "Score5 (planificador)."},
    {"pasta": "portfolio S5", "tabela": "t_portfolio_s5", "formato": "xlsx", "arquivos": ["portifolio_S5.xlsx"],
     "origem": "Portfólio do Score5 por PDV (metas e execução por produto/embalagem).",
     "usado": "Score5 (portfólio)."},
    {"pasta": "Produtos preço", "tabela": "t_produtos_preço", "formato": "csv", "arquivos": ["PrecosSegmentos.csv"],
     "origem": "Tabela de preços por segmento/localização/SKU (CSV separado por ponto e vírgula).",
     "usado": "Bot Cora (preços)."},
    {"pasta": "Resumo Tasks", "tabela": "t_resumo_tasks", "formato": "xlsx", "arquivos": ["data_lote_01.xlsx"],
     "origem": "Resumo das tasks: texto simplificado da task e o SKU/categoria/família/marca/embalagem dela.",
     "nomes": "Arquivos em lotes (a exportação passa de 150.000 linhas). Cada nome é uma carga: reenviar o "
              "mesmo nome substitui aquele lote; nome novo SOMA ao que já existe.",
     "usado": "Tarefas (produtos por task) e catálogo de tasks."},
]


def colunas(engine) -> dict[str, list[tuple[str, str]]]:
    """Colunas de dados de cada tabela do modelo, na ordem da tabela."""
    with engine.connect() as conn:
        linhas = conn.execute(text(
            "SELECT table_name, column_name, data_type FROM information_schema.columns "
            "WHERE table_schema = current_schema() AND table_name = ANY(:tabelas) "
            "ORDER BY table_name, ordinal_position"), {"tabelas": [p["tabela"] for p in PASTAS]}).all()
    saida: dict[str, list[tuple[str, str]]] = {}
    for tabela, coluna, tipo in linhas:
        if coluna not in _AUTOMATICAS:
            saida.setdefault(tabela, []).append((coluna, tipo))
    return saida


def _xlsx(cabecalho: list[str]) -> bytes:
    wb = Workbook()
    ws = wb.active
    ws.title = "dados"
    ws.append(cabecalho)
    for cel in ws[1]:
        cel.font = Font(bold=True, color="FFFFFF")
        cel.fill = PatternFill("solid", fgColor="1F4E78")
        ws.column_dimensions[cel.column_letter].width = max(12, len(str(cel.value)) + 4)
    ws.freeze_panes = "A2"
    buffer = io.BytesIO()
    wb.save(buffer)
    return buffer.getvalue()


def _csv(cabecalho: list[str]) -> bytes:
    buffer = io.StringIO()
    csv.writer(buffer, delimiter=";", lineterminator="\r\n").writerow(cabecalho)
    return ("﻿" + buffer.getvalue()).encode("utf-8")


def _leia_me(p: dict, cols: list[tuple[str, str]]) -> str:
    linhas = [f"PASTA: {p['pasta']}", f"TABELA NO BANCO: public.{p['tabela']}", "",
              "O QUE É:", f"  {p['origem']}", "", "ONDE O SITE USA:", f"  {p['usado']}", "",
              "ARQUIVOS QUE O CONVERSOR LÊ NESTA PASTA:", *[f"  - {a}" for a in p["arquivos"]]]
    if p.get("nomes"):
        linhas += ["", "REGRA DO NOME:", f"  {p['nomes']}"]
    linhas += ["", "COMO SUBSTITUIR OS DADOS:",
               "  Salve o arquivo novo aqui com o MESMO nome do anterior. O conversor apaga as linhas que vieram",
               "  daquele nome e grava as novas. Um nome diferente não substitui nada: soma.",
               "  A primeira linha da planilha é o cabeçalho; dados a partir da linha 2."]
    if p.get("atencao"):
        linhas += ["", "ATENÇÃO:", f"  {p['atencao']}"]
    linhas += ["", "MODELO:",
               f"  .MODELO - {p['arquivos'][0]} tem o cabeçalho esperado. Ele começa com ponto, então o conversor",
               "  não o envia. Para usar: copie, renomeie sem o '.MODELO - ' e preencha (ou cole a exportação).", ""]
    if cols:
        largura = max(len(c) for c, _ in cols)
        linhas += ["COLUNAS (nome no cabeçalho -> tipo gravado no banco):",
                   *[f"  {c.ljust(largura)}  {_TIPOS.get(t, t)}" for c, t in cols]]
    else:
        linhas += ["COLUNAS: a tabela ainda não existe no banco; o primeiro arquivo enviado define as colunas."]
    linhas += ["", "O conversor acrescenta sozinho: arquivo_origem (nome do arquivo), arquivo_atualizado_em",
               "(data do arquivo) e, quando o nome traz o código da operação, unb_arquivo."]
    return "\r\n".join(linhas) + "\r\n"


def _leia_me_geral() -> str:
    linhas = ["ESTRUTURA DE DADOS DO CONVERSOR GP7", "",
              "COMO FUNCIONA",
              "  - Adicione no app Conversor a pasta onde este modelo foi extraído. Ele vigia todas as subpastas",
              "    e envia todo .xlsx, .xls, .xlsm, .xlsb e .csv novo ou alterado.",
              "  - A tabela de destino é o nome da PASTA onde o arquivo está: 'loja ideal' -> public.t_loja_ideal.",
              "    Não renomeie as pastas: nome diferente cria outra tabela, que o site não lê.",
              "  - Substituir = mesmo nome de arquivo. O conversor apaga as linhas que vieram daquele nome e grava",
              "    o conteúdo novo. Arquivo com nome novo SOMA aos dados existentes.",
              "  - Arquivos começando com '.' ou '~$' não são enviados (modelos e planilhas abertas no Excel).",
              "  - Limite de 50 MB por arquivo. Feche a planilha no Excel antes de salvar a versão final.",
              "  - Não deixe outras planilhas nas pastas: tudo que for planilha é gravado.", "", "PASTAS"]
    linhas += [f"  {p['pasta']:<22} -> public.{p['tabela']:<24} {', '.join(p['arquivos'])}" for p in PASTAS]
    linhas += ["", "Detalhes, colunas e regras de nome: LEIA-ME.txt de cada pasta."]
    return "\r\n".join(linhas) + "\r\n"


def gerar_zip(engine) -> bytes:
    cols = colunas(engine)
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w", zipfile.ZIP_DEFLATED) as z:
        z.writestr("LEIA-ME.txt", _leia_me_geral().encode("utf-8-sig"))
        for p in PASTAS:
            c = cols.get(p["tabela"], [])
            cabecalho = [nome for nome, _ in c]
            z.writestr(f"{p['pasta']}/LEIA-ME.txt", _leia_me(p, c).encode("utf-8-sig"))
            if cabecalho:
                modelo = _csv(cabecalho) if p["formato"] == "csv" else _xlsx(cabecalho)
                z.writestr(f"{p['pasta']}/.MODELO - {p['arquivos'][0]}", modelo)
    return buffer.getvalue()
