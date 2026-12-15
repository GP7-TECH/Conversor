import polars as pl

from livefolder import structure_analyzer as S


def test_remove_coluna_100_por_cento_vazia():
    df = pl.DataFrame({"a": ["1", "2"], "vazia": [None, None]})
    out, report = S.analyze_and_clean(df)
    assert "vazia" not in out.columns
    assert report.empty_columns == ["vazia"]


def test_remove_coluna_so_espacos():
    df = pl.DataFrame({"a": ["1", "2"], "vazia": ["  ", " "]})
    out, report = S.analyze_and_clean(df)
    assert "vazia" not in out.columns


def test_remove_linhas_total_subtotal_resumo():
    df = pl.DataFrame({
        "a": ["1", "2", "TOTAL", "SUBTOTAL", "Resumo", "3"],
        "b": ["x", "y", "999", "888", "777", "z"],
    })
    out, report = S.analyze_and_clean(df)
    assert out["a"].to_list() == ["1", "2", "3"]
    assert report.junk_rows_dropped == 3


def test_lixo_so_avaliado_nas_3_primeiras_colunas():
    df = pl.DataFrame({
        "a": ["1", "2"],
        "b": ["x", "y"],
        "c": ["z", "w"],
        "d": ["TOTAL", "n"],  # 4a coluna — não deve contar
    })
    out, report = S.analyze_and_clean(df)
    assert out.height == 2
    assert report.junk_rows_dropped == 0


def test_remove_linhas_totalmente_vazias():
    df = pl.DataFrame({"a": ["1", None, "3"], "b": ["x", None, "z"]})
    out, report = S.analyze_and_clean(df)
    assert out.height == 2
    assert report.fully_empty_rows_dropped == 1


def test_dataframe_vazio_nao_quebra():
    df = pl.DataFrame({"a": [], "b": []}, schema={"a": pl.Utf8, "b": pl.Utf8})
    out, report = S.analyze_and_clean(df)
    assert out.height == 0


def test_remove_rodape_de_filtros_do_bees_force():
    # Rodapé que toda exportação do BEES Force traz no fim (visto em t_bees_force, 12/2026).
    filtros = "Filtros aplicados:\nmes_ano é Dez/26\noperacao é GP7 Maraba\ngeo é NO"
    df = pl.DataFrame({
        "mes_ano": ["Dez/26", "Dez/26", filtros],
        "data_criacao": ["01/12/2026", "02/12/2026", None],
        "pdv": ["123", "456", None],
    })
    out, report = S.analyze_and_clean(df)
    assert out["mes_ano"].to_list() == ["Dez/26", "Dez/26"]
    assert report.junk_rows_dropped == 1
    assert report.export_truncado is False


def test_aviso_de_exportacao_cortada_e_removido_e_sinalizado():
    df = pl.DataFrame({
        "mes_ano": ["Nov/26", "Exported data exceeded the allowed volume. Some data may have been omitted."],
        "data_criacao": ["01/11/2026", "Filtros aplicados:\nmes_ano é Nov/26"],
        "pdv": ["123", None],
    })
    out, report = S.analyze_and_clean(df)
    assert out.height == 1
    assert report.export_truncado is True


def test_texto_de_filtro_no_meio_da_celula_nao_e_lixo():
    # Só o começo da célula conta: uma tarefa que cita filtros continua sendo dado.
    df = pl.DataFrame({"a": ["Tarefa: conferir filtros aplicados na gôndola"], "b": ["x"]})
    out, report = S.analyze_and_clean(df)
    assert out.height == 1 and report.junk_rows_dropped == 0
