/**
 * The administrative panel at /admin (ADR 0011). Static HTML, CSS and script served by the Worker, under the same
 * strict policy as /conta: no inline script or style, and the script only sets textContent, never HTML.
 */
const SECURITY_HEADERS: Record<string, string> = {
  "content-security-policy":
    "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'",
  "referrer-policy": "no-referrer",
  "x-content-type-options": "nosniff",
  "x-frame-options": "DENY",
  "strict-transport-security": "max-age=31536000",
  "cache-control": "no-store",
  "x-robots-tag": "noindex, nofollow"
};

export function adminAsset(pathname: string): Response | null {
  const asset = ASSETS[pathname];
  if (!asset) return null;
  return new Response(asset.body, { headers: { ...SECURITY_HEADERS, "content-type": asset.type } });
}

const HTML = `<!doctype html>
<html lang="pt-BR">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="robots" content="noindex, nofollow">
<title>Painel Deskfly</title>
<link rel="stylesheet" href="/admin/app.css">
<script src="/admin/app.js" defer></script>
</head>
<body>
<div id="toast" hidden></div>

<main id="screen-login" class="center" hidden>
  <form id="login-form" class="card narrow">
    <h1>Painel Deskfly</h1>
    <p class="muted">Acesso restrito à equipe da AJP Tech. Tudo o que é feito aqui fica registrado.</p>
    <label>E-mail<input id="login-email" type="email" autocomplete="username" required maxlength="254"></label>
    <label>Senha<input id="login-password" type="password" autocomplete="current-password" required maxlength="200"></label>
    <label>Código do app autenticador<input id="login-code" inputmode="numeric" autocomplete="one-time-code" maxlength="6" pattern="[0-9]{6}" placeholder="123456"></label>
    <button class="btn primary" type="submit">Entrar</button>
    <p id="login-message" class="message" hidden></p>
  </form>
</main>

<main id="screen-setup" class="center" hidden>
  <div class="card narrow">
    <h1>Verificação em duas etapas</h1>
    <p class="muted">Use um app autenticador no celular (Google Authenticator, Microsoft Authenticator ou outro).</p>
    <button id="setup-start" class="btn primary" type="button">Gerar a chave</button>
    <div id="setup-key" hidden>
      <p>No app do celular, toque em <strong>+</strong> e escolha <strong>Ler código QR</strong>:</p>
      <div class="qr" id="setup-qr"></div>
      <details class="small">
        <summary>Não consegue ler o código?</summary>
        <p class="muted">No app, escolha <strong>Inserir chave de configuração</strong> e digite esta chave. Conta: Deskfly. Tipo: baseada em tempo.</p>
        <p class="key" id="setup-secret"></p>
        <p class="muted">Ou, se esta página estiver aberta no próprio celular: <a id="setup-uri" href="#">abrir no app autenticador</a></p>
      </details>
      <label>Código mostrado no app<input id="setup-code" inputmode="numeric" maxlength="6" pattern="[0-9]{6}" placeholder="123456"></label>
      <button id="setup-confirm" class="btn primary" type="button">Confirmar</button>
    </div>
    <p id="setup-message" class="message" hidden></p>
  </div>
</main>

<div id="screen-panel" class="layout" hidden>
  <nav class="side">
    <div class="brand">Deskfly <span>painel</span></div>
    <button class="nav" data-view="overview">Visão geral</button>
    <button class="nav" data-view="customers">Clientes</button>
    <button class="nav" data-view="prices">Preços</button>
    <button class="nav" data-view="free">Plano Free</button>
    <button class="nav" data-view="campaigns">Anúncios</button>
    <button class="nav" data-view="audit">Registro</button>
    <div class="grow"></div>
    <p class="who" id="who"></p>
    <button class="nav" id="logout">Sair</button>
  </nav>
  <section class="content">
    <div id="view-overview" class="view">
      <h2>Visão geral</h2>
      <div class="tiles" id="tiles"></div>
    </div>

    <div id="view-customers" class="view" hidden>
      <h2>Clientes</h2>
      <form id="search-form" class="row"><input id="search" placeholder="Buscar por e-mail ou nome" maxlength="100"><button class="btn" type="submit">Buscar</button></form>
      <table class="table"><thead><tr><th>Cliente</th><th>Situação</th><th>Plano</th><th>Validade</th></tr></thead><tbody id="customer-rows"></tbody></table>
      <div id="customer" class="card" hidden>
        <div class="row between"><h3 id="c-title"></h3><button class="btn" id="c-close" type="button">Fechar</button></div>
        <p class="muted" id="c-info"></p>
        <h4>Assinatura</h4>
        <p id="c-sub"></p>
        <div class="row wrap">
          <label>Plano<select id="c-plan"><option value="monthly">Mensal</option><option value="annual">Anual</option></select></label>
          <label>Dispositivos<input id="c-devices" type="number" min="1" max="50" value="1"></label>
          <label>Válida até<input id="c-end" type="date"></label>
          <button class="btn primary" id="c-save" type="button">Salvar assinatura</button>
          <button class="btn danger" id="c-cancel" type="button">Cancelar assinatura</button>
        </div>
        <h4>PCs ocupando vaga</h4>
        <table class="table"><tbody id="c-seats"></tbody></table>
        <h4>Compras</h4>
        <table class="table"><tbody id="c-purchases"></tbody></table>
        <h4>Eventos da conta</h4>
        <table class="table"><tbody id="c-events"></tbody></table>
        <div class="row"><button class="btn danger" id="c-status" type="button"></button></div>
      </div>
    </div>

    <div id="view-prices" class="view" hidden>
      <h2>Preços</h2>
      <p class="muted">Valor de 1 dispositivo. A partir de 2, o servidor dá 3% de desconto no total. Vale para as próximas compras.</p>
      <div class="row wrap">
        <label>Mensal (R$)<input id="p-monthly" inputmode="decimal" maxlength="12"></label>
        <label>Anual (R$)<input id="p-annual" inputmode="decimal" maxlength="12"></label>
        <button class="btn primary" id="p-save" type="button">Salvar preços</button>
      </div>
    </div>

    <div id="view-free" class="view" hidden>
      <h2>Plano Free</h2>
      <p class="muted">Pausas para quem conecta sem plano pago. O aplicativo busca a regra ao abrir.</p>
      <div class="row wrap">
        <label>Minutos de sessão entre pausas<input id="f-interval" type="number" min="1" max="1440"></label>
        <label>Duração das pausas, em segundos, separadas por vírgula<input id="f-pauses" maxlength="200"></label>
        <label>Recomeçar a sequência depois de (horas sem uso)<input id="f-reset" type="number" min="1" max="720"></label>
        <button class="btn primary" id="f-save" type="button">Salvar regra</button>
      </div>
    </div>

    <div id="view-campaigns" class="view" hidden>
      <h2>Anúncios</h2>
      <p class="muted">Aparecem nas pausas do plano Free. Só texto e um botão para uma página https do site ajptech.com.br.</p>
      <table class="table"><thead><tr><th>Título</th><th>Período</th><th>Prioridade</th><th>Ativo</th></tr></thead><tbody id="campaign-rows"></tbody></table>
      <div class="card">
        <h3 id="a-heading">Novo anúncio</h3>
        <input id="a-id" type="hidden">
        <label>Título<input id="a-title" maxlength="80"></label>
        <label>Texto<textarea id="a-body" maxlength="240" rows="3"></textarea></label>
        <div class="row wrap">
          <label>Texto do botão<input id="a-button" maxlength="30"></label>
          <label>Endereço do botão<input id="a-url" maxlength="300" placeholder="https://remote.ajptech.com.br/conta"></label>
        </div>
        <div class="row wrap">
          <label>Início<input id="a-start" type="date"></label>
          <label>Fim (opcional)<input id="a-end" type="date"></label>
          <label>Prioridade<input id="a-priority" type="number" value="0" min="-1000" max="1000"></label>
          <label class="check"><input id="a-active" type="checkbox" checked> Ativo</label>
        </div>
        <div class="row"><button class="btn primary" id="a-save" type="button">Salvar anúncio</button><button class="btn" id="a-new" type="button">Novo</button></div>
      </div>
    </div>

    <div id="view-audit" class="view" hidden>
      <h2>Registro</h2>
      <p class="muted">Últimas 100 ações no painel. Não pode ser alterado nem apagado.</p>
      <table class="table"><thead><tr><th>Quando</th><th>Quem</th><th>Ação</th><th>Alvo</th><th>Detalhe</th></tr></thead><tbody id="audit-rows"></tbody></table>
    </div>
  </section>
</div>
</body>
</html>`;

const CSS = `
:root { --accent: #4f46e5; --ink: #1f2329; --muted: #5b636e; --line: #e3e5ea; --bg: #f5f6fa; --danger: #c62828; --success: #2e7d32; }
* { box-sizing: border-box; }
body { margin: 0; font: 14px/1.5 "Segoe UI", system-ui, sans-serif; color: var(--ink); background: var(--bg); }
[hidden] { display: none !important; }
h1 { font-size: 22px; margin: 0 0 6px; } h2 { margin: 0 0 14px; font-size: 20px; } h3 { margin: 0; } h4 { margin: 18px 0 6px; }
.center { min-height: 100vh; display: grid; place-items: center; padding: 20px; }
.card { background: #fff; border: 1px solid var(--line); border-radius: 14px; padding: 20px; margin-top: 16px; }
.narrow { width: min(420px, 100%); display: grid; gap: 12px; }
label { display: grid; gap: 4px; font-weight: 500; }
label.check { display: flex; align-items: center; gap: 6px; }
input, select, textarea { font: inherit; padding: 8px 10px; border: 1px solid var(--line); border-radius: 8px; background: #fff; }
.btn { font: inherit; padding: 8px 14px; border-radius: 8px; border: 1px solid var(--line); background: #fff; cursor: pointer; }
.btn.primary { background: var(--accent); border-color: var(--accent); color: #fff; font-weight: 600; }
.btn.danger { color: var(--danger); border-color: #f1c4c4; }
.btn.small { padding: 4px 10px; }
.muted { color: var(--muted); } .small { font-size: 12.5px; }
.message { margin: 0; color: var(--danger); }
.qr { display: flex; justify-content: center; margin: 4px 0 12px; }
.qr svg { width: 232px; height: 232px; background: #fff; border-radius: 8px; }
details.small summary { cursor: pointer; color: var(--accent, #4f46e5); margin-bottom: 8px; }
.key { font: 18px/1.4 Consolas, monospace; letter-spacing: 2px; background: var(--bg); padding: 10px; border-radius: 8px; word-break: break-all; }
.layout { display: grid; grid-template-columns: 210px 1fr; min-height: 100vh; }
.side { background: #1e1b4b; color: #d6d9f5; display: flex; flex-direction: column; padding: 18px 12px; gap: 4px; }
.brand { color: #fff; font-weight: 700; font-size: 17px; padding: 4px 10px 14px; } .brand span { color: #a5b4fc; font-weight: 500; }
.nav { text-align: left; background: none; border: 0; color: inherit; font: inherit; padding: 9px 10px; border-radius: 8px; cursor: pointer; }
.nav:hover, .nav.on { background: rgba(255,255,255,.1); color: #fff; }
.grow { flex: 1; } .who { font-size: 12px; padding: 0 10px; word-break: break-all; }
.content { padding: 26px 30px; overflow: auto; }
.tiles { display: grid; grid-template-columns: repeat(auto-fill, minmax(190px, 1fr)); gap: 12px; }
.tile { background: #fff; border: 1px solid var(--line); border-radius: 12px; padding: 14px 16px; }
.tile b { display: block; font-size: 24px; } .tile span { color: var(--muted); }
.row { display: flex; gap: 10px; align-items: end; margin: 10px 0; } .wrap { flex-wrap: wrap; } .between { justify-content: space-between; align-items: center; }
.row input#search { flex: 1; }
.row.wrap label:not(.check) { flex: 1 1 160px; }
.table { width: 100%; border-collapse: collapse; background: #fff; border: 1px solid var(--line); border-radius: 10px; }
.table th, .table td { text-align: left; padding: 8px 10px; border-bottom: 1px solid var(--line); vertical-align: top; }
.table th { font-size: 12.5px; color: var(--muted); font-weight: 600; }
.table tr.pick { cursor: pointer; } .table tr.pick:hover { background: #f0f1ff; }
.detail { font: 12px Consolas, monospace; color: var(--muted); word-break: break-all; max-width: 420px; }
#toast { position: fixed; top: 16px; left: 50%; transform: translateX(-50%); background: #fff; border: 1px solid var(--line); border-left: 4px solid var(--success); padding: 10px 16px; border-radius: 10px; box-shadow: 0 8px 24px rgba(0,0,0,.12); z-index: 5; }
#toast.error { border-left-color: var(--danger); }
@media (max-width: 760px) { .layout { grid-template-columns: 1fr; } .side { flex-direction: row; flex-wrap: wrap; } .grow { display: none; } }
`;

const JS = String.raw`
"use strict";
(() => {
  const byId = (id) => document.getElementById(id);
  const money = new Intl.NumberFormat("pt-BR", { style: "currency", currency: "BRL" });
  const PLAN = { monthly: "Mensal", annual: "Anual" };
  const MESSAGES = {
    invalid_credentials: "E-mail ou senha incorretos.",
    invalid_code: "Código incorreto. Confira a hora do celular e tente o próximo código.",
    totp_setup_required: "Enviamos para o seu e-mail um endereço para configurar a verificação em duas etapas.",
    rate_limited: "Muitas tentativas. Espere alguns minutos.",
    invalid_token: "Endereço inválido ou vencido. Entre de novo para receber outro.",
    signed_out: "Sua sessão terminou. Entre de novo.",
    own_account: "Você não pode desativar a sua própria conta.",
    admin_account: "A conta de um administrador não muda pelo painel.",
    conflict: "A assinatura mudou enquanto você editava. Abra o cliente de novo.",
    admin_unavailable: "Painel indisponível. Avise o responsável técnico.",
    no_subscription: "O cliente não tem assinatura ativa.",
    invalid_date: "Escolha uma validade futura.",
    invalid_price: "Preço inválido.",
    invalid_policy: "Regra inválida: intervalo de 1 minuto a 1 dia, de 1 a 20 pausas de até 3600 s.",
    invalid_campaign: "Confira os campos do anúncio: o botão precisa de texto e de um endereço https do site ajptech.com.br."
  };
  let current = null;
  let campaigns = [];

  function toast(text, error) {
    const box = byId("toast");
    box.textContent = text;
    box.className = error ? "error" : "";
    box.hidden = false;
    clearTimeout(toast.timer);
    toast.timer = setTimeout(() => { box.hidden = true; }, 4500);
  }

  async function api(path, body) {
    const response = await fetch(path, body === undefined
      ? { credentials: "same-origin" }
      : { method: "POST", credentials: "same-origin", headers: { "content-type": "application/json" }, body: JSON.stringify(body) });
    let data = {};
    try { data = await response.json(); } catch { data = {}; }
    if (!response.ok) {
      const error = new Error(MESSAGES[data.code] || "Não foi possível concluir. Tente de novo.");
      error.code = data.code;
      error.status = response.status;
      throw error;
    }
    return data;
  }

  const date = (seconds) => seconds ? new Date(seconds * 1000).toLocaleDateString("pt-BR") : "—";
  const dateTime = (seconds) => seconds ? new Date(seconds * 1000).toLocaleString("pt-BR") : "—";
  const toInputDate = (seconds) => new Date(seconds * 1000).toISOString().slice(0, 10);
  const fromInputDate = (value, endOfDay) => value ? Math.floor(new Date(value + (endOfDay ? "T23:59:59" : "T00:00:00")).getTime() / 1000) : null;
  const formatId = (id) => String(id).replace(/(\d{3})(?=\d)/g, "$1 ");

  function cell(row, text, className) {
    const td = document.createElement("td");
    td.textContent = text;
    if (className) td.className = className;
    row.appendChild(td);
    return td;
  }

  function fill(tbody, items, build, empty) {
    tbody.replaceChildren();
    if (!items.length) { const row = document.createElement("tr"); cell(row, empty || "Nada por aqui.", "muted"); tbody.appendChild(row); return; }
    for (const item of items) { const row = document.createElement("tr"); build(row, item); tbody.appendChild(row); }
  }

  function show(screen) {
    for (const id of ["screen-login", "screen-setup", "screen-panel"]) byId(id).hidden = id !== screen;
  }

  function view(name) {
    for (const element of document.querySelectorAll(".view")) element.hidden = element.id !== "view-" + name;
    for (const button of document.querySelectorAll(".nav[data-view]")) button.classList.toggle("on", button.dataset.view === name);
    const load = { overview: loadOverview, customers: () => search(byId("search").value), prices: loadSettings, free: loadSettings, campaigns: loadSettings, audit: loadAudit }[name];
    if (load) load().catch(handle);
  }

  function handle(error) {
    if (error.status === 401 && error.code === "signed_out") { show("screen-login"); return; }
    toast(error.message, true);
  }

  // ---------------------------------------------------------------- sign-in and second step
  byId("login-form").addEventListener("submit", async (event) => {
    event.preventDefault();
    const message = byId("login-message");
    message.hidden = true;
    try {
      await api("/v1/admin/login", { email: byId("login-email").value, password: byId("login-password").value, code: byId("login-code").value });
      byId("login-password").value = "";
      byId("login-code").value = "";
      await start();
    } catch (error) {
      message.textContent = error.message;
      message.hidden = false;
    }
  });

  /** Draws the QR code as SVG squares built one by one: no HTML from the server is ever inserted. */
  function drawQr(box, rows) {
    const ns = "http://www.w3.org/2000/svg";
    const quiet = 4;
    const size = rows.length + quiet * 2;
    const svg = document.createElementNS(ns, "svg");
    svg.setAttribute("viewBox", "0 0 " + size + " " + size);
    svg.setAttribute("role", "img");
    svg.setAttribute("aria-label", "Código QR para o app autenticador");
    svg.setAttribute("shape-rendering", "crispEdges");
    let path = "";
    rows.forEach((row, y) => {
      for (let x = 0; x < row.length; x++) if (row[x] === "1") path += "M" + (x + quiet) + " " + (y + quiet) + "h1v1h-1z";
    });
    const dark = document.createElementNS(ns, "path");
    dark.setAttribute("d", path);
    dark.setAttribute("fill", "#000");
    svg.appendChild(dark);
    box.replaceChildren(svg);
  }

  const setupToken = (location.hash.match(/^#configurar=([0-9a-f]{64})$/) || [])[1];
  byId("setup-start").addEventListener("click", async () => {
    try {
      const data = await api("/v1/admin/totp/start", { token: setupToken });
      byId("setup-secret").textContent = data.secret.replace(/(.{4})/g, "$1 ").trim();
      byId("setup-uri").href = data.uri;
      drawQr(byId("setup-qr"), data.qr);
      byId("setup-key").hidden = false;
      byId("setup-start").hidden = true;
    } catch (error) { byId("setup-message").textContent = error.message; byId("setup-message").hidden = false; }
  });
  byId("setup-confirm").addEventListener("click", async () => {
    try {
      await api("/v1/admin/totp/confirm", { token: setupToken, code: byId("setup-code").value });
      history.replaceState(null, "", "/admin");
      toast("Pronto. Entre com o e-mail, a senha e o código do app.");
      show("screen-login");
    } catch (error) { byId("setup-message").textContent = error.message; byId("setup-message").hidden = false; }
  });

  byId("logout").addEventListener("click", async () => {
    try { await api("/v1/admin/logout", {}); } catch { /* the session ends anyway */ }
    show("screen-login");
  });
  for (const button of document.querySelectorAll(".nav[data-view]")) button.addEventListener("click", () => view(button.dataset.view));

  // ---------------------------------------------------------------- overview
  async function loadOverview() {
    const data = await api("/v1/admin/overview");
    const tiles = [
      [data.customers, "contas"], [data.verifiedCustomers, "contas confirmadas"], [data.activeSubscriptions, "assinaturas ativas"],
      [data.seatsInUse + " de " + data.seatsSold, "vagas em uso"], [money.format((data.revenue30Cents || 0) / 100), "vendas em 30 dias"],
      [data.sales30, "pagamentos em 30 dias"], [data.devicesSeen7, "PCs ativos em 7 dias"]
    ];
    const box = byId("tiles");
    box.replaceChildren();
    for (const [value, label] of tiles) {
      const tile = document.createElement("div");
      tile.className = "tile";
      const b = document.createElement("b"); b.textContent = String(value ?? 0);
      const span = document.createElement("span"); span.textContent = label;
      tile.append(b, span);
      box.appendChild(tile);
    }
  }

  // ---------------------------------------------------------------- customers
  byId("search-form").addEventListener("submit", (event) => { event.preventDefault(); search(byId("search").value).catch(handle); });
  async function search(query) {
    const data = await api("/v1/admin/customers?q=" + encodeURIComponent(query || ""));
    fill(byId("customer-rows"), data.customers, (row, item) => {
      row.className = "pick";
      cell(row, item.name + " · " + item.email);
      cell(row, item.status === "disabled" ? "Desativada" : item.verified ? "Ativa" : "E-mail não confirmado");
      cell(row, item.plan ? PLAN[item.plan] + ", " + item.devices + (item.devices > 1 ? " PCs" : " PC") : "Free");
      cell(row, item.plan ? date(item.periodEnd) : "—");
      row.addEventListener("click", () => openCustomer(item.id).catch(handle));
    }, "Nenhum cliente encontrado.");
  }

  async function openCustomer(id) {
    const data = await api("/v1/admin/customer?id=" + encodeURIComponent(id));
    current = data.customer;
    byId("customer").hidden = false;
    byId("c-title").textContent = current.name + " · " + current.email;
    byId("c-info").textContent = "Conta criada em " + date(current.createdAt) + ". " + (current.emailVerifiedAt ? "E-mail confirmado." : "E-mail não confirmado.")
      + (current.lockedUntil && current.lockedUntil * 1000 > Date.now() ? " Entrada bloqueada por senhas erradas até " + dateTime(current.lockedUntil) + "." : "");
    const sub = data.subscription;
    byId("c-sub").textContent = sub ? PLAN[sub.plan] + ", " + sub.devices + (sub.devices > 1 ? " dispositivos" : " dispositivo") + ", válida até " + date(sub.periodEnd) + (sub.reference ? " (" + sub.reference + ")" : "") : "Plano Free, sem assinatura.";
    byId("c-plan").value = sub ? sub.plan : "annual";
    byId("c-devices").value = sub ? sub.devices : 1;
    byId("c-end").value = toInputDate(sub ? sub.periodEnd : Math.floor(Date.now() / 1000) + 365 * 86400);
    byId("c-cancel").hidden = !sub;
    fill(byId("c-seats"), data.seats, (row, seat) => {
      cell(row, formatId(seat.deviceId));
      cell(row, "Usado em " + dateTime(seat.lastSeenAt));
      const td = cell(row, "");
      const button = document.createElement("button");
      button.className = "btn small";
      button.textContent = "Liberar vaga";
      button.addEventListener("click", () => change("/v1/admin/customer/release-device", { customerId: current.id, deviceId: seat.deviceId }, "Vaga liberada."));
      td.appendChild(button);
    }, "Nenhum PC ocupando vaga.");
    fill(byId("c-purchases"), data.purchases, (row, item) => {
      cell(row, "#" + item.number.toUpperCase());
      cell(row, (item.kind === "upgrade" ? "Upgrade para " : "") + PLAN[item.plan] + ", " + item.devices + " PC");
      cell(row, money.format(item.amountCents / 100) + (item.liveMode ? "" : " (teste)"));
      cell(row, { paid: "Pago em " + date(item.paidAt), created: "Aguardando", canceled: "Cancelada", expired: "Vencida", refunded: "Reembolsada" }[item.status] || item.status);
    }, "Nenhuma compra.");
    fill(byId("c-events"), data.events, (row, item) => {
      cell(row, dateTime(item.occurredAt)); cell(row, item.action); cell(row, item.result); cell(row, item.network || "");
    }, "Nenhum evento.");
    byId("c-status").textContent = current.status === "disabled" ? "Reativar conta" : "Desativar conta";
  }

  async function change(path, body, done) {
    try {
      await api(path, body);
      toast(done);
      if (current) await openCustomer(current.id);
    } catch (error) { handle(error); }
  }

  byId("c-close").addEventListener("click", () => { byId("customer").hidden = true; current = null; });
  byId("c-save").addEventListener("click", () => change("/v1/admin/customer/subscription", {
    customerId: current.id, plan: byId("c-plan").value, devices: Number(byId("c-devices").value), periodEnd: fromInputDate(byId("c-end").value, true)
  }, "Assinatura salva."));
  byId("c-cancel").addEventListener("click", () => {
    if (confirm("Cancelar a assinatura deste cliente? Ele volta ao plano Free.")) change("/v1/admin/customer/subscription", { customerId: current.id, cancel: true }, "Assinatura cancelada.");
  });
  byId("c-status").addEventListener("click", () => {
    const disable = current.status !== "disabled";
    if (!disable || confirm("Desativar a conta? O cliente sai da página e de todos os PCs, e não consegue entrar até ser reativado.")) {
      change("/v1/admin/customer/status", { customerId: current.id, status: disable ? "disabled" : "active" }, disable ? "Conta desativada." : "Conta reativada.");
    }
  });

  // ---------------------------------------------------------------- prices, Free and ads
  async function loadSettings() {
    const data = await api("/v1/admin/settings");
    const price = (id) => (data.plans.find((plan) => plan.id === id) || {}).priceCents || 0;
    byId("p-monthly").value = (price("monthly") / 100).toFixed(2).replace(".", ",");
    byId("p-annual").value = (price("annual") / 100).toFixed(2).replace(".", ",");
    byId("f-interval").value = Math.round(data.freePolicy.intervalSeconds / 60);
    byId("f-pauses").value = data.freePolicy.pauseSeconds.join(", ");
    byId("f-reset").value = data.freePolicy.resetAfterIdleHours;
    campaigns = data.campaigns;
    fill(byId("campaign-rows"), campaigns, (row, item) => {
      row.className = "pick";
      cell(row, item.title);
      cell(row, date(item.startsAt) + " a " + (item.endsAt ? date(item.endsAt) : "sem fim"));
      cell(row, String(item.priority));
      cell(row, item.active ? "Sim" : "Não");
      row.addEventListener("click", () => editCampaign(item));
    }, "Nenhum anúncio.");
    if (!byId("a-id").value && !byId("a-start").value) editCampaign(null);
  }

  const cents = (text) => Math.round(Number(String(text).trim().replace(/\./g, "").replace(",", ".")) * 100);
  byId("p-save").addEventListener("click", async () => {
    const monthly = cents(byId("p-monthly").value);
    const annual = cents(byId("p-annual").value);
    if (!confirm("Mudar os preços para " + money.format(monthly / 100) + " por mês e " + money.format(annual / 100) + " por ano?")) return;
    try { await api("/v1/admin/plans", { monthly, annual }); toast("Preços salvos."); await loadSettings(); } catch (error) { handle(error); }
  });

  byId("f-save").addEventListener("click", async () => {
    const pauseSeconds = byId("f-pauses").value.split(/[,;\s]+/).filter(Boolean).map(Number);
    try {
      await api("/v1/admin/free-policy", { intervalSeconds: Number(byId("f-interval").value) * 60, pauseSeconds, resetAfterIdleHours: Number(byId("f-reset").value) });
      toast("Regra do Free salva.");
      await loadSettings();
    } catch (error) { handle(error); }
  });

  function editCampaign(item) {
    byId("a-heading").textContent = item ? "Editar anúncio" : "Novo anúncio";
    byId("a-id").value = item ? item.id : "";
    byId("a-title").value = item ? item.title : "";
    byId("a-body").value = item ? item.body : "";
    byId("a-button").value = item && item.buttonText ? item.buttonText : "";
    byId("a-url").value = item && item.targetUrl ? item.targetUrl : "";
    byId("a-start").value = toInputDate(item ? item.startsAt : Math.floor(Date.now() / 1000));
    byId("a-end").value = item && item.endsAt ? toInputDate(item.endsAt) : "";
    byId("a-priority").value = item ? item.priority : 0;
    byId("a-active").checked = item ? item.active === 1 : true;
  }
  byId("a-new").addEventListener("click", () => editCampaign(null));
  byId("a-save").addEventListener("click", async () => {
    try {
      await api("/v1/admin/campaign", {
        id: byId("a-id").value, title: byId("a-title").value, body: byId("a-body").value,
        buttonText: byId("a-button").value, targetUrl: byId("a-url").value,
        startsAt: fromInputDate(byId("a-start").value, false), endsAt: fromInputDate(byId("a-end").value, true),
        priority: Number(byId("a-priority").value), active: byId("a-active").checked
      });
      toast("Anúncio salvo.");
      editCampaign(null);
      await loadSettings();
    } catch (error) { handle(error); }
  });

  // ---------------------------------------------------------------- audit
  async function loadAudit() {
    const data = await api("/v1/admin/audit");
    fill(byId("audit-rows"), data.entries, (row, item) => {
      cell(row, dateTime(item.occurredAt)); cell(row, item.admin || "—"); cell(row, item.action); cell(row, item.target || "");
      cell(row, (item.beforeValue ? "antes " + item.beforeValue + " " : "") + (item.afterValue ? "depois " + item.afterValue : ""), "detail");
    }, "Nenhuma ação registrada.");
  }

  async function start() {
    if (setupToken) { show("screen-setup"); return; }
    try {
      const me = await api("/v1/admin/me");
      byId("who").textContent = me.email;
      show("screen-panel");
      view("overview");
    } catch (error) {
      show("screen-login");
      if (error.code !== "signed_out") toast(error.message, true);
    }
  }
  start();
})();
`;

const ASSETS: Record<string, { body: string; type: string }> = {
  "/admin": { body: HTML, type: "text/html; charset=utf-8" },
  "/admin/": { body: HTML, type: "text/html; charset=utf-8" },
  "/admin/app.css": { body: CSS, type: "text/css; charset=utf-8" },
  "/admin/app.js": { body: JS, type: "text/javascript; charset=utf-8" }
};
