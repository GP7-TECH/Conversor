// Painel do Conversor: URL de gravação e chaves de acesso.
// O token de administrador fica só na sessão desta aba (sessionStorage).
(() => {
  "use strict";
  const CHAVE_SESSAO = "conversor.admin_token";
  const $ = (id) => document.getElementById(id);
  const fmt = new Intl.DateTimeFormat("pt-BR", { dateStyle: "short", timeStyle: "short" });

  let token = sessionStorage.getItem(CHAVE_SESSAO) || "";

  async function api(caminho, opcoes = {}) {
    const resp = await fetch(caminho, {
      ...opcoes,
      headers: { "Authorization": `Bearer ${token}`, "Content-Type": "application/json", ...(opcoes.headers || {}) },
    });
    let corpo = null;
    try { corpo = await resp.json(); } catch { /* resposta sem JSON */ }
    if (!resp.ok) {
      const erro = new Error((corpo && typeof corpo.detail === "string") ? corpo.detail : `Erro ${resp.status}`);
      erro.status = resp.status;
      throw erro;
    }
    return corpo;
  }

  function mostrar(tela) {
    $("tela-login").hidden = tela !== "login";
    $("tela-painel").hidden = tela !== "painel";
  }

  function mensagem(el, texto, tipo) {
    el.textContent = texto;
    el.className = `msg${tipo ? " msg-" + tipo : ""}`;
    el.hidden = !texto;
  }

  function data(valor) {
    return valor ? fmt.format(new Date(valor)) : "—";
  }

  function sair(motivo) {
    token = "";
    sessionStorage.removeItem(CHAVE_SESSAO);
    mostrar("login");
    mensagem($("erro-login"), motivo || "", motivo ? "erro" : "");
    $("token").value = "";
    $("token").focus();
  }

  async function carregarInfo() {
    const info = await api("/admin/info");
    $("url-ingest").textContent = info.url_ingest;
    $("aviso-http").hidden = !/^http:\/\//i.test(info.url_ingest)
      || /^http:\/\/(localhost|127\.0\.0\.1)(:|\/)/i.test(info.url_ingest);
    const status = $("status-api");
    status.textContent = "serviço no ar";
    status.className = "pill pill-ok";
  }

  function linhaChave(c) {
    const tr = document.createElement("tr");
    if (!c.ativa) tr.className = "revogada";
    const celulas = [c.nome, null, data(c.criada_em), data(c.ultimo_uso), null, null];
    celulas.forEach((texto, i) => {
      const td = document.createElement("td");
      if (i === 1) {
        const code = document.createElement("code");
        code.textContent = `${c.prefixo}…`;
        td.appendChild(code);
      } else if (i === 4) {
        const pill = document.createElement("span");
        pill.className = c.ativa ? "pill pill-ok" : "pill pill-erro";
        pill.textContent = c.ativa ? "Ativa" : `Revogada em ${data(c.revogada_em)}`;
        td.appendChild(pill);
      } else if (i === 5) {
        td.className = "acao";
        if (c.ativa) {
          const btn = document.createElement("button");
          btn.type = "button";
          btn.className = "btn btn-danger";
          btn.textContent = "Revogar";
          btn.addEventListener("click", () => revogar(c, btn));
          td.appendChild(btn);
        }
      } else {
        td.textContent = texto;
      }
      tr.appendChild(td);
    });
    return tr;
  }

  async function carregarChaves() {
    const { chaves } = await api("/admin/chaves");
    const corpo = $("lista-chaves");
    corpo.replaceChildren();
    if (!chaves.length) {
      const tr = document.createElement("tr");
      const td = document.createElement("td");
      td.colSpan = 6;
      td.className = "vazio";
      td.textContent = "Nenhuma chave criada ainda.";
      tr.appendChild(td);
      corpo.appendChild(tr);
    } else {
      chaves.forEach((c) => corpo.appendChild(linhaChave(c)));
    }
    const ativas = chaves.filter((c) => c.ativa).length;
    $("contagem").textContent = `${ativas} ${ativas === 1 ? "ativa" : "ativas"}`;
  }

  async function revogar(c, btn) {
    if (!confirm(`Revogar a chave "${c.nome}"? O app que usa essa chave para de gravar imediatamente.`)) return;
    btn.disabled = true;
    try {
      await api(`/admin/chaves/${c.id}`, { method: "DELETE" });
      mensagem($("msg-chaves"), `Chave "${c.nome}" revogada.`, "ok");
      $("nova-chave").hidden = true;
      await carregarChaves();
    } catch (e) {
      if (e.status === 401) return sair("Sessão expirada. Entre novamente.");
      mensagem($("msg-chaves"), e.message, "erro");
      btn.disabled = false;
    }
  }

  async function abrirPainel() {
    mostrar("painel");
    try {
      await Promise.all([carregarInfo(), carregarChaves()]);
    } catch (e) {
      if (e.status === 401) return sair("Token inválido.");
      const status = $("status-api");
      status.textContent = "com problema";
      status.className = "pill pill-erro";
      mensagem($("msg-chaves"), e.message, "erro");
    }
  }

  $("form-login").addEventListener("submit", async (ev) => {
    ev.preventDefault();
    token = $("token").value.trim();
    const btn = ev.submitter;
    if (btn) btn.disabled = true;
    try {
      await api("/admin/info");
      sessionStorage.setItem(CHAVE_SESSAO, token);
      mensagem($("erro-login"), "", "");
      await abrirPainel();
    } catch (e) {
      token = "";
      mensagem($("erro-login"), e.status === 401 ? "Token inválido." : e.message, "erro");
    } finally {
      if (btn) btn.disabled = false;
    }
  });

  $("form-chave").addEventListener("submit", async (ev) => {
    ev.preventDefault();
    const nome = $("nome-chave").value.trim();
    if (!nome) return;
    const btn = ev.submitter;
    if (btn) btn.disabled = true;
    try {
      const { chave, registro } = await api("/admin/chaves", { method: "POST", body: JSON.stringify({ nome }) });
      $("valor-chave").textContent = chave;
      $("nova-chave").hidden = false;
      $("nome-chave").value = "";
      mensagem($("msg-chaves"), `Chave "${registro.nome}" criada.`, "ok");
      await carregarChaves();
    } catch (e) {
      if (e.status === 401) return sair("Sessão expirada. Entre novamente.");
      mensagem($("msg-chaves"), e.message, "erro");
    } finally {
      if (btn) btn.disabled = false;
    }
  });

  document.addEventListener("click", async (ev) => {
    const alvo = ev.target.closest("[data-copiar]");
    if (!alvo) return;
    const texto = $(alvo.dataset.copiar).textContent;
    try {
      await navigator.clipboard.writeText(texto);
      const original = alvo.textContent;
      alvo.textContent = "Copiado";
      setTimeout(() => { alvo.textContent = original; }, 1500);
    } catch {
      window.getSelection().selectAllChildren($(alvo.dataset.copiar));
    }
  });

  $("btn-sair").addEventListener("click", () => sair());

  if (token) abrirPainel(); else sair();
})();
