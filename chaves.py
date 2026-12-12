# -*- coding: utf-8 -*-
"""
chaves.py — chaves de acesso do Conversor (POST /ingest).

Cada chave é gerada aqui e mostrada UMA vez, na criação. O banco guarda só o
SHA-256 dela e um prefixo curto para identificação na tela; quem perder a
chave revoga e cria outra. Revogar é imediato: a próxima chamada com ela já
recebe 401.
"""
from __future__ import annotations

import hashlib
import secrets
from datetime import datetime, timezone

from sqlalchemy import text
from sqlalchemy.engine import Engine

PREFIXO_CHAVE = "gp7c_"
_TAM_PREFIXO_VISIVEL = len(PREFIXO_CHAVE) + 6

_DDL = """
CREATE TABLE IF NOT EXISTS tb_conversor_chaves (
    id           SERIAL PRIMARY KEY,
    nome         VARCHAR(80)  NOT NULL,
    prefixo      VARCHAR(20)  NOT NULL,
    hash_chave   CHAR(64)     NOT NULL UNIQUE,
    criada_em    TIMESTAMPTZ  NOT NULL DEFAULT now(),
    ultimo_uso   TIMESTAMPTZ,
    revogada_em  TIMESTAMPTZ
)
"""


def _hash(chave: str) -> str:
    return hashlib.sha256(chave.encode("utf-8")).hexdigest()


def garantir_tabela(engine: Engine) -> None:
    with engine.begin() as conn:
        conn.execute(text(_DDL))


def _registro(row) -> dict:
    def iso(valor):
        return valor.isoformat() if isinstance(valor, datetime) else valor

    return {
        "id": row["id"],
        "nome": row["nome"],
        "prefixo": row["prefixo"],
        "criada_em": iso(row["criada_em"]),
        "ultimo_uso": iso(row["ultimo_uso"]),
        "revogada_em": iso(row["revogada_em"]),
        "ativa": row["revogada_em"] is None,
    }


def criar(engine: Engine, nome: str) -> tuple[dict, str]:
    """Cria uma chave nova. Devolve (registro, chave_em_texto); a chave em
    texto não fica guardada em lugar nenhum."""
    garantir_tabela(engine)
    chave = PREFIXO_CHAVE + secrets.token_urlsafe(32)
    with engine.begin() as conn:
        row = conn.execute(
            text(
                "INSERT INTO tb_conversor_chaves (nome, prefixo, hash_chave) "
                "VALUES (:nome, :prefixo, :hash) "
                "RETURNING id, nome, prefixo, criada_em, ultimo_uso, revogada_em"
            ),
            {"nome": nome, "prefixo": chave[:_TAM_PREFIXO_VISIVEL], "hash": _hash(chave)},
        ).mappings().one()
    return _registro(row), chave


def listar(engine: Engine) -> list[dict]:
    garantir_tabela(engine)
    with engine.connect() as conn:
        rows = conn.execute(
            text(
                "SELECT id, nome, prefixo, criada_em, ultimo_uso, revogada_em "
                "FROM tb_conversor_chaves "
                "ORDER BY (revogada_em IS NOT NULL), criada_em DESC"
            )
        ).mappings().all()
    return [_registro(r) for r in rows]


def revogar(engine: Engine, chave_id: int) -> bool:
    """Revoga a chave. False se ela não existe ou já estava revogada."""
    garantir_tabela(engine)
    with engine.begin() as conn:
        res = conn.execute(
            text(
                "UPDATE tb_conversor_chaves SET revogada_em = now() "
                "WHERE id = :id AND revogada_em IS NULL"
            ),
            {"id": chave_id},
        )
    return res.rowcount > 0


def validar(engine: Engine, chave: str) -> bool:
    """True se a chave existe e está ativa; registra o último uso."""
    if not chave or not chave.startswith(PREFIXO_CHAVE):
        return False
    garantir_tabela(engine)
    with engine.begin() as conn:
        res = conn.execute(
            text(
                "UPDATE tb_conversor_chaves SET ultimo_uso = :agora "
                "WHERE hash_chave = :hash AND revogada_em IS NULL"
            ),
            {"hash": _hash(chave), "agora": datetime.now(timezone.utc)},
        )
    return res.rowcount > 0


def existe_ativa(engine: Engine) -> bool:
    garantir_tabela(engine)
    with engine.connect() as conn:
        return bool(conn.execute(
            text("SELECT EXISTS (SELECT 1 FROM tb_conversor_chaves WHERE revogada_em IS NULL)")
        ).scalar())
