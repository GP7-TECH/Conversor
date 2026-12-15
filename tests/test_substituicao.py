"""O que um arquivo novo substitui na tabela (decisão de 15/12/2026): mesma operação, tabela inteira ou
só o mesmo nome (tabelas em lotes)."""
import conversor_db as C


def test_arquivo_com_operacao_substitui_toda_a_operacao():
    condicao, p = C.filtro_substituicao("2027-01_817260.xlsx", "t_bees_force", "817260")
    assert condicao == "arquivo_origem = :nome OR unb_arquivo = :unb"
    assert p == {"nome": "2027-01_817260.xlsx", "unb": "817260"}


def test_arquivo_sem_operacao_substitui_a_tabela_inteira():
    assert C.filtro_substituicao("BASE PDVS.xlsx", "t_info_pdv", None) == ("TRUE", {})


def test_tabela_em_lotes_so_substitui_o_mesmo_nome():
    condicao, p = C.filtro_substituicao("data_lote_02.xlsx", "t_resumo_tasks", None)
    assert condicao == "arquivo_origem = :nome" and p == {"nome": "data_lote_02.xlsx"}


def test_lotes_do_mesmo_mes_convivem():
    condicao, p = C.filtro_substituicao("2026-12b_817260.xlsx", "t_bees_force", "817260")
    assert "!~*" in condicao and p["lotes"] == "^2026-12[a-z][_ .-]"
    import re
    lotes = re.compile(p["lotes"], re.I)
    assert lotes.match("2026-12a_817260.xlsx")            # o outro lote do mês fica
    assert not lotes.match("2026-11_817260.xlsx")          # o mês anterior sai
    assert not lotes.match("2026-12_817260.xlsx")          # o mês inteiro sem lote sai


def test_leitores_so_aceita_nome_de_papel(monkeypatch):
    monkeypatch.setenv("CONVERSOR_LEITORES", "gp7_dados, x; drop table y, Outro")
    import importlib
    m = importlib.reload(C)
    try:
        assert m.CONVERSOR_LEITORES == ["gp7_dados"]
    finally:
        monkeypatch.delenv("CONVERSOR_LEITORES")
        importlib.reload(C)
