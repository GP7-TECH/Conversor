"""Ciclo de vida das chaves contra um SQLite em memoria (o SQL e' portavel)."""
import pytest
from sqlalchemy import create_engine, text
from sqlalchemy.pool import StaticPool

import chaves


@pytest.fixture
def engine(monkeypatch):
    eng = create_engine("sqlite://", poolclass=StaticPool, connect_args={"check_same_thread": False})
    # SQLite nao tem SERIAL/TIMESTAMPTZ/now(): DDL equivalente so' para o teste.
    monkeypatch.setattr(chaves, "_DDL", """
        CREATE TABLE IF NOT EXISTS tb_conversor_chaves (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            nome VARCHAR(80) NOT NULL, prefixo VARCHAR(20) NOT NULL,
            hash_chave CHAR(64) NOT NULL UNIQUE,
            criada_em TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
            ultimo_uso TIMESTAMP, revogada_em TIMESTAMP)""")
    eng.dialect.name  # noqa: B018
    return eng


def _now_sqlite(engine):
    # O UPDATE de revogar usa now(); registra a funcao no SQLite.
    from sqlalchemy import event

    @event.listens_for(engine, "connect")
    def _reg(dbapi_conn, _rec):
        dbapi_conn.create_function("now", 0, lambda: "2026-12-12 10:00:00")


def test_criar_validar_revogar(engine):
    _now_sqlite(engine)
    registro, chave = chaves.criar(engine, "Notebook")
    assert chave.startswith("gp7c_") and len(chave) > 40
    assert registro["ativa"] and chave.startswith(registro["prefixo"])

    with engine.connect() as conn:
        guardado = conn.execute(text("SELECT hash_chave FROM tb_conversor_chaves")).scalar()
    assert chave not in guardado  # so' o hash fica no banco

    assert chaves.validar(engine, chave)
    assert not chaves.validar(engine, chave + "x")
    assert not chaves.validar(engine, "outra")
    assert chaves.existe_ativa(engine)
    assert chaves.listar(engine)[0]["ultimo_uso"] is not None

    assert chaves.revogar(engine, registro["id"])
    assert not chaves.revogar(engine, registro["id"])
    assert not chaves.validar(engine, chave)
    assert not chaves.existe_ativa(engine)
    assert chaves.listar(engine)[0]["ativa"] is False
