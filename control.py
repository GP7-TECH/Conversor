#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
control.py — API de controle mínima do Conversor (para o painel do app_gp7).

Sobe ao lado do watchdog (`conversor_db.py`), como serviço à parte:

    uvicorn control:app --host 0.0.0.0 --port 8000

Autenticação
    POST /ingest   Bearer com uma chave criada no painel (tb_conversor_chaves) ou,
                   por compatibilidade, o valor de CONVERSOR_API_KEY.
    /admin/*, /status, /anomalias, /rescan
                   Bearer com CONVERSOR_ADMIN_TOKEN (sem ele, 503).

Endpoints
    GET    /health
    GET    /painel                  painel web: URL de gravação e chaves de acesso
    GET    /admin/info              URL pública de gravação e contagem de chaves
    GET    /admin/chaves            lista as chaves (sem o valor)
    POST   /admin/chaves            cria uma chave {"nome": "..."}; o valor volta UMA vez
    DELETE /admin/chaves/{id}       revoga a chave
    GET    /status                  pasta monitorada + últimas cargas (tb_controle_arquivos)
    GET    /anomalias?limit=N       últimas anomalias (tb_log_anomalias)
    POST   /rescan                  reprocessa a PASTA_MONITORADA numa thread (1 por vez)
    POST   /ingest                  recebe arquivo JSON + Bearer e grava pelo pipeline atual
    GET    /verificar               confere a chave (Bearer) sem gravar nada
    GET    /modelo-pastas           zip com as pastas, LEIA-ME e modelos que o app monitora (Bearer)
    GET    /tabelas                 tabelas geradas e os arquivos de cada uma (Bearer)
"""
from __future__ import annotations

import base64
import binascii
import hmac
import logging
import os
import re
import tempfile
import threading
from datetime import datetime, timezone
from pathlib import Path

from fastapi import Depends, FastAPI, Header, HTTPException, Request
from fastapi.responses import FileResponse, RedirectResponse, Response
from fastapi.staticfiles import StaticFiles
from pydantic import BaseModel, Field
from sqlalchemy import create_engine, text

import chaves
import conversor_db as C
import modelo_pastas

app = FastAPI(title="Conversor GP7", version="1.1.0", docs_url=None, redoc_url=None)

_PAINEL_DIR = Path(__file__).resolve().parent / "painel"
app.mount("/painel/static", StaticFiles(directory=_PAINEL_DIR / "static"), name="painel-static")

_engine = create_engine(C.DB_URI, pool_pre_ping=True)
_logger = logging.getLogger(__name__)

_lock = threading.Lock()
_state = {
    "running": False,
    "ingest_running": False,
    "iniciado_em": None,
    "ultimo_resultado": None,
}
_MAX_UPLOAD_BYTES = 50 * 1024 * 1024


def _preparar_banco():
    """Na subida: tabelas de controle, SMALLINT travado -> INTEGER e leitura das t_* para os
    CONVERSOR_LEITORES (ver conversor_db.DatabaseManager). Sem isso, só aconteceria no próximo envio.
    Em segundo plano e sem derrubar nada: banco fora do ar não impede o serviço de subir."""
    try:
        C.DatabaseManager(C.DB_URI).engine.dispose()
        _logger.info("Banco preparado (controle, tipos e leitura das tabelas).")
    except Exception as exc:
        _logger.warning("Não deu para preparar o banco na subida: %s", str(exc).splitlines()[0] if str(exc) else exc)


@app.on_event("startup")
def _ao_subir():
    threading.Thread(target=_preparar_banco, name="preparar-banco", daemon=True).start()


class NovaChave(BaseModel):
    nome: str = Field(min_length=1, max_length=80)


def _bearer(authorization: str | None) -> str:
    scheme, _, valor = (authorization or "").partition(" ")
    return valor.strip() if scheme.lower() == "bearer" else ""


def _iguais(a: str, b: str) -> bool:
    return hmac.compare_digest(a.encode("utf-8"), b.encode("utf-8"))


def exigir_admin(authorization: str | None = Header(default=None)) -> None:
    token = os.getenv("CONVERSOR_ADMIN_TOKEN", "").strip()
    if not token:
        raise HTTPException(
            status_code=503,
            detail="O painel não está configurado: defina CONVERSOR_ADMIN_TOKEN no serviço.",
        )
    fornecido = _bearer(authorization)
    if not fornecido or not _iguais(fornecido, token):
        raise HTTPException(status_code=401, detail="Token de administrador inválido.")


def _autorizar_ingest(authorization: str | None) -> None:
    fornecida = _bearer(authorization)
    legada = os.getenv("CONVERSOR_API_KEY", "").strip()
    if legada and fornecida and _iguais(fornecida, legada):
        return
    try:
        if fornecida and chaves.validar(_engine, fornecida):
            return
        ha_chave = bool(legada) or chaves.existe_ativa(_engine)
    except Exception:
        _logger.exception("Falha ao validar a chave de acesso no banco.")
        raise HTTPException(
            status_code=503, detail="Não foi possível validar a chave agora. Tente novamente."
        ) from None
    if not ha_chave:
        raise HTTPException(
            status_code=503,
            detail="Nenhuma chave de acesso ativa. Crie uma no painel do Conversor.",
        )
    raise HTTPException(status_code=401, detail="Chave de acesso inválida ou revogada.")


def _url_base(request: Request) -> str:
    publica = os.getenv("CONVERSOR_PUBLIC_URL", "").strip().rstrip("/")
    return publica or str(request.base_url).rstrip("/")


@app.get("/", include_in_schema=False)
def raiz():
    return RedirectResponse("/painel")


@app.get("/painel", include_in_schema=False)
def painel():
    return FileResponse(_PAINEL_DIR / "index.html", headers={"Cache-Control": "no-store"})


@app.get("/admin/info", dependencies=[Depends(exigir_admin)])
def admin_info(request: Request):
    base = _url_base(request)
    try:
        ativas = sum(1 for c in chaves.listar(_engine) if c["ativa"])
    except Exception:
        _logger.exception("Falha ao contar as chaves.")
        raise HTTPException(status_code=503, detail="Banco de dados indisponível.") from None
    return {
        "url_base": base,
        "url_ingest": f"{base}/ingest",
        "chaves_ativas": ativas,
        "chave_legada": bool(os.getenv("CONVERSOR_API_KEY", "").strip()),
    }


@app.get("/admin/chaves", dependencies=[Depends(exigir_admin)])
def admin_listar_chaves():
    try:
        return {"chaves": chaves.listar(_engine)}
    except Exception:
        _logger.exception("Falha ao listar as chaves.")
        raise HTTPException(status_code=503, detail="Banco de dados indisponível.") from None


@app.post("/admin/chaves", status_code=201, dependencies=[Depends(exigir_admin)])
def admin_criar_chave(payload: NovaChave):
    nome = " ".join(payload.nome.split())
    if not nome:
        raise HTTPException(status_code=422, detail="Informe um nome para a chave.")
    try:
        registro, chave = chaves.criar(_engine, nome)
    except Exception:
        _logger.exception("Falha ao criar a chave.")
        raise HTTPException(status_code=503, detail="Banco de dados indisponível.") from None
    return {"chave": chave, "registro": registro}


@app.delete("/admin/chaves/{chave_id}", dependencies=[Depends(exigir_admin)])
def admin_revogar_chave(chave_id: int):
    try:
        revogada = chaves.revogar(_engine, chave_id)
    except Exception:
        _logger.exception("Falha ao revogar a chave.")
        raise HTTPException(status_code=503, detail="Banco de dados indisponível.") from None
    if not revogada:
        raise HTTPException(status_code=404, detail="Chave não encontrada ou já revogada.")
    return {"ok": True}


@app.get("/verificar")
def verificar_chave(authorization: str | None = Header(default=None)):
    """Usado pelo app desktop ao salvar a conexão: confirma URL e chave sem enviar arquivo."""
    _autorizar_ingest(authorization)
    return {"ok": True}


@app.get("/modelo-pastas")
def baixar_modelo_pastas(authorization: str | None = Header(default=None)):
    """Zip com a estrutura de pastas que o app monitora: uma pasta por tabela, LEIA-ME e modelo de cada
    arquivo, com as colunas atuais do banco (modelo_pastas.py). Mesma chave do /ingest."""
    _autorizar_ingest(authorization)
    try:
        conteudo = modelo_pastas.gerar_zip(_engine)
    except Exception:
        _logger.exception("Falha ao gerar o modelo de pastas.")
        raise HTTPException(status_code=500, detail="Não foi possível gerar o modelo de pastas agora.") from None
    return Response(conteudo, media_type="application/zip",
                    headers={"Content-Disposition": 'attachment; filename="modelo-pastas-gp7.zip"'})


def _sem_caminhos(mensagem: str | None) -> str | None:
    """Mensagem de erro sem caminhos internos do servidor (uploads temporários em /tmp)."""
    if not mensagem:
        return None
    texto = re.sub(r"\s*\(/tmp/[^)]*\)", "", str(mensagem))
    texto = re.sub(r"/tmp/\S+", "", texto)
    return " ".join(texto.split())[:300] or None


def _iso(valor) -> str | None:
    return valor.isoformat() if hasattr(valor, "isoformat") else (str(valor) if valor else None)


@app.get("/tabelas")
def tabelas_geradas(authorization: str | None = Header(default=None)):
    """Tabelas que o Conversor gerou (tb_controle_arquivos), com os arquivos de cada uma. Mesma chave do /ingest:
    é o que a aba "Tabelas geradas" do app desktop mostra."""
    _autorizar_ingest(authorization)
    try:
        with _engine.connect() as conn:
            rows = conn.execute(text(
                "SELECT tabela_destino, nome_arquivo, status, linhas_processadas, data_processamento, mensagem_erro "
                # Substituído = um arquivo mais novo tomou o lugar dele na tabela (não é erro nem carga atual).
                "FROM tb_controle_arquivos WHERE tabela_destino IS NOT NULL "
                "AND coalesce(status, '') <> 'SUBSTITUIDO'"
            )).mappings().all()
    except Exception:
        _logger.exception("Falha ao listar as tabelas geradas.")
        raise HTTPException(status_code=503, detail="Banco de dados indisponível.") from None

    por_tabela: dict[str, list[dict]] = {}
    for r in rows:
        por_tabela.setdefault(r["tabela_destino"], []).append({
            "nome_arquivo": r["nome_arquivo"],
            "status": r["status"],
            "ok": (r["status"] or "").upper().startswith("SUCESSO"),
            "linhas": r["linhas_processadas"] or 0,
            "data": _iso(r["data_processamento"]),
            "erro": _sem_caminhos(r["mensagem_erro"]),
        })

    saida = []
    for tabela, arquivos in por_tabela.items():
        arquivos.sort(key=lambda a: a["data"] or "", reverse=True)
        ok = [a for a in arquivos if a["ok"]]
        saida.append({
            "tabela": tabela,
            "arquivos": len(arquivos),
            "arquivos_ok": len(ok),
            "arquivos_erro": len(arquivos) - len(ok),
            "linhas": sum(a["linhas"] for a in ok),
            "ultima_carga": arquivos[0]["data"],
            "ultimo_ok": arquivos[0]["ok"],
            "lista": arquivos,
        })
    saida.sort(key=lambda t: t["ultima_carga"] or "", reverse=True)
    return {"tabelas": saida}


class IngestRequest(BaseModel):
    nome_arquivo: str = Field(min_length=1, max_length=255)
    pasta_destino: str = Field(min_length=1, max_length=100)
    conteudo_base64: str = Field(min_length=1, max_length=70_000_000)


@app.get("/health")
def health():
    return {"ok": True}


def _contar_arquivos() -> int:
    n = 0
    try:
        for _root, _dirs, files in os.walk(C.PASTA_MONITORADA):
            n += sum(1 for f in files if f.lower().endswith(C.EXTENSOES_SUPORTADAS))
    except OSError:
        pass
    return n


@app.get("/status", dependencies=[Depends(exigir_admin)])
def status():
    cargas, resumo = [], {"ok": 0, "erro": 0, "total": 0}
    try:
        with _engine.connect() as conn:
            rows = conn.execute(text(
                "SELECT nome_arquivo, tabela_destino, status, linhas_processadas, "
                "linhas_ignoradas, colunas_removidas, tempo_processamento_segundos, "
                "data_processamento, mensagem_erro "
                "FROM tb_controle_arquivos ORDER BY data_processamento DESC NULLS LAST LIMIT 40"
            )).mappings().all()
            for r in rows:
                cargas.append({
                    "nome_arquivo": r["nome_arquivo"],
                    "tabela_destino": r["tabela_destino"],
                    "status": r["status"],
                    "linhas_processadas": r["linhas_processadas"],
                    "linhas_ignoradas": r["linhas_ignoradas"],
                    "colunas_removidas": r["colunas_removidas"],
                    "tempo_s": r["tempo_processamento_segundos"],
                    "data_processamento": r["data_processamento"].isoformat()
                    if r["data_processamento"] else None,
                    "mensagem_erro": r["mensagem_erro"],
                })
            tot = conn.execute(text(
                "SELECT status, count(*) FROM tb_controle_arquivos GROUP BY status"
            )).all()
            for st, c in tot:
                resumo["total"] += c
                key = "ok" if (st or "").upper().startswith("SUCESSO") else "erro"
                resumo[key] += c
    except Exception:
        cargas = []

    return {
        "running": _state["running"],
        "ingest_running": _state["ingest_running"],
        "iniciado_em": _state["iniciado_em"],
        "ultimo_resultado": _state["ultimo_resultado"],
        "pasta": C.PASTA_MONITORADA,
        "arquivos_na_pasta": _contar_arquivos(),
        "agora": datetime.now(timezone.utc).isoformat(),
        "resumo": resumo,
        "cargas": cargas,
    }


def _motivo_falha(mensagem: str | None, caminho: Path) -> str:
    """Motivo da falha para o usuário do app, sem caminhos internos do servidor."""
    if not mensagem:
        return ""
    texto = str(mensagem).replace(str(caminho), caminho.name).replace(str(caminho.parent), "")
    texto = re.sub(r"\s*\(/tmp/[^)]*\)", "", texto)
    texto = re.sub(r"/tmp/\S+", "", texto)
    texto = " ".join(texto.split())
    return texto[:300]


@app.post("/ingest")
def ingest(
    payload: IngestRequest,
    authorization: str | None = Header(default=None),
):
    _autorizar_ingest(authorization)

    nome_arquivo = payload.nome_arquivo.strip()
    if (
        not nome_arquivo
        or os.path.basename(nome_arquivo) != nome_arquivo
        or "/" in nome_arquivo
        or "\\" in nome_arquivo
        or Path(nome_arquivo).suffix.lower() not in C.EXTENSOES_SUPORTADAS
    ):
        raise HTTPException(status_code=422, detail="Nome ou formato de arquivo inválido.")

    pasta_destino = re.sub(r"[^\w.-]", "_", payload.pasta_destino.strip()).strip("._")
    if not pasta_destino:
        raise HTTPException(status_code=422, detail="Informe uma pasta/tabela de destino válida.")

    if len(payload.conteudo_base64) > ((_MAX_UPLOAD_BYTES + 2) // 3) * 4:
        raise HTTPException(status_code=413, detail="O arquivo excede o limite de 50 MB.")
    try:
        conteudo = base64.b64decode(payload.conteudo_base64, validate=True)
    except (binascii.Error, ValueError):
        raise HTTPException(status_code=422, detail="O conteúdo enviado não é Base64 válido.") from None
    if not conteudo or len(conteudo) > _MAX_UPLOAD_BYTES:
        raise HTTPException(status_code=413, detail="O arquivo está vazio ou excede o limite de 50 MB.")

    with _lock:
        if _state["running"] or _state["ingest_running"]:
            raise HTTPException(status_code=409, detail="Já existe uma gravação em andamento.")
        _state["ingest_running"] = True

    db = None
    caminho = Path(tempfile.gettempdir()) / "conversor_api_uploads" / pasta_destino / nome_arquivo
    try:
        caminho.parent.mkdir(parents=True, exist_ok=True)
        caminho.write_bytes(conteudo)
        os.utime(caminho, None)

        db = C.DatabaseManager(C.DB_URI)
        C.IngestionEngine(db).processar_arquivo(str(caminho))
        caminho_absoluto = os.path.abspath(caminho)
        with db.engine.connect() as conn:
            registro = conn.execute(
                text(
                    "SELECT tabela_destino, status, linhas_processadas, mensagem_erro "
                    "FROM tb_controle_arquivos WHERE caminho_arquivo = :caminho"
                ),
                {"caminho": caminho_absoluto},
            ).mappings().first()

        if not registro or not (registro["status"] or "").upper().startswith("SUCESSO"):
            motivo = _motivo_falha(registro["mensagem_erro"] if registro else None, caminho)
            raise HTTPException(
                status_code=422,
                detail=f"O arquivo não foi gravado: {motivo}" if motivo
                else "O arquivo não foi gravado. Consulte os logs do serviço Conversor.",
            )
        return {
            "ok": True,
            "nome_arquivo": nome_arquivo,
            "tabela_destino": registro["tabela_destino"],
            "linhas_processadas": registro["linhas_processadas"],
        }
    except HTTPException:
        raise
    except Exception:
        _logger.exception("Falha ao receber ou gravar arquivo pela API.")
        raise HTTPException(
            status_code=500,
            detail="Falha ao gravar o arquivo. Consulte os logs do serviço Conversor.",
        ) from None
    finally:
        if db is not None:
            db.engine.dispose()
        # O resultado já está em tb_controle_arquivos: a cópia temporária não é mais usada.
        try:
            caminho.unlink(missing_ok=True)
        except OSError:
            _logger.warning("Não foi possível apagar o upload temporário %s", caminho)
        with _lock:
            _state["ingest_running"] = False


@app.get("/anomalias", dependencies=[Depends(exigir_admin)])
def anomalias(limit: int = 50):
    limit = max(1, min(limit, 500))
    out = []
    try:
        with _engine.connect() as conn:
            rows = conn.execute(text(
                "SELECT caminho_arquivo, linha_arquivo, coluna, valor_problematico, "
                "tipo_esperado, acao, motivo_rejeicao "
                "FROM tb_log_anomalias ORDER BY id DESC LIMIT :lim"
            ), {"lim": limit}).mappings().all()
            out = [dict(r) for r in rows]
    except Exception:
        out = []
    return {"anomalias": out}


def _rescan_bg():
    resultado = {"arquivos": 0, "erro": None}
    try:
        db = C.DatabaseManager(C.DB_URI)
        engine = C.IngestionEngine(db)
        n = 0
        for root, _dirs, files in os.walk(C.PASTA_MONITORADA):
            for f in files:
                if f.lower().endswith(C.EXTENSOES_SUPORTADAS):
                    engine.processar_arquivo(os.path.join(root, f))
                    n += 1
        resultado["arquivos"] = n
    except Exception as exc:
        resultado["erro"] = f"{type(exc).__name__}: {exc}"
    finally:
        _state["running"] = False
        _state["ultimo_resultado"] = {"fim": datetime.now(timezone.utc).isoformat(), **resultado}


@app.post("/rescan", dependencies=[Depends(exigir_admin)])
def rescan():
    with _lock:
        if _state["running"] or _state["ingest_running"]:
            return {"started": False, "running": True, "iniciado_em": _state["iniciado_em"]}
        _state["running"] = True
        _state["iniciado_em"] = datetime.now(timezone.utc).isoformat()
    threading.Thread(target=_rescan_bg, daemon=True).start()
    return {"started": True, "iniciado_em": _state["iniciado_em"]}
