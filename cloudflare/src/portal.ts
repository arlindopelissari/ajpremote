/**
 * The customer page at /conta (ADR 0008, ADR 0009): sign in with e-mail and password, see the subscription and
 * buy or renew it through Mercado Pago. Static HTML, CSS and script served by the Worker; the script only sets
 * textContent, never HTML, and the policy below allows no inline script or style.
 */
const SECURITY_HEADERS: Record<string, string> = {
  "content-security-policy":
    "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'",
  "referrer-policy": "no-referrer",
  "x-content-type-options": "nosniff",
  "x-frame-options": "DENY",
  "strict-transport-security": "max-age=31536000",
  "cache-control": "no-cache"
};

export function portalAsset(pathname: string): Response | null {
  const asset = ASSETS[pathname];
  if (!asset) return null;
  return new Response(asset.body, { headers: { ...SECURITY_HEADERS, "content-type": asset.type } });
}

const LOGO = `<svg class="logo" viewBox="0 0 40 40" aria-hidden="true">
  <rect width="40" height="40" rx="11" fill="#4f46e5"/>
  <path d="M40 18V29a11 11 0 0 1-11 11H18Z" fill="#a5b4fc" opacity=".5"/>
  <rect x="9" y="11" width="22" height="15" rx="3" fill="none" stroke="#fff" stroke-width="2.4"/>
  <path d="M16 30h8" stroke="#fff" stroke-width="2.4" stroke-linecap="round"/>
  <circle cx="20" cy="18.5" r="3.2" fill="#fff"/>
</svg>`;

const EYE = `<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M2 12s3.6-7 10-7 10 7 10 7-3.6 7-10 7S2 12 2 12Z" fill="none" stroke="currentColor" stroke-width="1.8"/><circle cx="12" cy="12" r="3" fill="none" stroke="currentColor" stroke-width="1.8"/></svg>`;

const CHECK = `<svg viewBox="0 0 24 24" aria-hidden="true"><path d="m5 12.5 4.2 4.2L19 7" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round"/></svg>`;

const ICON = (path: string): string => `<svg class="i" viewBox="0 0 24 24" aria-hidden="true"><g fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round">${path}</g></svg>`;

const ICONS = {
  crown: ICON('<path d="m3 8 4.5 4L12 5l4.5 7L21 8l-2 11H5Z"/>'),
  crownBig: `<svg viewBox="0 0 24 24" aria-hidden="true"><path d="m3 8 4.5 4L12 5l4.5 7L21 8l-2 11H5Z" fill="none" stroke="currentColor" stroke-width="1.2" stroke-linejoin="round"/></svg>`,
  receipt: ICON('<path d="M6 3h12v18l-3-2-3 2-3-2-3 2Z"/><path d="M9 8h6M9 12h6"/>'),
  download: ICON('<path d="M12 4v11m-4.5-4.5L12 15l4.5-4.5M5 20h14"/>'),
  help: ICON('<path d="M4 14v-2a8 8 0 0 1 16 0v2"/><rect x="3" y="13" width="4" height="6" rx="1.5"/><rect x="17" y="13" width="4" height="6" rx="1.5"/>'),
  logout: ICON('<path d="M15 4h3a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2h-3M10 8l-4 4 4 4M6 12h10"/>'),
  calendar: ICON('<rect x="4" y="5" width="16" height="15" rx="2"/><path d="M8 3v4m8-4v4M4 10h16"/>'),
  wallet: ICON('<rect x="3" y="6" width="18" height="13" rx="2"/><path d="M3 10h18M16 15h2"/>'),
  clock: ICON('<circle cx="12" cy="12" r="8"/><path d="M12 8v4l3 2"/>'),
  monitor: ICON('<rect x="3" y="4" width="18" height="12" rx="2"/><path d="M8 20h8m-4-4v4"/>'),
  up: ICON('<path d="M12 19V5m-6 6 6-6 6 6"/>'),
  renew: ICON('<path d="M4 12a8 8 0 0 1 14-5.3L20 9M20 4v5h-5M20 12a8 8 0 0 1-14 5.3L4 15m0 5v-5h5"/>'),
  shield: ICON('<path d="M12 3 5 6v5c0 4.5 3 8.2 7 10 4-1.8 7-5.5 7-10V6Z"/><path d="m9 12 2 2 4-4"/>'),
  award: ICON('<circle cx="12" cy="9" r="5"/><path d="m8.5 13-1.5 8 5-3 5 3-1.5-8"/>'),
  id: ICON('<rect x="3" y="5" width="18" height="14" rx="2"/><circle cx="9" cy="11" r="2"/><path d="M6 16c.6-1.6 1.8-2.4 3-2.4s2.4.8 3 2.4M14 10h4M14 13h3"/>'),
  bolt: ICON('<path d="M13 3 5 14h6l-1 7 8-11h-6Z"/>'),
  flask: ICON('<path d="M9 3h6M10 3v6l-5 9a2 2 0 0 0 1.8 3h10.4a2 2 0 0 0 1.8-3l-5-9V3"/><path d="M7.5 15h9"/>')
};

function passwordField(name: string, label: string, autocomplete: string, minimum: boolean): string {
  return `<label class="field"><span>${label}</span>
        <span class="password">
          <input name="${name}" type="password" autocomplete="${autocomplete}" required ${minimum ? 'minlength="10" ' : ""}maxlength="128" placeholder="••••••••••">
          <button type="button" class="reveal" aria-label="Mostrar senha" title="Mostrar senha">${EYE}</button>
        </span>
      </label>`;
}

const HTML = `<!DOCTYPE html>
<html lang="pt-BR">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="robots" content="noindex">
<meta name="theme-color" content="#1b1f4b">
<title>Minha conta · DeskLume</title>
<link rel="stylesheet" href="/conta/app.css">
<script src="/conta/app.js" defer></script>
</head>
<body>
<div id="toast" role="status" aria-live="polite" hidden></div>

<div id="screen-auth" class="auth" hidden>
  <aside class="brand">
    <div class="brand-top">${LOGO}<span class="wordmark">DeskLume</span></div>
    <div class="brand-copy">
      <h1>Suporte remoto simples, rápido e seguro.</h1>
      <p>Gerencie sua assinatura, acompanhe a validade e renove quando quiser.</p>
      <ul class="perks">
        <li>${CHECK}<span>Programa portátil, sem instalação</span></li>
        <li>${CHECK}<span>Conexão por ID, criptografada</span></li>
        <li>${CHECK}<span>Acesso só com a permissão de quem está no computador</span></li>
      </ul>
    </div>
    <p class="brand-foot">Minha conta</p>
  </aside>

  <main class="auth-main">
    <section id="view-login" class="panel" hidden>
      <h2>Entrar</h2>
      <p class="lead">Use o e-mail e a senha da sua conta DeskLume.</p>
      <form id="form-login" novalidate>
        <label class="field"><span>E-mail</span><input name="email" type="email" autocomplete="username" required maxlength="254" placeholder="voce@empresa.com.br"></label>
        ${passwordField("password", "Senha", "current-password", false)}
        <div class="row-end"><a href="#esqueci" class="link">Esqueci a senha</a></div>
        <button type="submit" class="btn primary block">Entrar</button>
      </form>
      <p class="switch">Ainda não tem conta? <a href="#criar" class="link">Criar conta</a></p>
    </section>

    <section id="view-register" class="panel" hidden>
      <h2>Criar conta</h2>
      <p class="lead">Em seguida você recebe um e-mail para confirmar o endereço.</p>
      <form id="form-register" novalidate>
        <label class="field"><span>Nome</span><input name="name" autocomplete="name" required maxlength="100" placeholder="Seu nome"></label>
        <label class="field"><span>E-mail</span><input name="email" type="email" autocomplete="username" required maxlength="254" placeholder="voce@empresa.com.br"></label>
        ${passwordField("password", "Senha", "new-password", true)}
        <p class="hint">Pelo menos 10 caracteres.</p>
        <button type="submit" class="btn primary block">Criar conta</button>
      </form>
      <p class="switch">Já tem conta? <a href="#entrar" class="link">Entrar</a></p>
    </section>

    <section id="view-forgot" class="panel" hidden>
      <h2>Esqueci a senha</h2>
      <p class="lead">Informe o e-mail da conta. Enviamos um endereço para criar uma nova senha.</p>
      <form id="form-forgot" novalidate>
        <label class="field"><span>E-mail</span><input name="email" type="email" autocomplete="username" required maxlength="254" placeholder="voce@empresa.com.br"></label>
        <button type="submit" class="btn primary block">Enviar</button>
      </form>
      <p class="switch"><a href="#entrar" class="link">Voltar para entrar</a></p>
    </section>

    <section id="view-reset" class="panel" hidden>
      <h2>Nova senha</h2>
      <p class="lead">Ao trocar a senha, todos os acessos abertos são encerrados.</p>
      <form id="form-reset" novalidate>
        ${passwordField("password", "Nova senha", "new-password", true)}
        <p class="hint">Pelo menos 10 caracteres.</p>
        <button type="submit" class="btn primary block">Salvar nova senha</button>
      </form>
    </section>
  </main>
</div>

<div id="screen-account" class="shell" hidden>
  <nav class="side" aria-label="Menu">
    <div class="brand-top side-brand">${LOGO}<span class="wordmark">DeskLume</span></div>
    <a class="nav-item active" href="#plano">${ICONS.crown}<span>Assinatura e planos</span></a>
    <a class="nav-item" href="#faturas">${ICONS.receipt}<span>Faturas</span></a>
    <a class="nav-item" href="/desklume.exe" download>${ICONS.download}<span>Baixar o DeskLume</span></a>
    <div class="side-help">
      <strong>${ICONS.help}<span>Precisa de ajuda?</span></strong>
      <p>Fale com o suporte da AJP Tech para mudar ou reduzir o plano.</p>
    </div>
    <button type="button" id="logout" class="nav-item nav-out">${ICONS.logout}<span>Sair</span></button>
  </nav>

  <div class="main">
    <header class="head">
      <span class="head-icon">${ICONS.crown}</span>
      <div class="head-text">
        <h1>Assinatura e planos</h1>
        <p>Gerencie sua assinatura, acompanhe a validade e aumente seu plano.</p>
      </div>
      <div class="who">
        <span class="avatar" id="avatar" aria-hidden="true"></span>
        <span class="who-text"><strong id="account-name"></strong><small id="account-email"></small></span>
      </div>
    </header>

    <main class="content" id="plano">
      <div class="top-grid">
        <section class="hero">
          <span class="hero-crown">${ICONS.crownBig}</span>
          <span class="pill">${CHECK}<span id="status">Seu plano atual</span></span>
          <p class="hero-plan" id="plan"></p>
          <p class="hero-sub" id="plan-sub"></p>
          <div class="hero-facts">
            <div>${ICONS.calendar}<span><small id="period-label">Válida até</small><strong id="period"></strong></span></div>
            <div>${ICONS.wallet}<span><small id="value-label">Valor do período</small><strong id="value"></strong></span></div>
          </div>
        </section>

        <section class="card usage">
          <div class="usage-head"><h2>Uso do plano</h2><span id="cycle" class="muted"></span></div>
          <div class="meter-row">
            <span class="meter-icon">${ICONS.clock}</span>
            <div class="meter-body">
              <div class="meter-line"><span>Período</span><span id="remaining"></span></div>
              <div class="meter"><span id="period-bar" class="bar-blue"></span></div>
            </div>
            <span class="meter-pct" id="period-pct"></span>
          </div>
          <div class="meter-row">
            <span class="meter-icon green">${ICONS.monitor}</span>
            <div class="meter-body">
              <div class="meter-line"><span>Dispositivos em uso</span><span id="devices"></span></div>
              <div class="meter"><span id="devices-bar" class="bar-green"></span></div>
            </div>
            <span class="meter-pct" id="devices-pct"></span>
          </div>
          <p class="muted usage-note" id="free-note">Você está no plano Free. Assine para usar o DeskLume com licença nos seus computadores.</p>
        </section>
      </div>

      <div class="actions">
        <button type="button" class="btn primary" id="go-upgrade">${ICONS.up}<span id="go-upgrade-text">Fazer upgrade</span></button>
        <button type="button" class="btn ghost" id="go-renew">${ICONS.renew}<span>Renovar</span></button>
        <a class="btn ghost" href="/desklume.exe" download>${ICONS.download}<span>Baixar o DeskLume</span></a>
        <button type="button" id="recheck" class="btn ghost" hidden>${ICONS.renew}<span>Já paguei, verificar de novo</span></button>
      </div>

      <section class="buy" id="buy">
        <div class="buy-head">
          <div>
            <h2 id="buy-title">Escolha o plano ideal para sua empresa</h2>
            <p class="muted" id="buy-lead"></p>
          </div>
          <div class="segment" role="radiogroup" aria-label="Período">
            <button type="button" class="plan" data-plan="monthly" role="radio" aria-checked="true">Mensal</button>
            <button type="button" class="plan" data-plan="annual" role="radio" aria-checked="false">Anual <span class="tag" id="annual-saving"></span></button>
          </div>
        </div>
        <p class="test-banner" id="test-mode" hidden>${ICONS.flask}<span>Modo de teste: nenhum pagamento é cobrado de verdade.</span></p>

        <div class="buy-grid">
          <div class="offer">
            <span class="offer-flag" id="offer-flag" hidden>Plano atual</span>
            <div class="offer-title">${ICONS.crown}<div><h3 id="offer-name"></h3><small>Licença por dispositivo</small></div></div>
            <p class="offer-price"><strong id="offer-price"></strong><span id="offer-unit"></span></p>
            <ul class="features">
              <li>${CHECK}<span>Conexão por ID, sem configurar rede</span></li>
              <li>${CHECK}<span>Programa portátil, sem instalação</span></li>
              <li>${CHECK}<span>Vídeo H.264 fluido, também em redes diferentes</span></li>
              <li>${CHECK}<span>Mouse e teclado só com a permissão de quem está no computador</span></li>
              <li>${CHECK}<span>Conexão criptografada</span></li>
            </ul>
            <div class="devices">
              <div><strong>Dispositivos</strong><small>A partir de 2, você ganha 3% de desconto no total.</small></div>
              <div class="stepper">
                <button type="button" id="less" aria-label="Menos um dispositivo">−</button>
                <input id="device-count" type="number" inputmode="numeric" min="1" max="50" value="1" aria-label="Número de dispositivos">
                <button type="button" id="more" aria-label="Mais um dispositivo">+</button>
              </div>
            </div>
            <p class="small-note warn-note" id="locked-note" hidden></p>
          </div>

          <aside class="summary">
            <h3>Resumo</h3>
            <dl>
              <dt id="line-label"></dt><dd id="line-value"></dd>
              <dt id="discount-label" hidden></dt><dd id="discount-value" class="good" hidden></dd>
            </dl>
            <div class="total"><span>Total</span><strong id="total"></strong></div>
            <p class="muted equivalent" id="equivalent"></p>
            <button type="button" id="checkout" class="btn primary block">Assinar com Mercado Pago</button>
            <p class="secure">${ICONS.shield}<span>Pix, cartão ou boleto no ambiente seguro do Mercado Pago. Não guardamos dados de cartão.</span></p>
          </aside>
        </div>
        <p class="muted" id="buy-unavailable" hidden>As compras estão indisponíveis no momento. Tente mais tarde.</p>
      </section>

      <div class="bottom-grid">
        <section class="card">
          <h2 class="with-icon">${ICONS.award}<span>Benefícios do DeskLume</span></h2>
          <div class="benefits">
            <div><span class="b-icon">${ICONS.id}</span><p><strong>Acesso por ID</strong><small>Cada computador tem um ID fixo. É só informar e conectar.</small></p></div>
            <div><span class="b-icon">${ICONS.shield}</span><p><strong>Segurança</strong><small>Conexão criptografada e acesso só com permissão.</small></p></div>
            <div><span class="b-icon">${ICONS.bolt}</span><p><strong>Rápido e leve</strong><small>Abre direto do arquivo, sem instalar nada.</small></p></div>
            <div><span class="b-icon">${ICONS.help}</span><p><strong>Suporte em português</strong><small>Atendimento da AJP Tech.</small></p></div>
          </div>
        </section>
        <section class="card" id="faturas">
          <h2 class="with-icon">${ICONS.receipt}<span>Últimas faturas</span></h2>
          <table class="invoices">
            <thead><tr><th>Fatura</th><th>Descrição</th><th>Data</th><th>Valor</th><th>Situação</th></tr></thead>
            <tbody id="invoice-rows"></tbody>
          </table>
          <p class="muted empty" id="invoice-empty">Nenhuma fatura ainda.</p>
        </section>
      </div>
      <footer class="foot">DeskLume · AJP Tech</footer>
    </main>
  </div>
</div>
</body>
</html>
`;

const CSS = `:root {
  color-scheme: light;
  --accent: #4f46e5; --accent-hover: #4338ca; --accent-soft: #eef2ff;
  --chrome: #1b1f4b; --surface: #f4f5fb; --card: #fff; --line: #dadde2;
  --ink: #1f2329; --muted: #5b636e; --danger: #c62828; --success: #2e7d32; --warn: #8a5a00;
  --radius: 14px; --shadow: 0 1px 2px rgba(16,24,40,.06), 0 8px 24px rgba(16,24,40,.06);
}
* { box-sizing: border-box; }
html, body { margin: 0; }
body { font: 15px/1.5 "Segoe UI Variable Text", "Segoe UI", system-ui, -apple-system, Roboto, sans-serif; color: var(--ink); background: var(--surface); min-height: 100vh; display: flex; flex-direction: column; }
[hidden] { display: none !important; }
h1, h2, h3 { margin: 0; line-height: 1.25; letter-spacing: -.01em; }
a { color: var(--accent); }
svg { display: block; }
.logo { width: 36px; height: 36px; flex: none; }
.brand-top { display: flex; align-items: center; gap: 10px; }
.wordmark { font-weight: 700; font-size: 19px; letter-spacing: -.02em; }
.muted { color: var(--muted); }
.good { color: var(--success); }

/* Buttons and fields */
.btn { display: inline-flex; align-items: center; justify-content: center; gap: 8px; font: inherit; font-weight: 600; border-radius: 10px; border: 1px solid transparent; padding: 11px 18px; cursor: pointer; text-decoration: none; transition: background .15s, border-color .15s, box-shadow .15s, transform .05s; }
.btn:active { transform: translateY(1px); }
.btn:disabled { opacity: .6; cursor: progress; }
.btn.primary { background: var(--accent); color: #fff; box-shadow: 0 1px 2px rgba(79,70,229,.3), 0 4px 12px rgba(79,70,229,.22); }
.btn.primary:hover:not(:disabled) { background: var(--accent-hover); }
.btn.secondary { background: var(--accent-soft); color: var(--accent); }
.btn.secondary:hover { background: #e0e7ff; }
.btn.ghost { background: transparent; color: var(--ink); border-color: var(--line); }
.btn.ghost:hover { background: var(--surface); }
.btn.small { padding: 7px 12px; font-size: 14px; }
.btn.block { width: 100%; }
.btn:focus-visible, .plan:focus-visible, .stepper button:focus-visible, .reveal:focus-visible, .link:focus-visible { outline: 3px solid rgba(79,70,229,.35); outline-offset: 2px; }
.field { display: grid; gap: 6px; margin: 0 0 16px; font-weight: 600; font-size: 14px; }
.field input, .password input { width: 100%; font: inherit; font-weight: 400; color: var(--ink); padding: 11px 13px; border: 1px solid var(--line); border-radius: 10px; background: #fff; transition: border-color .15s, box-shadow .15s; }
.field input:focus, .stepper input:focus { outline: none; border-color: var(--accent); box-shadow: 0 0 0 4px rgba(79,70,229,.14); }
.field input::placeholder { color: #9aa1ab; }
.password { position: relative; display: block; }
.password input { padding-right: 46px; }
.reveal { position: absolute; right: 6px; top: 50%; transform: translateY(-50%); width: 34px; height: 34px; border: 0; border-radius: 8px; background: transparent; color: var(--muted); cursor: pointer; display: grid; place-items: center; }
.reveal:hover { background: var(--surface); color: var(--ink); }
.reveal svg { width: 20px; height: 20px; }
.reveal.on { color: var(--accent); }
.hint { margin: -8px 0 16px; font-size: 13px; color: var(--muted); }
.link { font-weight: 600; text-decoration: none; }
.link:hover { text-decoration: underline; }

/* Sign-in screens */
.auth { flex: 1; display: grid; grid-template-columns: minmax(340px, 44%) 1fr; }
.brand { position: relative; overflow: hidden; color: #fff; padding: 40px 48px; display: flex; flex-direction: column; justify-content: space-between; gap: 32px;
  background: radial-gradient(900px 520px at 110% -10%, rgba(129,140,248,.55), transparent 60%), radial-gradient(700px 480px at -20% 120%, rgba(79,70,229,.6), transparent 60%), var(--chrome); }
.brand::after { content: ""; position: absolute; inset: 0; background-image: linear-gradient(rgba(255,255,255,.05) 1px, transparent 1px), linear-gradient(90deg, rgba(255,255,255,.05) 1px, transparent 1px); background-size: 32px 32px; mask-image: linear-gradient(180deg, transparent, #000 40%, transparent); pointer-events: none; }
.brand > * { position: relative; z-index: 1; }
.brand h1 { font-size: clamp(26px, 3vw, 38px); font-weight: 700; max-width: 14em; }
.brand-copy p { color: rgba(255,255,255,.78); font-size: 16px; max-width: 30em; margin: 14px 0 26px; }
.perks { list-style: none; padding: 0; margin: 0; display: grid; gap: 12px; }
.perks li { display: flex; align-items: center; gap: 12px; color: rgba(255,255,255,.92); }
.perks svg { width: 26px; height: 26px; padding: 5px; border-radius: 50%; background: rgba(255,255,255,.14); color: #c7d2fe; flex: none; }
.brand-foot { margin: 0; color: rgba(255,255,255,.55); font-size: 13px; text-transform: uppercase; letter-spacing: .12em; }
.auth-main { display: grid; place-items: center; padding: 40px 24px; }
.panel { width: 100%; max-width: 410px; background: var(--card); border: 1px solid var(--line); border-radius: 18px; padding: 36px 34px; box-shadow: var(--shadow); animation: rise .25s ease-out; }
.panel h2 { font-size: 26px; }
.lead { color: var(--muted); margin: 6px 0 26px; }
.row-end { display: flex; justify-content: flex-end; margin: -6px 0 18px; font-size: 14px; }
.switch { text-align: center; margin: 22px 0 0; color: var(--muted); font-size: 14px; }
@keyframes rise { from { opacity: 0; transform: translateY(8px); } to { opacity: 1; transform: none; } }

/* Toast */
#toast { position: fixed; top: 18px; left: 50%; transform: translateX(-50%); z-index: 10; max-width: min(560px, calc(100% - 32px)); padding: 12px 18px; border-radius: 12px; background: #fff; border: 1px solid var(--line); border-left: 4px solid var(--success); box-shadow: 0 10px 30px rgba(16,24,40,.16); font-weight: 500; animation: rise .2s ease-out; }
#toast.error { border-left-color: var(--danger); }
#toast.info { border-left-color: var(--accent); }

/* Account */
.shell { flex: 1; display: grid; grid-template-columns: 248px 1fr; min-height: 100vh; }
.side { background: linear-gradient(180deg, #1b1f4b, #141737); color: #c9cdf2; padding: 22px 14px; display: flex; flex-direction: column; gap: 4px; position: sticky; top: 0; height: 100vh; }
.side-brand { color: #fff; padding: 2px 10px 22px; }
.nav-item { display: flex; align-items: center; gap: 12px; padding: 11px 12px; border-radius: 10px; color: #d6d9f5; text-decoration: none; font: inherit; font-weight: 500; background: none; border: 0; cursor: pointer; text-align: left; width: 100%; }
.nav-item:hover { background: rgba(255,255,255,.07); color: #fff; }
.nav-item.active { background: var(--accent); color: #fff; box-shadow: 0 6px 18px rgba(79,70,229,.45); }
.nav-item .i { width: 20px; height: 20px; flex: none; }
.side-help { margin-top: auto; background: rgba(255,255,255,.06); border: 1px solid rgba(255,255,255,.08); border-radius: 14px; padding: 16px; font-size: 13.5px; }
.side-help strong { display: flex; align-items: center; gap: 8px; color: #fff; font-size: 14.5px; }
.side-help .i { width: 20px; height: 20px; }
.side-help p { margin: 8px 0 0; color: #b6bbe6; }
.nav-out { margin-top: 10px; }
.main { min-width: 0; display: flex; flex-direction: column; }
.head { display: flex; align-items: center; gap: 16px; padding: 18px 32px; background: var(--card); border-bottom: 1px solid var(--line); }
.head-icon { width: 46px; height: 46px; border-radius: 12px; background: var(--accent-soft); color: var(--accent); display: grid; place-items: center; flex: none; }
.head-icon .i { width: 26px; height: 26px; }
.head-text { flex: 1; min-width: 0; }
.head h1 { font-size: 24px; }
.head p { margin: 2px 0 0; color: var(--muted); }
.who { display: flex; align-items: center; gap: 12px; min-width: 0; }
.avatar { width: 40px; height: 40px; border-radius: 50%; background: var(--accent); color: #fff; display: grid; place-items: center; font-weight: 700; flex: none; }
.who-text { display: grid; line-height: 1.25; min-width: 0; }
.who-text strong, .who-text small { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; max-width: 220px; }
.who-text small { color: var(--muted); }
.content { padding: 26px 32px 24px; max-width: 1320px; width: 100%; animation: rise .25s ease-out; }
.card { background: var(--card); border: 1px solid var(--line); border-radius: 16px; padding: 22px 24px; box-shadow: var(--shadow); }
.card h2 { font-size: 18px; }
.top-grid { display: grid; grid-template-columns: 1.15fr 1fr; gap: 20px; }
.hero { position: relative; overflow: hidden; border-radius: 16px; padding: 22px 26px; color: #fff; background: radial-gradient(600px 300px at 100% 0%, rgba(129,140,248,.55), transparent 60%), linear-gradient(135deg, #4f46e5, #3730a3); box-shadow: 0 12px 30px rgba(79,70,229,.35); }
.hero-crown { position: absolute; right: 26px; top: 14px; width: 110px; height: 110px; color: rgba(255,255,255,.35); }
.hero-crown svg { width: 100%; height: 100%; }
.pill { display: inline-flex; align-items: center; gap: 6px; background: rgba(255,255,255,.18); border-radius: 999px; padding: 4px 12px 4px 8px; font-size: 13px; font-weight: 600; }
.pill svg { width: 16px; height: 16px; }
.hero-plan { font-size: 36px; font-weight: 800; letter-spacing: -.01em; margin: 12px 0 0; text-transform: uppercase; }
.hero-sub { margin: 2px 0 0; color: rgba(255,255,255,.85); }
.hero-facts { display: grid; grid-template-columns: 1fr 1fr; margin-top: 20px; padding-top: 16px; border-top: 1px solid rgba(255,255,255,.22); }
.hero-facts > div { display: flex; align-items: center; gap: 12px; }
.hero-facts > div + div { border-left: 1px solid rgba(255,255,255,.22); padding-left: 22px; }
.hero-facts .i { width: 26px; height: 26px; opacity: .9; flex: none; }
.hero-facts span { display: grid; line-height: 1.3; }
.hero-facts small { color: rgba(255,255,255,.8); }
.hero-facts strong { font-size: 19px; }
.usage-head { display: flex; justify-content: space-between; align-items: baseline; gap: 12px; flex-wrap: wrap; margin-bottom: 12px; }
.usage-head h2 { font-size: 19px; }
.meter-row { display: grid; grid-template-columns: 40px 1fr 48px; align-items: center; gap: 14px; padding: 10px 0; }
.meter-icon { width: 40px; height: 40px; border-radius: 10px; background: var(--accent-soft); color: var(--accent); display: grid; place-items: center; }
.meter-icon.green { background: #e7f4e8; color: var(--success); }
.meter-icon .i { width: 22px; height: 22px; }
.meter-line { display: flex; justify-content: space-between; gap: 10px; font-weight: 500; margin-bottom: 7px; }
.meter-line span:last-child { color: var(--muted); font-weight: 400; }
.meter { height: 8px; border-radius: 99px; background: #e5e7f0; overflow: hidden; }
.meter span { display: block; height: 100%; width: 0; border-radius: 99px; transition: width .4s; }
.bar-blue { background: linear-gradient(90deg, #6366f1, #4f46e5); }
.bar-green { background: #2e9e4f; }
.meter-pct { text-align: right; color: var(--muted); font-weight: 600; font-size: 14px; }
.usage-note { margin: 8px 0 0; }
.actions { display: flex; flex-wrap: wrap; gap: 12px; margin: 20px 0 30px; }
.actions .btn { min-width: 168px; }
.btn .i { width: 19px; height: 19px; }
.buy-head { display: flex; justify-content: space-between; align-items: flex-end; gap: 16px; flex-wrap: wrap; margin-bottom: 16px; }
.buy-head h2 { font-size: 24px; }
.buy-head p { margin: 4px 0 0; }
.segment { display: inline-flex; background: var(--card); border: 1px solid var(--line); border-radius: 12px; padding: 4px; gap: 4px; }
.plan { font: inherit; font-weight: 600; border: 0; background: transparent; color: var(--ink); padding: 8px 18px; border-radius: 9px; cursor: pointer; display: inline-flex; align-items: center; gap: 8px; }
.plan[aria-checked="true"] { background: var(--accent); color: #fff; box-shadow: 0 4px 12px rgba(79,70,229,.3); }
.tag { font-size: 12px; font-weight: 700; color: #fff; background: var(--success); border-radius: 999px; padding: 2px 8px; }
.tag:empty { display: none; }
.test-banner { display: flex; align-items: center; gap: 8px; margin: 0 0 16px; padding: 10px 14px; border-radius: 12px; background: #fff4d6; color: var(--warn); font-weight: 500; }
.test-banner .i { width: 19px; height: 19px; flex: none; }
.buy-grid { display: grid; grid-template-columns: 1.4fr 1fr; gap: 20px; align-items: start; }
.offer { position: relative; background: var(--card); border: 2px solid var(--accent); border-radius: 16px; padding: 24px; box-shadow: 0 0 0 5px rgba(79,70,229,.08), var(--shadow); }
.offer-flag { position: absolute; top: -13px; left: 50%; transform: translateX(-50%); background: var(--accent); color: #fff; font-size: 12.5px; font-weight: 700; border-radius: 999px; padding: 3px 12px; }
.offer-title { display: flex; gap: 12px; align-items: center; }
.offer-title .i { width: 30px; height: 30px; color: var(--accent); }
.offer-title h3 { font-size: 22px; }
.offer-title small { color: var(--muted); }
.offer-price { margin: 14px 0 6px; display: flex; align-items: baseline; gap: 6px; }
.offer-price strong { font-size: 34px; letter-spacing: -.02em; }
.offer-price span { color: var(--muted); font-size: 17px; }
.features { list-style: none; padding: 0; margin: 10px 0 18px; display: grid; gap: 8px; }
.features li { display: flex; align-items: flex-start; gap: 10px; }
.features svg { width: 20px; height: 20px; color: var(--success); flex: none; margin-top: 1px; }
.devices { display: flex; align-items: center; justify-content: space-between; gap: 16px; padding: 14px 16px; background: var(--surface); border-radius: 12px; }
.devices > div:first-child { display: grid; }
.devices small { color: var(--muted); }
.stepper { display: flex; align-items: center; border: 1px solid var(--line); border-radius: 10px; overflow: hidden; flex: none; background: #fff; }
.stepper button { width: 42px; height: 42px; border: 0; background: #fff; font: inherit; font-size: 20px; cursor: pointer; color: var(--ink); }
.stepper button:hover:not(:disabled) { background: var(--accent-soft); }
.stepper button:disabled { color: #b5bac2; cursor: not-allowed; }
.stepper input { width: 58px; height: 42px; border: 0; border-left: 1px solid var(--line); border-right: 1px solid var(--line); text-align: center; font: inherit; font-weight: 700; font-size: 17px; -moz-appearance: textfield; appearance: textfield; }
.stepper input::-webkit-outer-spin-button, .stepper input::-webkit-inner-spin-button { -webkit-appearance: none; margin: 0; }
.small-note { font-size: 14px; margin: 12px 0 0; }
.warn-note { color: var(--warn); background: #fff4d6; border-radius: 10px; padding: 10px 12px; }
.summary { background: var(--card); border: 1px solid var(--line); border-radius: 16px; padding: 22px; box-shadow: var(--shadow); }
.summary h3 { font-size: 16px; margin-bottom: 12px; }
.summary dl { margin: 0; display: grid; grid-template-columns: 1fr auto; gap: 8px 12px; font-size: 14px; }
.summary dt { color: var(--muted); }
.summary dd { margin: 0; text-align: right; font-weight: 600; }
.total { display: flex; align-items: baseline; justify-content: space-between; border-top: 1px solid var(--line); margin-top: 14px; padding-top: 14px; }
.total span { font-weight: 600; }
.total strong { font-size: 28px; letter-spacing: -.02em; }
.equivalent { font-size: 13px; text-align: right; margin: 2px 0 16px; min-height: 1.5em; }
.secure { display: flex; gap: 8px; align-items: flex-start; font-size: 12.5px; color: var(--muted); margin: 12px 0 0; }
.secure .i { width: 18px; height: 18px; flex: none; color: var(--success); }
.bottom-grid { display: grid; grid-template-columns: 1fr 1.15fr; gap: 20px; margin-top: 28px; }
.with-icon { display: flex; align-items: center; gap: 10px; margin-bottom: 16px; }
.with-icon .i { width: 24px; height: 24px; color: var(--accent); }
.benefits { display: grid; grid-template-columns: 1fr 1fr; gap: 18px; }
.benefits > div { display: flex; gap: 12px; align-items: flex-start; }
.benefits p { margin: 0; display: grid; }
.benefits small { color: var(--muted); }
.b-icon { width: 42px; height: 42px; border-radius: 12px; background: var(--accent-soft); color: var(--accent); display: grid; place-items: center; flex: none; }
.b-icon .i { width: 22px; height: 22px; }
.invoices { width: 100%; border-collapse: collapse; font-size: 14px; }
.invoices th { text-align: left; font-weight: 600; color: var(--muted); background: var(--surface); padding: 9px 10px; }
.invoices th:first-child { border-radius: 8px 0 0 8px; }
.invoices th:last-child { border-radius: 0 8px 8px 0; }
.invoices td { padding: 11px 10px; border-bottom: 1px solid var(--line); }
.invoices tr:last-child td { border-bottom: 0; }
.invoices td:first-child { font-weight: 600; }
.status { display: inline-block; border-radius: 999px; padding: 2px 10px; font-size: 12.5px; font-weight: 600; }
.status.paid { background: #e7f4e8; color: var(--success); }
.status.waiting { background: #fff4d6; color: var(--warn); }
.empty { margin: 12px 0 0; }
.good { color: var(--success); }
.foot { text-align: center; color: var(--muted); font-size: 13px; padding: 28px 0 4px; }

@media (max-width: 1100px) {
  .top-grid, .buy-grid, .bottom-grid { grid-template-columns: 1fr; }
}
@media (max-width: 900px) {
  .auth { grid-template-columns: 1fr; }
  .brand { padding: 24px; gap: 18px; }
  .brand h1 { font-size: 24px; }
  .brand-copy p { margin-bottom: 0; }
  .perks, .brand-foot { display: none; }
  .shell { grid-template-columns: 1fr; }
  .side { position: static; height: auto; flex-direction: row; flex-wrap: wrap; align-items: center; padding: 12px; gap: 6px; }
  .side-brand { padding: 0 8px 0 4px; margin-right: auto; }
  .nav-item { width: auto; padding: 8px 10px; }
  .nav-item span { position: absolute; width: 1px; height: 1px; overflow: hidden; clip: rect(0 0 0 0); white-space: nowrap; }
  .side-help { display: none; }
  .nav-out { margin-top: 0; }
  .head { padding: 16px; }
  .content { padding: 18px 16px; }
}
@media (max-width: 560px) {
  .panel { padding: 26px 20px; border-radius: 14px; }
  .who-text, .head p { display: none; }
  .hero-plan { font-size: 30px; }
  .hero-facts { grid-template-columns: 1fr; gap: 12px; }
  .hero-facts > div + div { border-left: 0; padding-left: 0; }
  .benefits { grid-template-columns: 1fr; }
  .actions .btn { flex: 1 1 100%; }
  .devices { flex-wrap: wrap; }
  .invoices th:nth-child(3), .invoices td:nth-child(3) { display: none; }
  .card { padding: 18px; }
}
@media (prefers-reduced-motion: reduce) { * { animation: none !important; transition: none !important; } }
`;

// Plain script: no template strings inside, so this TypeScript literal stays simple.
const JS = `"use strict";
(() => {
  const views = ["login", "register", "forgot", "reset"];
  const toast = document.getElementById("toast");
  const money = new Intl.NumberFormat("pt-BR", { style: "currency", currency: "BRL" });
  let resetToken = null;
  let toastTimer = 0;
  let catalog = null;
  let current = null;
  const choice = { plan: "monthly", devices: 1 };

  const PLAN = { monthly: "Mensal", annual: "Anual" };
  const STATUS = { active: "Ativa", past_due: "Pagamento pendente", canceled: "Cancelada", expired: "Vencida" };
  const ERRORS = {
    invalid_credentials: "E-mail ou senha incorretos.",
    email_not_verified: "Confirme o e-mail antes de entrar. Procure a mensagem do DeskLume na sua caixa de entrada.",
    invalid_email: "Confira o e-mail.",
    invalid_name: "Confira o nome.",
    weak_password: "A senha precisa ter pelo menos 10 caracteres e não pode ser o e-mail.",
    invalid_token: "Este endereço não vale mais. Peça um novo.",
    rate_limited: "Muitas tentativas. Espere um minuto e tente de novo.",
    accounts_unavailable: "As contas estão indisponíveis agora. Tente mais tarde.",
    signed_out: "Sua sessão terminou. Entre de novo.",
    plan_change: "Para mudar o plano, fale com o suporte.",
    downgrade: "Para reduzir o plano ou os dispositivos, espere o fim do período atual ou fale com o suporte.",
    too_many_checkouts: "Muitas compras abertas. Conclua a anterior ou espere um pouco.",
    payment_unavailable: "O pagamento não está disponível agora. Tente de novo em instantes.",
    invalid_devices: "Escolha de 1 a 50 dispositivos."
  };

  function byId(id) { return document.getElementById(id); }

  function showAuth(name) {
    byId("screen-account").hidden = true;
    byId("screen-auth").hidden = false;
    for (const view of views) byId("view-" + view).hidden = view !== name;
    const first = byId("view-" + name).querySelector("input");
    if (first && window.matchMedia("(min-width: 900px)").matches) first.focus();
  }

  function say(text, kind) {
    clearTimeout(toastTimer);
    toast.textContent = text;
    toast.className = kind || "";
    toast.hidden = !text;
    if (text && kind !== "error") toastTimer = setTimeout(() => { toast.hidden = true; }, 7000);
  }

  async function call(path, body) {
    const response = await fetch(path, {
      method: body === undefined ? "GET" : "POST",
      headers: body === undefined ? {} : { "content-type": "application/json" },
      body: body === undefined ? undefined : JSON.stringify(body),
      credentials: "same-origin"
    });
    let data = null;
    try { data = await response.json(); } catch { data = null; }
    return { ok: response.ok, status: response.status, data };
  }

  function errorText(result) {
    const code = result.data && result.data.code;
    return ERRORS[code] || "Não foi possível concluir. Tente de novo.";
  }

  function bind(id, handler) {
    const form = byId(id);
    form.addEventListener("submit", async (event) => {
      event.preventDefault();
      const button = form.querySelector("button[type=submit]");
      button.disabled = true;
      say("");
      try { await handler(form, Object.fromEntries(new FormData(form).entries())); }
      catch { say("Sem conexão. Tente de novo.", "error"); }
      finally { button.disabled = false; }
    });
  }

  for (const button of document.querySelectorAll(".reveal")) {
    button.addEventListener("click", () => {
      const input = button.parentElement.querySelector("input");
      const visible = input.type === "password";
      input.type = visible ? "text" : "password";
      button.classList.toggle("on", visible);
      button.setAttribute("aria-label", visible ? "Esconder senha" : "Mostrar senha");
      button.title = button.getAttribute("aria-label");
    });
  }

  function isActive(sub) {
    return Boolean(sub) && sub.status === "active" && sub.currentPeriodEnd * 1000 > Date.now();
  }

  function formatDate(seconds) {
    return new Date(seconds * 1000).toLocaleDateString("pt-BR");
  }

  function setBar(barId, pctId, ratio) {
    const value = Math.max(0, Math.min(1, ratio));
    byId(barId).style.width = Math.round(value * 100) + "%";
    byId(pctId).textContent = Math.round(value * 100) + "%";
  }

  function renderSubscription(account) {
    const sub = account.subscription;
    const first = (account.name || "").trim().split(" ")[0] || "cliente";
    byId("account-name").textContent = account.name;
    byId("account-email").textContent = account.email;
    byId("avatar").textContent = (account.name || "?").trim().split(" ").filter(Boolean).slice(0, 2).map((part) => part.charAt(0).toUpperCase()).join("");
    document.title = "Assinatura e planos · DeskLume";
    const rows = document.querySelectorAll(".meter-row");
    if (!sub) {
      byId("status").textContent = "Seu plano atual";
      byId("plan").textContent = "Free";
      byId("plan-sub").textContent = "Olá, " + first + "! Assine para liberar a licença nos seus computadores.";
      byId("period-label").textContent = "Válida até";
      byId("period").textContent = "—";
      byId("value-label").textContent = "Valor do período";
      byId("value").textContent = money.format(0);
      byId("cycle").textContent = "";
      for (const row of rows) row.hidden = true;
      byId("free-note").hidden = false;
      byId("go-renew").hidden = true;
      byId("go-upgrade-text").textContent = "Assinar agora";
      return;
    }
    const active = isActive(sub);
    const months = sub.plan === "annual" ? 12 : 1;
    const start = new Date(sub.currentPeriodEnd * 1000);
    start.setMonth(start.getMonth() - months);
    byId("status").textContent = active ? "Seu plano atual" : "Assinatura vencida";
    byId("plan").textContent = PLAN[sub.plan] || sub.plan;
    byId("plan-sub").textContent = sub.devices + (sub.devices > 1 ? " dispositivos licenciados" : " dispositivo licenciado");
    byId("period-label").textContent = active ? "Válida até" : "Venceu em";
    byId("period").textContent = formatDate(sub.currentPeriodEnd);
    const plan = priceOf(sub.plan);
    byId("value-label").textContent = sub.plan === "annual" ? "Valor anual" : "Valor mensal";
    byId("value").textContent = plan ? money.format(totalOf(plan, sub.devices) / 100) : "—";
    byId("cycle").textContent = "Ciclo: " + start.toLocaleDateString("pt-BR") + " – " + formatDate(sub.currentPeriodEnd);
    for (const row of rows) row.hidden = false;
    byId("free-note").hidden = true;
    const days = Math.ceil((sub.currentPeriodEnd * 1000 - Date.now()) / 86400000);
    byId("remaining").textContent = days > 0 ? (days === 1 ? "resta 1 dia" : "restam " + days + " dias") : "vencido";
    const total = sub.currentPeriodEnd * 1000 - start.getTime();
    setBar("period-bar", "period-pct", total > 0 ? (Date.now() - start.getTime()) / total : 1);
    // PCs signed in to the app that hold a seat (license in the app, ADR 0010).
    const inUse = Math.min(Number(account.devicesInUse) || 0, sub.devices);
    byId("devices").textContent = inUse + " de " + sub.devices + " em uso";
    setBar("devices-bar", "devices-pct", inUse / sub.devices);
    byId("go-renew").hidden = false;
    byId("go-upgrade-text").textContent = active ? "Fazer upgrade" : "Assinar de novo";
  }

  const KIND = { period: "", upgrade: "mudança para " };

  function renderInvoices(list) {
    const body = byId("invoice-rows");
    body.replaceChildren();
    for (const item of list || []) {
      const row = document.createElement("tr");
      const description = KIND[item.kind] + (PLAN[item.plan] || item.plan) + ", " + item.devices + (item.devices > 1 ? " disp." : " disp.");
      const cells = ["#" + item.number.toUpperCase(), description.charAt(0).toUpperCase() + description.slice(1), formatDate(item.paidAt || item.createdAt), money.format(item.amountCents / 100)];
      for (const text of cells) {
        const cell = document.createElement("td");
        cell.textContent = text;
        row.append(cell);
      }
      const statusCell = document.createElement("td");
      const badge = document.createElement("span");
      badge.className = "status " + (item.status === "paid" ? "paid" : "waiting");
      badge.textContent = item.status === "paid" ? "Paga" : "Aguardando";
      statusCell.append(badge);
      row.append(statusCell);
      body.append(row);
    }
    const empty = !list || list.length === 0;
    byId("invoice-empty").hidden = !empty;
    document.querySelector(".invoices").hidden = empty;
  }

  function priceOf(id) {
    return catalog ? catalog.plans.find((plan) => plan.id === id) : null;
  }

  function totalOf(plan, devices) {
    const percent = devices >= catalog.discountFromDevices ? 100 - catalog.discountPercent : 100;
    return Math.round(plan.priceCents * devices * percent / 100);
  }

  let quoted = null;
  let quoteTimer = 0;
  let quoteSerial = 0;

  function sameAsRunning() {
    const sub = current && current.subscription;
    return !isActive(sub) || (sub.plan === choice.plan && sub.devices === choice.devices);
  }

  // A change of a running subscription is priced by the server (the difference); the rest is computed here.
  function requestQuote() {
    clearTimeout(quoteTimer);
    quoted = null;
    if (sameAsRunning()) return;
    const serial = ++quoteSerial;
    quoteTimer = setTimeout(async () => {
      const result = await call("/v1/account/quote?plan=" + encodeURIComponent(choice.plan) + "&devices=" + choice.devices).catch(() => null);
      if (serial !== quoteSerial) return;
      quoted = result && result.ok ? result.data : { error: result ? errorText(result) : "Sem conexão. Tente de novo." };
      renderBuy();
    }, 250);
  }

  function setLine(labelId, valueId, label, value, show) {
    byId(labelId).hidden = !show;
    byId(valueId).hidden = !show;
    byId(labelId).textContent = label;
    byId(valueId).textContent = value;
  }

  function renderBuy() {
    if (!catalog) return;
    const sub = current && current.subscription;
    const active = isActive(sub);
    const max = catalog.maximumDevices;
    const plan = priceOf(choice.plan);
    for (const button of document.querySelectorAll(".plan")) {
      button.setAttribute("aria-checked", String(button.dataset.plan === choice.plan));
    }
    for (const label of document.querySelectorAll("[data-price]")) {
      const item = priceOf(label.dataset.price);
      label.textContent = item ? money.format(item.priceCents / 100) : "—";
    }
    const monthly = priceOf("monthly");
    const annual = priceOf("annual");
    if (monthly && annual) {
      const saving = Math.round((1 - annual.priceCents / (monthly.priceCents * 12)) * 100);
      byId("annual-saving").textContent = saving > 0 ? "economize " + saving + "%" : "";
    }
    byId("device-count").value = String(choice.devices);
    byId("device-count").max = String(max);
    byId("less").disabled = choice.devices <= 1;
    byId("more").disabled = choice.devices >= max;
    byId("buy-lead").textContent = active
      ? "Para aumentar o plano ou os dispositivos, você paga só a diferença."
      : "Escolha o período e quantos computadores vão usar o DeskLume.";
    const offer = priceOf(choice.plan);
    byId("offer-name").textContent = "Plano " + (PLAN[choice.plan] || choice.plan);
    byId("offer-price").textContent = offer ? money.format(offer.priceCents / 100) : "—";
    byId("offer-unit").textContent = choice.plan === "annual" ? "/ano por dispositivo" : "/mês por dispositivo";
    byId("offer-flag").hidden = !(active && sub.plan === choice.plan && sub.devices === choice.devices);
    if (!plan) return;
    const checkout = byId("checkout");
    const note = byId("locked-note");
    note.hidden = true;
    checkout.disabled = false;

    if (sameAsRunning()) {
      const unit = choice.plan === "annual" ? "ano" : "mês";
      const gross = plan.priceCents * choice.devices;
      const total = totalOf(plan, choice.devices);
      setLine("line-label", "line-value", choice.devices + (choice.devices > 1 ? " dispositivos" : " dispositivo") + " × " + money.format(plan.priceCents / 100), money.format(gross / 100), true);
      setLine("discount-label", "discount-value", "Desconto de " + catalog.discountPercent + "%", "− " + money.format((gross - total) / 100), total < gross);
      byId("total").textContent = money.format(total / 100) + " / " + unit;
      byId("equivalent").textContent = active
        ? "O novo período começa em " + new Date(sub.currentPeriodEnd * 1000).toLocaleDateString("pt-BR") + "."
        : (choice.plan === "annual" ? "equivale a " + money.format(total / 1200) + " por mês" : "");
      checkout.textContent = (active ? "Renovar" : "Assinar") + " com Mercado Pago";
      return;
    }

    checkout.textContent = "Pagar a diferença com Mercado Pago";
    if (!quoted) {
      checkout.disabled = true;
      setLine("line-label", "line-value", "Calculando a diferença…", "", true);
      setLine("discount-label", "discount-value", "", "", false);
      byId("total").textContent = "…";
      byId("equivalent").textContent = "";
      return;
    }
    if (quoted.error) {
      checkout.disabled = true;
      note.hidden = false;
      note.textContent = quoted.error;
      setLine("line-label", "line-value", "", "", false);
      setLine("discount-label", "discount-value", "", "", false);
      byId("total").textContent = "—";
      byId("equivalent").textContent = "";
      return;
    }
    const until = new Date(sub.currentPeriodEnd * 1000).toLocaleDateString("pt-BR");
    const name = (PLAN[choice.plan] || choice.plan) + ", " + choice.devices + (choice.devices > 1 ? " dispositivos" : " dispositivo");
    if (quoted.keepsEnd) {
      setLine("line-label", "line-value", "Dispositivos a mais até " + until, money.format(quoted.amountCents / 100), true);
      setLine("discount-label", "discount-value", "", "", false);
      byId("equivalent").textContent = "Proporcional aos dias que faltam. A validade continua " + until + ".";
    } else {
      setLine("line-label", "line-value", "Plano " + name, money.format(quoted.fullCents / 100), true);
      setLine("discount-label", "discount-value", "Crédito do plano atual", "− " + money.format(quoted.creditCents / 100), quoted.creditCents > 0);
      byId("equivalent").textContent = "O novo período começa no dia do pagamento.";
    }
    byId("total").textContent = money.format(quoted.amountCents / 100);
  }

  async function loadCatalog() {
    const result = await call("/v1/account/plans");
    if (!result.ok) return;
    catalog = result.data;
    byId("test-mode").hidden = catalog.mode !== "test";
    byId("buy-unavailable").hidden = catalog.available;
    document.querySelector(".buy-grid").hidden = !catalog.available;
  }

  async function loadAccount() {
    const result = await call("/v1/account/me");
    if (!result.ok) return false;
    current = result.data;
    // Fetched for every account: whether this customer may buy depends on who is signed in.
    await loadCatalog().catch(() => null);
    const sub = current.subscription;
    if (isActive(sub)) { choice.plan = sub.plan; choice.devices = sub.devices; }
    quoted = null;
    renderSubscription(current);
    renderInvoices(current.invoices);
    renderBuy();
    byId("screen-auth").hidden = true;
    byId("screen-account").hidden = false;
    return true;
  }

  for (const button of document.querySelectorAll(".plan")) {
    button.addEventListener("click", () => { choice.plan = button.dataset.plan; requestQuote(); renderBuy(); });
  }
  function setDevices(value) {
    const max = catalog ? catalog.maximumDevices : 50;
    const number = Math.floor(Number(value));
    choice.devices = Number.isFinite(number) ? Math.min(max, Math.max(1, number)) : 1;
    requestQuote();
    renderBuy();
  }
  byId("less").addEventListener("click", () => setDevices(choice.devices - 1));
  byId("more").addEventListener("click", () => setDevices(choice.devices + 1));
  byId("device-count").addEventListener("change", (event) => setDevices(event.target.value));

  byId("checkout").addEventListener("click", async () => {
    const button = byId("checkout");
    button.disabled = true;
    say("");
    try {
      const result = await call("/v1/account/checkout", { plan: choice.plan, devices: choice.devices });
      if (result.status === 401) { showAuth("login"); say(errorText(result), "error"); return; }
      if (!result.ok) { say(errorText(result), "error"); return; }
      const target = new URL(result.data.checkoutUrl);
      if (target.protocol !== "https:" || !/(^|\\.)mercadopago\\.com(\\.br)?$/.test(target.hostname)) {
        say("Endereço de pagamento inesperado. Tente de novo.", "error");
        return;
      }
      say("Abrindo o Mercado Pago…", "info");
      location.assign(target.href);
    } catch {
      say("Sem conexão. Tente de novo.", "error");
    } finally {
      button.disabled = false;
    }
  });

  async function confirmPayment(fromReturn) {
    const recheck = byId("recheck");
    recheck.disabled = true;
    try {
      const result = await call("/v1/account/checkout/confirm", {});
      if (!result.ok) { say(errorText(result), "error"); return; }
      const outcome = result.data.result;
      recheck.hidden = outcome !== "pending";
      if (outcome === "paid") {
        await loadAccount();
        say("Pagamento confirmado! Sua assinatura está ativa.", "");
      } else if (outcome === "pending") {
        say("Pagamento em análise. Se você pagou com Pix ou boleto, a assinatura é liberada assim que o pagamento for compensado.", "info");
      } else if (outcome === "not_granted") {
        say("Recebemos o pagamento, mas ele não pôde ser aplicado sozinho. Fale com o suporte.", "error");
      } else if (fromReturn) {
        say("Nenhum pagamento foi concluído.", "info");
      }
    } catch {
      say("Sem conexão. Tente de novo.", "error");
    } finally {
      recheck.disabled = false;
    }
  }
  byId("recheck").addEventListener("click", () => confirmPayment(false));
  byId("go-upgrade").addEventListener("click", () => {
    const sub = current && current.subscription;
    if (isActive(sub) && sub.plan === choice.plan && sub.devices === choice.devices) {
      if (sub.plan === "monthly") choice.plan = "annual"; else choice.devices = Math.min(choice.devices + 1, catalog ? catalog.maximumDevices : 50);
      requestQuote();
      renderBuy();
    }
    byId("buy").scrollIntoView({ behavior: "smooth", block: "start" });
  });
  byId("go-renew").addEventListener("click", () => {
    const sub = current && current.subscription;
    if (sub) { choice.plan = sub.plan; choice.devices = sub.devices; quoted = null; renderBuy(); }
    byId("buy").scrollIntoView({ behavior: "smooth", block: "start" });
  });

  bind("form-login", async (form, data) => {
    const result = await call("/v1/account/login", { email: data.email, password: data.password });
    if (!result.ok) { say(errorText(result), "error"); return; }
    form.reset();
    if (location.hash) history.replaceState(null, "", location.pathname);
    await loadAccount();
  });

  bind("form-register", async (form, data) => {
    const result = await call("/v1/account/register", { name: data.name, email: data.email, password: data.password });
    if (!result.ok) { say(errorText(result), "error"); return; }
    form.reset();
    location.hash = "entrar";
    say("Enviamos um e-mail para confirmar o endereço. Abra o link dele e depois entre aqui.", "info");
  });

  bind("form-forgot", async (form, data) => {
    const result = await call("/v1/account/forgot", { email: data.email });
    if (!result.ok) { say(errorText(result), "error"); return; }
    form.reset();
    location.hash = "entrar";
    say("Se houver uma conta com esse e-mail, enviamos um endereço para criar uma nova senha. Ele vale por 1 hora.", "info");
  });

  bind("form-reset", async (form, data) => {
    const result = await call("/v1/account/reset", { token: resetToken, password: data.password });
    if (!result.ok) { say(errorText(result), "error"); return; }
    form.reset();
    resetToken = null;
    showAuth("login");
    say("Senha trocada. Entre com a nova senha.", "");
  });

  byId("logout").addEventListener("click", async () => {
    await call("/v1/account/logout", {}).catch(() => null);
    current = null;
    catalog = null;
    showAuth("login");
    say("Você saiu da conta.", "info");
  });

  async function route() {
    const hash = location.hash.slice(1);
    // Codes from e-mails arrive after "#", which the browser never sends to any server. Remove them at once.
    if (hash.startsWith("confirmar=") || hash.startsWith("nova-senha=")) {
      history.replaceState(null, "", location.pathname);
    }
    if (hash.startsWith("confirmar=")) {
      const result = await call("/v1/account/verify", { token: hash.slice(10) });
      showAuth("login");
      if (result.ok) say("E-mail confirmado. Agora é só entrar.", "");
      else say(errorText(result), "error");
      return;
    }
    if (hash.startsWith("nova-senha=")) {
      resetToken = hash.slice(11);
      showAuth("reset");
      return;
    }
    if (hash === "criar") { showAuth("register"); return; }
    if (hash === "esqueci") { showAuth("forgot"); return; }
    // Back from Mercado Pago: its parameters only say that we should check; the server asks Mercado Pago itself.
    const params = new URLSearchParams(location.search);
    const returning = params.get("retorno") === "pagamento";
    if (returning) history.replaceState(null, "", location.pathname);
    if (await loadAccount().catch(() => false)) {
      if (returning) await confirmPayment(true);
      return;
    }
    showAuth("login");
    if (returning) say("Entre para ver a situação do pagamento.", "info");
  }

  window.addEventListener("hashchange", () => { say(""); route(); });
  route();
})();
`;

const ASSETS: Record<string, { body: string; type: string }> = {
  "/conta": { body: HTML, type: "text/html; charset=utf-8" },
  "/conta/": { body: HTML, type: "text/html; charset=utf-8" },
  "/conta/app.css": { body: CSS, type: "text/css; charset=utf-8" },
  "/conta/app.js": { body: JS, type: "text/javascript; charset=utf-8" }
};
