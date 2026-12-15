import base64
from pathlib import Path

import pytest
from fastapi import HTTPException

import control


def _payload(file_name="relatorio.csv", group="d_02.02.53", content=b"id;valor\n1;2\n"):
    return control.IngestRequest(
        nome_arquivo=file_name,
        pasta_destino=group,
        conteudo_base64=base64.b64encode(content).decode("ascii"),
    )


class _ChavesFalsas:
    """Substitui o modulo chaves (banco) por um dicionario em memoria."""

    def __init__(self, validas=()):
        self.validas = set(validas)

    def validar(self, _engine, chave):
        return chave in self.validas

    def existe_ativa(self, _engine):
        return bool(self.validas)


def test_ingest_sem_nenhuma_chave_responde_503(monkeypatch):
    monkeypatch.delenv("CONVERSOR_API_KEY", raising=False)
    monkeypatch.setattr(control, "chaves", _ChavesFalsas())
    with pytest.raises(HTTPException) as erro:
        control.ingest(_payload(), authorization="Bearer qualquer")
    assert erro.value.status_code == 503


def test_ingest_recusa_chave_invalida_ou_revogada(monkeypatch):
    monkeypatch.delenv("CONVERSOR_API_KEY", raising=False)
    monkeypatch.setattr(control, "chaves", _ChavesFalsas({"gp7c_valida"}))
    for header in ("Bearer gp7c_outra", "gp7c_valida", None, "Basic gp7c_valida"):
        with pytest.raises(HTTPException) as erro:
            control.ingest(_payload(), authorization=header)
        assert erro.value.status_code == 401


def test_ingest_aceita_chave_legada_do_ambiente(monkeypatch):
    monkeypatch.setenv("CONVERSOR_API_KEY", "expected")
    monkeypatch.setattr(control, "chaves", _ChavesFalsas())
    with pytest.raises(HTTPException) as erro:
        control.ingest(_payload(), authorization="Bearer wrong")
    assert erro.value.status_code == 401
    control._autorizar_ingest("Bearer expected")  # nao levanta


def test_ingest_aceita_chave_do_painel(monkeypatch):
    monkeypatch.delenv("CONVERSOR_API_KEY", raising=False)
    monkeypatch.setattr(control, "chaves", _ChavesFalsas({"gp7c_valida"}))
    control._autorizar_ingest("Bearer gp7c_valida")  # nao levanta


def test_verificar_usa_a_mesma_autorizacao_do_ingest(monkeypatch):
    monkeypatch.delenv("CONVERSOR_API_KEY", raising=False)
    monkeypatch.setattr(control, "chaves", _ChavesFalsas({"gp7c_valida"}))
    assert control.verificar_chave("Bearer gp7c_valida") == {"ok": True}
    with pytest.raises(HTTPException) as erro:
        control.verificar_chave("Bearer gp7c_outra")
    assert erro.value.status_code == 401


def test_admin_exige_token_configurado(monkeypatch):
    monkeypatch.delenv("CONVERSOR_ADMIN_TOKEN", raising=False)
    with pytest.raises(HTTPException) as sem_token:
        control.exigir_admin("Bearer x")
    assert sem_token.value.status_code == 503

    monkeypatch.setenv("CONVERSOR_ADMIN_TOKEN", "segredo")
    with pytest.raises(HTTPException) as errado:
        control.exigir_admin("Bearer outro")
    assert errado.value.status_code == 401
    control.exigir_admin("Bearer segredo")  # nao levanta


def test_ingest_uses_existing_pipeline_and_destination_group(monkeypatch, tmp_path):
    monkeypatch.setenv("CONVERSOR_API_KEY", "expected")
    monkeypatch.setattr(control, "chaves", _ChavesFalsas())
    monkeypatch.setattr(control.tempfile, "gettempdir", lambda: str(tmp_path))
    processed = []

    class FakeResult:
        def mappings(self):
            return self

        def first(self):
            return {
                "tabela_destino": "t_d_02_02_53",
                "status": "SUCESSO",
                "linhas_processadas": 1,
            }

    class FakeConnection:
        def __enter__(self):
            return self

        def __exit__(self, *_args):
            return False

        def execute(self, _query, params):
            assert Path(params["caminho"]).read_bytes() == b"id;valor\n1;2\n"
            return FakeResult()

    class FakeEngine:
        def connect(self):
            return FakeConnection()

        def dispose(self):
            pass

    fake_db = type("FakeDatabase", (), {"engine": FakeEngine()})()
    monkeypatch.setattr(control.C, "DatabaseManager", lambda _uri: fake_db)

    class FakeIngestionEngine:
        def __init__(self, _db):
            pass

        def processar_arquivo(self, path):
            processed.append(Path(path))

    monkeypatch.setattr(control.C, "IngestionEngine", FakeIngestionEngine)

    response = control.ingest(_payload(), authorization="Bearer expected")

    assert response == {
        "ok": True,
        "nome_arquivo": "relatorio.csv",
        "tabela_destino": "t_d_02_02_53",
        "linhas_processadas": 1,
    }
    assert processed[0].parent.name == "d_02.02.53"
    assert control._state["ingest_running"] is False


def test_motivo_falha_esconde_caminho_do_servidor(tmp_path):
    caminho = tmp_path / "conversor_api_uploads" / "pasta" / "ruim.xlsx"
    msg = f"Falha ao ler Excel ({caminho}): calamine error: invalid Zip archive"
    motivo = control._motivo_falha(msg, caminho)
    assert str(tmp_path) not in motivo
    assert "ruim.xlsx" in motivo and "invalid Zip archive" in motivo
    assert control._motivo_falha("Falha (/tmp/x/y.csv): erro", caminho) == "Falha: erro"
    assert control._motivo_falha(None, caminho) == ""


def test_ingest_apaga_upload_e_devolve_motivo(monkeypatch, tmp_path):
    monkeypatch.setenv("CONVERSOR_API_KEY", "expected")
    monkeypatch.setattr(control, "chaves", _ChavesFalsas())
    monkeypatch.setattr(control.tempfile, "gettempdir", lambda: str(tmp_path))
    caminhos = []

    class R:
        def mappings(self):
            return self

        def first(self):
            return {"tabela_destino": None, "status": "ERRO", "linhas_processadas": 0,
                    "mensagem_erro": f"Falha ao ler ({caminhos[0]}): arquivo corrompido"}

    class Conn:
        def __enter__(self):
            return self

        def __exit__(self, *_):
            return False

        def execute(self, *_a):
            return R()

    class Eng:
        def connect(self):
            return Conn()

        def dispose(self):
            pass

    monkeypatch.setattr(control.C, "DatabaseManager", lambda _u: type("D", (), {"engine": Eng()})())

    class Ing:
        def __init__(self, _db):
            pass

        def processar_arquivo(self, path):
            caminhos.append(path)

    monkeypatch.setattr(control.C, "IngestionEngine", Ing)
    with pytest.raises(HTTPException) as erro:
        control.ingest(_payload(), authorization="Bearer expected")
    assert erro.value.status_code == 422
    assert "arquivo corrompido" in erro.value.detail and str(tmp_path) not in erro.value.detail
    assert not Path(caminhos[0]).exists()


def _engine_controle(linhas):
    from sqlalchemy import create_engine, text
    from sqlalchemy.pool import StaticPool

    eng = create_engine("sqlite://", poolclass=StaticPool, connect_args={"check_same_thread": False})
    with eng.begin() as conn:
        conn.execute(text(
            "CREATE TABLE tb_controle_arquivos (id INTEGER PRIMARY KEY, nome_arquivo TEXT, caminho_arquivo TEXT, "
            "tabela_destino TEXT, data_processamento TEXT, status TEXT, linhas_processadas INT, mensagem_erro TEXT)"
        ))
        for linha in linhas:
            conn.execute(text(
                "INSERT INTO tb_controle_arquivos (nome_arquivo, tabela_destino, data_processamento, status, "
                "linhas_processadas, mensagem_erro) VALUES (:n, :t, :d, :s, :l, :e)"
            ), linha)
    return eng


def test_tabelas_agrupa_por_tabela_e_esconde_caminhos(monkeypatch):
    monkeypatch.delenv("CONVERSOR_API_KEY", raising=False)
    monkeypatch.setattr(control, "chaves", _ChavesFalsas({"gp7c_valida"}))
    monkeypatch.setattr(control, "_engine", _engine_controle([
        {"n": "a.xlsx", "t": "t_idade", "d": "2026-12-10 08:00:00", "s": "SUCESSO", "l": 100, "e": None},
        {"n": "b.xlsx", "t": "t_idade", "d": "2026-12-12 08:00:00", "s": "ERRO",
         "l": 0, "e": "Arquivo inválido (/tmp/conversor_api_uploads/idade/b.xlsx)"},
        {"n": "c.csv", "t": "t_cesta_pdt", "d": "2026-12-11 08:00:00", "s": "SUCESSO", "l": 7, "e": None},
        {"n": "x.csv", "t": None, "d": "2026-12-13 08:00:00", "s": "ERRO", "l": 0, "e": "sem tabela"},
    ]))

    with pytest.raises(HTTPException) as erro:
        control.tabelas_geradas(authorization="Bearer outra")
    assert erro.value.status_code == 401

    tabelas = control.tabelas_geradas(authorization="Bearer gp7c_valida")["tabelas"]
    assert [t["tabela"] for t in tabelas] == ["t_idade", "t_cesta_pdt"]
    idade = tabelas[0]
    assert (idade["arquivos"], idade["arquivos_ok"], idade["arquivos_erro"], idade["linhas"]) == (2, 1, 1, 100)
    assert idade["ultimo_ok"] is False
    assert idade["lista"][0]["nome_arquivo"] == "b.xlsx"
    assert idade["lista"][0]["erro"] == "Arquivo inválido"
