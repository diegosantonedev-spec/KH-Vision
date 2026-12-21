using System.Net;

namespace KHvision.Engine.Network;

/// <summary>
/// Risorse HTML/CSS/JS embedded 100% offline per il micro-server Web-Remote &amp; Tally Light.
/// Estetica Broadcast Dark Matte coerente con KHvision, zero CDN o font esterni.
/// </summary>
internal static class WebRemoteHtmlAssets
{
    public static string BuildLoginHtml(string? errorMessage = null)
    {
        string errorBlock = string.IsNullOrWhiteSpace(errorMessage)
            ? string.Empty
            : $"<div class=\"err\" role=\"alert\">{WebUtility.HtmlEncode(errorMessage)}</div>";

        return """
<!DOCTYPE html>
<html lang="it">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover">
<meta name="theme-color" content="#111214">
<meta name="apple-mobile-web-app-capable" content="yes">
<title>KHvision · Accesso Web Remote</title>
<style>
*{box-sizing:border-box;margin:0;padding:0}
html,body{height:100%;background:#111214;color:#E6E8EC;font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,Helvetica,Arial,sans-serif;-webkit-tap-highlight-color:transparent}
body{display:flex;align-items:center;justify-content:center;padding:20px}
.card{width:100%;max-width:360px;background:#181A1E;border:1px solid #2E323B;border-radius:4px;padding:24px 20px}
.brand{display:flex;align-items:center;justify-content:space-between;margin-bottom:18px;padding-bottom:14px;border-bottom:1px solid #2E323B}
.logo{font-weight:800;font-size:18px;letter-spacing:.06em;color:#E6E8EC}
.badge{font-family:ui-monospace,SFMono-Regular,Consolas,monospace;font-size:10px;font-weight:700;letter-spacing:.08em;color:#8E95A2;background:#22252B;border:1px solid #2E323B;border-radius:2px;padding:4px 7px}
.hint{font-size:13px;color:#8E95A2;line-height:1.45;margin-bottom:16px}
.err{background:#351618;border:1px solid #EF4444;color:#FCA5A5;border-radius:3px;padding:10px 12px;font-size:13px;font-weight:600;margin-bottom:14px}
label{display:block;font-size:11px;font-weight:700;letter-spacing:.08em;color:#8E95A2;margin-bottom:6px;text-transform:uppercase}
input[name="pin"]{width:100%;height:52px;background:#111214;color:#E6E8EC;border:1px solid #2E323B;border-radius:3px;text-align:center;font-family:ui-monospace,SFMono-Regular,Consolas,monospace;font-size:26px;font-weight:700;letter-spacing:.35em;padding:0 12px;outline:none}
input[name="pin"]:focus{border-color:#22C55E}
button{width:100%;height:50px;margin-top:16px;background:#132A1C;color:#22C55E;border:1px solid #22C55E;border-radius:3px;font-size:15px;font-weight:800;letter-spacing:.1em;cursor:pointer;touch-action:manipulation}
button:active{background:#22C55E;color:#111214}
.foot{margin-top:14px;font-size:11px;color:#8E95A2;text-align:center}
</style>
</head>
<body>
<main class="card">
  <div class="brand">
    <span class="logo">KHvision</span>
    <span class="badge">WEB REMOTE · TALLY</span>
  </div>
  <p class="hint">Inserisci il PIN a 6 cifre mostrato su KHvision oppure scansiona il QR Code dalla console di regia.</p>
  __ERROR_BLOCK__
  <form method="POST" action="/login" autocomplete="off">
    <label for="pin">PIN Sessione (6 cifre)</label>
    <input id="pin" name="pin" type="password" inputmode="numeric" pattern="[0-9]*" maxlength="6" autocomplete="one-time-code" placeholder="••••••" required autofocus>
    <button type="submit">ACCEDI</button>
  </form>
  <p class="foot">Rete Locale (LAN) · Sessione protetta in RAM</p>
</main>
</body>
</html>
""".Replace("__ERROR_BLOCK__", errorBlock, StringComparison.Ordinal);
    }

    public static string BuildMainAppHtml(string csrfToken)
    {
        string safeCsrf = WebUtility.HtmlEncode(csrfToken);

        return """
<!DOCTYPE html>
<html lang="it">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover">
<meta name="theme-color" content="#111214">
<meta name="apple-mobile-web-app-capable" content="yes">
<meta name="khv-csrf" content="__CSRF_TOKEN__">
<title>KHvision · Tally &amp; Regia</title>
<style>
*{box-sizing:border-box;margin:0;padding:0}
html,body{height:100%;height:100dvh;background:#111214;color:#E6E8EC;font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,Helvetica,Arial,sans-serif;-webkit-tap-highlight-color:transparent;overscroll-behavior:none}
button,select{font-family:inherit;touch-action:manipulation}
.app{display:flex;flex-direction:column;height:100%;height:100dvh;padding-top:env(safe-area-inset-top);padding-bottom:env(safe-area-inset-bottom)}
.topbar{display:flex;align-items:center;justify-content:space-between;gap:8px;padding:8px 12px;background:#181A1E;border-bottom:1px solid #2E323B;flex-shrink:0}
.brand{display:flex;align-items:center;gap:8px;min-width:0}
.brand-name{font-weight:800;font-size:15px;letter-spacing:.05em}
.conn{font-family:ui-monospace,SFMono-Regular,Consolas,monospace;font-size:10px;font-weight:700;letter-spacing:.06em;padding:4px 8px;border-radius:2px;border:1px solid #2E323B;background:#22252B;color:#8E95A2;white-space:nowrap}
.conn.ok{background:#132A1C;border-color:#22C55E;color:#22C55E}
.conn.warn{background:#35250D;border-color:#F59E0B;color:#F59E0B}
.conn.err{background:#351618;border-color:#EF4444;color:#FCA5A5}
.top-right{display:flex;align-items:center;gap:6px}
.logout-btn{height:28px;padding:0 10px;background:#22252B;color:#8E95A2;border:1px solid #2E323B;border-radius:2px;font-size:11px;font-weight:700;cursor:pointer}
.logout-btn:active{background:#2B2F37;color:#E6E8EC}

.tabs{display:grid;grid-template-columns:1fr 1fr;background:#181A1E;border-bottom:1px solid #2E323B;flex-shrink:0}
.tab{height:48px;background:transparent;color:#8E95A2;border:none;border-bottom:3px solid transparent;font-size:14px;font-weight:800;letter-spacing:.1em;cursor:pointer}
.tab.active{color:#E6E8EC;background:#1E2127;border-bottom-color:#22C55E}

.expired-bar{display:none;align-items:center;justify-content:space-between;gap:10px;padding:10px 12px;background:#351618;border-bottom:1px solid #EF4444;color:#FCA5A5;font-size:12px;font-weight:700;flex-shrink:0}
.expired-bar.show{display:flex}
.expired-bar a{padding:6px 12px;background:#EF4444;color:#FFFFFF;text-decoration:none;border-radius:2px;font-size:11px;font-weight:800;white-space:nowrap}

.panel{display:none;flex:1;min-height:0;overflow:hidden}
.panel.active{display:flex;flex-direction:column}

/* TAB TALLY */
.tally-controls{display:flex;align-items:center;gap:8px;padding:10px 12px;background:#181A1E;border-bottom:1px solid #2E323B;flex-shrink:0}
.tally-controls label{font-size:11px;font-weight:700;color:#8E95A2;letter-spacing:.06em;white-space:nowrap}
.tally-select{flex:1;min-width:0;height:40px;background:#111214;color:#E6E8EC;border:1px solid #2E323B;border-radius:3px;padding:0 10px;font-size:15px;font-weight:700}
.tally-screen{flex:1;display:flex;flex-direction:column;align-items:center;justify-content:center;text-align:center;padding:20px;background:#111214;transition:background-color .12s linear;user-select:none}
.tally-screen.state-live{background:#DC2626;color:#FFFFFF}
.tally-screen.state-pvw{background:#16A34A;color:#FFFFFF}
.tally-screen.state-ftb{background:#1E160A;color:#F59E0B;box-shadow:inset 0 0 0 6px #F59E0B}
.tally-screen.state-standby{background:#111214;color:#E6E8EC}
.tally-main{font-size:clamp(42px,13vw,92px);font-weight:900;letter-spacing:.06em;line-height:1.05}
.tally-sub{margin-top:12px;font-family:ui-monospace,SFMono-Regular,Consolas,monospace;font-size:clamp(16px,4.5vw,26px);font-weight:800;letter-spacing:.08em;padding:5px 14px;border-radius:3px;background:rgba(0,0,0,.28);display:none}
.tally-sub.show{display:inline-block}
.tally-src{margin-top:18px;font-size:clamp(18px,5vw,30px);font-weight:700;opacity:.95;max-width:92%;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.tally-warn{margin-top:12px;font-family:ui-monospace,SFMono-Regular,Consolas,monospace;font-size:12px;font-weight:800;letter-spacing:.08em;padding:5px 10px;border-radius:2px;background:#35250D;border:1px solid #F59E0B;color:#F59E0B;display:none}
.tally-warn.show{display:inline-block}
.tally-footer{display:flex;align-items:center;justify-content:space-between;gap:10px;padding:10px 12px;background:#181A1E;border-top:1px solid #2E323B;flex-shrink:0}
.fs-btn{height:40px;padding:0 14px;background:#22252B;color:#E6E8EC;border:1px solid #2E323B;border-radius:3px;font-size:12px;font-weight:800;letter-spacing:.06em;cursor:pointer}
.fs-btn:active{background:#2B2F37}
.wl-pill{font-family:ui-monospace,SFMono-Regular,Consolas,monospace;font-size:10px;font-weight:700;color:#8E95A2;padding:5px 8px;background:#111214;border:1px solid #2E323B;border-radius:2px;white-space:nowrap}
.wl-pill.on{color:#22C55E;border-color:#22C55E;background:#132A1C}

/* TAB REGIA */
.regia-scroll{flex:1;overflow-y:auto;padding:10px 12px 14px;display:flex;flex-direction:column;gap:10px}
.readonly-banner{display:none;background:#35250D;border:1px solid #F59E0B;border-radius:3px;padding:10px 12px;color:#F59E0B}
.readonly-banner.show{display:block}
.readonly-title{font-size:13px;font-weight:800;letter-spacing:.03em}
.readonly-desc{font-size:11.5px;color:#FCD34D;margin-top:3px;line-height:1.35}

.bus-strip{display:grid;grid-template-columns:1fr 1fr;gap:8px}
.bus-box{background:#181A1E;border:1px solid #2E323B;border-radius:3px;padding:8px 10px;min-width:0}
.bus-box.pvw{border-color:#22C55E;background:#132A1C}
.bus-box.pgm{border-color:#EF4444;background:#351618}
.bus-box.ftb{border-color:#F59E0B;background:#35250D}
.bus-lbl{font-family:ui-monospace,SFMono-Regular,Consolas,monospace;font-size:10px;font-weight:800;letter-spacing:.08em;opacity:.85}
.bus-box.pvw .bus-lbl{color:#22C55E}
.bus-box.pgm .bus-lbl{color:#EF4444}
.bus-box.ftb .bus-lbl{color:#F59E0B}
.bus-val{font-size:14px;font-weight:800;color:#E6E8EC;margin-top:2px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}

.kht-strip{display:none;align-items:center;justify-content:space-between;gap:10px;background:#181A1E;border:1px solid #2E323B;border-radius:3px;padding:8px 10px}
.kht-strip.show{display:flex}
.kht-strip.warn{background:#35250D;border-color:#F59E0B;color:#F59E0B}
.kht-strip.over{background:#351618;border-color:#EF4444;color:#FCA5A5}
.kht-time{font-family:ui-monospace,SFMono-Regular,Consolas,monospace;font-size:20px;font-weight:800;white-space:nowrap}
.kht-part{font-size:12px;font-weight:600;color:#E6E8EC;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;text-align:right}

.sec-title{font-size:10px;font-weight:800;letter-spacing:.08em;color:#8E95A2;text-transform:uppercase}
.src-grid{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:8px}
@media (min-width:600px){.src-grid{grid-template-columns:repeat(3,minmax(0,1fr))}}
.src-btn{min-height:58px;padding:8px 10px;background:#181A1E;color:#E6E8EC;border:2px solid #2E323B;border-radius:3px;text-align:left;display:flex;flex-direction:column;justify-content:space-between;gap:5px;cursor:pointer}
.src-btn:active{background:#2B2F37}
.src-btn.is-pvw{border-color:#22C55E;background:#132A1C}
.src-btn.is-pgm{border-color:#EF4444;background:#351618}
.src-btn:disabled{opacity:.48;cursor:not-allowed}
.src-name{font-size:13px;font-weight:800;line-height:1.2;overflow:hidden;text-overflow:ellipsis;display:-webkit-box;-webkit-line-clamp:2;-webkit-box-orient:vertical}
.src-meta{display:flex;align-items:center;justify-content:space-between;gap:4px;font-family:ui-monospace,SFMono-Regular,Consolas,monospace;font-size:9.5px;color:#8E95A2}
.pill{padding:1px 5px;border-radius:2px;font-weight:800}
.pill-pvw{background:#22C55E;color:#111214}
.pill-pgm{background:#EF4444;color:#FFFFFF}
.pill-pip{background:#3B82F6;color:#FFFFFF}
.pill-off{background:#F59E0B;color:#111214}

.media-bar{display:none;align-items:center;justify-content:space-between;gap:8px;background:#181A1E;border:1px solid #2E323B;border-radius:3px;padding:8px 10px}
.media-bar.show{display:flex}
.media-info{min-width:0;flex:1}
.media-name{font-size:12px;font-weight:700;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.media-tc{font-family:ui-monospace,SFMono-Regular,Consolas,monospace;font-size:11px;color:#8E95A2;margin-top:2px}
.media-btns{display:flex;gap:6px;flex-shrink:0}
.m-btn{height:38px;padding:0 12px;background:#22252B;color:#E6E8EC;border:1px solid #3A3F4B;border-radius:3px;font-size:11px;font-weight:800;cursor:pointer}
.m-btn.playing{background:#132A1C;border-color:#22C55E;color:#22C55E}
.m-btn:disabled{opacity:.45}

.action-dock{flex-shrink:0;background:#181A1E;border-top:1px solid #2E323B;padding:10px 12px;display:flex;flex-direction:column;gap:8px}
.row-primary{display:grid;grid-template-columns:1fr 1fr;gap:8px}
.row-secondary{display:grid;grid-template-columns:repeat(4,1fr);gap:6px}
.act-btn{border-radius:3px;font-weight:900;letter-spacing:.06em;cursor:pointer;border:1px solid #3A3F4B;background:#22252B;color:#E6E8EC;display:flex;flex-direction:column;align-items:center;justify-content:center}
.act-btn:active{background:#2B2F37}
.act-btn:disabled{opacity:.42;cursor:not-allowed}
.act-big{height:56px;font-size:16px}
.act-big small{font-family:ui-monospace,SFMono-Regular,Consolas,monospace;font-size:10px;font-weight:700;color:#8E95A2;margin-top:2px}
.act-big.fading{background:#351618;border-color:#EF4444;color:#FFFFFF}
.act-big.fading:disabled{opacity:.92;background:#351618;border-color:#EF4444;color:#FFFFFF}
.act-small{height:44px;font-size:11px;padding:0 4px}
.act-ftb{color:#F59E0B;border-color:#5A4218;background:#1C1914}
.act-ftb.on{background:#F59E0B;color:#111214;border-color:#FCD34D}
.act-onair.on{background:#EF4444;color:#FFFFFF;border-color:#F87171}
.act-mute.on{background:#F59E0B;color:#111214;border-color:#FCD34D}
.cmd-toast{display:none;font-size:11px;font-weight:700;color:#F59E0B;text-align:center}
.cmd-toast.show{display:block}
</style>
</head>
<body>
<div class="app">
  <header class="topbar">
    <div class="brand">
      <span class="brand-name">KHvision</span>
      <span id="connBadge" class="conn">CONNESSIONE...</span>
    </div>
    <div class="top-right">
      <button id="logoutBtn" class="logout-btn" type="button">ESCI</button>
    </div>
  </header>

  <nav class="tabs" role="tablist">
    <button id="tabTallyBtn" class="tab active" type="button" role="tab">TALLY</button>
    <button id="tabRegiaBtn" class="tab" type="button" role="tab">REGIA</button>
  </nav>

  <div id="expiredBar" class="expired-bar">
    <span>Sessione scaduta o PIN rigenerato.</span>
    <a href="/login">ACCEDI</a>
  </div>

  <!-- TAB TALLY -->
  <section id="tallyPanel" class="panel active">
    <div class="tally-controls">
      <label for="tallySelect">CAMERA / SORGENTE</label>
      <select id="tallySelect" class="tally-select"></select>
    </div>
    <div id="tallyScreen" class="tally-screen state-standby">
      <div id="tallyMain" class="tally-main">STAND-BY</div>
      <div id="tallySub" class="tally-sub"></div>
      <div id="tallySrcName" class="tally-src">Seleziona sorgente</div>
      <div id="tallyWarn" class="tally-warn">SEGNALE PERSO</div>
    </div>
    <div class="tally-footer">
      <button id="fsBtn" class="fs-btn" type="button">SCHERMO INTERO</button>
      <span id="wlBadge" class="wl-pill">WAKE LOCK: ...</span>
    </div>
  </section>

  <!-- TAB REGIA -->
  <section id="regiaPanel" class="panel">
    <div class="regia-scroll">
      <div id="readonlyBanner" class="readonly-banner">
        <div class="readonly-title">Modalità Sola Lettura — Solo Tally attivo</div>
        <div class="readonly-desc">I comandi remoti sono disabilitati su KHvision. Abilita "Consenti Comandi Regia" dalla console per sbloccare il telecomando.</div>
      </div>

      <div class="bus-strip">
        <div class="bus-box pvw">
          <div class="bus-lbl">PREVIEW (PVW)</div>
          <div id="pvwName" class="bus-val">—</div>
        </div>
        <div id="pgmBox" class="bus-box pgm">
          <div id="pgmLbl" class="bus-lbl">PROGRAM (PGM)</div>
          <div id="pgmName" class="bus-val">—</div>
        </div>
      </div>

      <div id="khtStrip" class="kht-strip">
        <span id="khtTime" class="kht-time">--:--</span>
        <span id="khtPart" class="kht-part"></span>
      </div>

      <div class="sec-title">Invia Sorgente in Preview</div>
      <div id="srcGrid" class="src-grid"></div>

      <div id="mediaBar" class="media-bar">
        <div class="media-info">
          <div id="mediaName" class="media-name"></div>
          <div id="mediaTc" class="media-tc"></div>
        </div>
        <div class="media-btns">
          <button id="mediaPlayBtn" class="m-btn" type="button">PLAY</button>
          <button id="mediaStopBtn" class="m-btn" type="button">STOP</button>
        </div>
      </div>
    </div>

    <div class="action-dock">
      <div id="cmdToast" class="cmd-toast"></div>
      <div class="row-primary">
        <button id="btnCut" class="act-btn act-big" type="button">CUT<small>TAGLIO</small></button>
        <button id="btnFade" class="act-btn act-big" type="button">FADE<small id="fadeMsLbl">500ms</small></button>
      </div>
      <div class="row-secondary">
        <button id="btnFtb" class="act-btn act-small act-ftb" type="button">FTB</button>
        <button id="btnDsk" class="act-btn act-small act-onair" type="button">DSK</button>
        <button id="btnPip" class="act-btn act-small act-onair" type="button">PiP</button>
        <button id="btnMute" class="act-btn act-small act-mute" type="button">MUTE PGM</button>
      </div>
    </div>
  </section>
</div>

<script>
(function(){
  "use strict";
  var csrfMeta = document.querySelector('meta[name="khv-csrf"]');
  var CSRF = csrfMeta ? csrfMeta.getAttribute('content') || '' : '';
  var STORAGE_SRC = 'khv_tally_source_id';
  var STORAGE_TAB = 'khv_active_tab';

  var lastEtag = null;
  var lastState = null;
  var selectedTallyId = localStorage.getItem(STORAGE_SRC) || '';
  var sessionExpired = false;
  var pollTimer = null;
  var toastTimer = null;
  var wakeLock = null;
  var sourceListSig = '';
  var regiaGridSig = '';

  var connBadge = document.getElementById('connBadge');
  var expiredBar = document.getElementById('expiredBar');
  var tabTallyBtn = document.getElementById('tabTallyBtn');
  var tabRegiaBtn = document.getElementById('tabRegiaBtn');
  var tallyPanel = document.getElementById('tallyPanel');
  var regiaPanel = document.getElementById('regiaPanel');

  var tallySelect = document.getElementById('tallySelect');
  var tallyScreen = document.getElementById('tallyScreen');
  var tallyMain = document.getElementById('tallyMain');
  var tallySub = document.getElementById('tallySub');
  var tallySrcName = document.getElementById('tallySrcName');
  var tallyWarn = document.getElementById('tallyWarn');
  var fsBtn = document.getElementById('fsBtn');
  var wlBadge = document.getElementById('wlBadge');

  var readonlyBanner = document.getElementById('readonlyBanner');
  var pvwName = document.getElementById('pvwName');
  var pgmBox = document.getElementById('pgmBox');
  var pgmLbl = document.getElementById('pgmLbl');
  var pgmName = document.getElementById('pgmName');
  var khtStrip = document.getElementById('khtStrip');
  var khtTime = document.getElementById('khtTime');
  var khtPart = document.getElementById('khtPart');
  var srcGrid = document.getElementById('srcGrid');
  var mediaBar = document.getElementById('mediaBar');
  var mediaName = document.getElementById('mediaName');
  var mediaTc = document.getElementById('mediaTc');
  var mediaPlayBtn = document.getElementById('mediaPlayBtn');
  var mediaStopBtn = document.getElementById('mediaStopBtn');
  var btnCut = document.getElementById('btnCut');
  var btnFade = document.getElementById('btnFade');
  var fadeMsLbl = document.getElementById('fadeMsLbl');
  var btnFtb = document.getElementById('btnFtb');
  var btnDsk = document.getElementById('btnDsk');
  var btnPip = document.getElementById('btnPip');
  var btnMute = document.getElementById('btnMute');
  var cmdToast = document.getElementById('cmdToast');

  function setTab(name){
    var isTally = name !== 'regia';
    tabTallyBtn.classList.toggle('active', isTally);
    tabRegiaBtn.classList.toggle('active', !isTally);
    tallyPanel.classList.toggle('active', isTally);
    regiaPanel.classList.toggle('active', !isTally);
    try { localStorage.setItem(STORAGE_TAB, isTally ? 'tally' : 'regia'); } catch(e){}
  }

  tabTallyBtn.addEventListener('click', function(){ setTab('tally'); requestWakeLock(); });
  tabRegiaBtn.addEventListener('click', function(){ setTab('regia'); });
  try {
    var savedTab = localStorage.getItem(STORAGE_TAB);
    if (savedTab === 'regia') setTab('regia');
  } catch(e){}

  tallySelect.addEventListener('change', function(){
    selectedTallyId = tallySelect.value || '';
    try { localStorage.setItem(STORAGE_SRC, selectedTallyId); } catch(e){}
    if (lastState) renderTally(lastState);
    requestWakeLock();
  });

  document.getElementById('logoutBtn').addEventListener('click', function(){
    fetch('/logout', { method: 'POST', credentials: 'same-origin' })
      .finally(function(){ window.location.href = '/login'; });
  });

  function updateFullscreenButton(){
    if (!document.documentElement.requestFullscreen){
      fsBtn.style.display = 'none';
      return;
    }
    fsBtn.textContent = document.fullscreenElement ? 'ESCI SCHERMO INTERO' : 'SCHERMO INTERO';
  }
  if (!document.documentElement.requestFullscreen){
    fsBtn.style.display = 'none';
  } else {
    fsBtn.addEventListener('click', function(){
      requestWakeLock();
      if (document.fullscreenElement){
        document.exitFullscreen().catch(function(){});
      } else {
        document.documentElement.requestFullscreen().catch(function(){});
      }
    });
    document.addEventListener('fullscreenchange', updateFullscreenButton);
  }

  function updateWakeLockBadge(active, unsupported){
    if (unsupported){
      wlBadge.textContent = 'WAKE LOCK: N/D';
      wlBadge.classList.remove('on');
      return;
    }
    wlBadge.textContent = active ? 'SCHERMO ATTIVO' : 'WAKE LOCK: OFF';
    wlBadge.classList.toggle('on', !!active);
  }

  function requestWakeLock(){
    if (!('wakeLock' in navigator) || !navigator.wakeLock){
      updateWakeLockBadge(false, true);
      return;
    }
    if (wakeLock !== null) return;
    navigator.wakeLock.request('screen').then(function(sentinel){
      wakeLock = sentinel;
      updateWakeLockBadge(true, false);
      sentinel.addEventListener('release', function(){
        wakeLock = null;
        updateWakeLockBadge(false, false);
      });
    }).catch(function(){
      updateWakeLockBadge(false, false);
    });
  }
  document.addEventListener('visibilitychange', function(){
    if (document.visibilityState === 'visible') requestWakeLock();
  });
  document.addEventListener('click', function(){ requestWakeLock(); }, { passive: true });
  requestWakeLock();

  function setConnState(kind, text){
    connBadge.className = 'conn ' + kind;
    connBadge.textContent = text;
  }

  function showToast(msg){
    cmdToast.textContent = msg;
    cmdToast.classList.add('show');
    clearTimeout(toastTimer);
    toastTimer = setTimeout(function(){ cmdToast.classList.remove('show'); }, 2200);
  }

  function sendCmd(cmd, sourceId){
    if (sessionExpired) return;
    if (!lastState || !lastState.allowRemoteCommands){
      showToast('Modalità sola lettura: comandi disabilitati su KHvision');
      return;
    }
    var payload = sourceId ? { cmd: cmd, sourceId: sourceId } : { cmd: cmd };
    fetch('/api/cmd', {
      method: 'POST',
      credentials: 'same-origin',
      headers: {
        'Content-Type': 'application/json',
        'X-KHV-CSRF': CSRF
      },
      body: JSON.stringify(payload)
    }).then(function(res){
      if (res.status === 401){
        markSessionExpired();
        return;
      }
      if (res.status === 403){
        showToast('Comandi remoti non consentiti (modalità sola lettura)');
        return;
      }
      if (!res.ok){
        showToast('Comando rifiutato (' + res.status + ')');
        return;
      }
      schedulePoll(40);
    }).catch(function(){
      showToast('Errore di rete durante l\'invio del comando');
    });
  }

  btnCut.addEventListener('click', function(){ sendCmd('cut'); });
  btnFade.addEventListener('click', function(){ sendCmd('fade'); });
  btnFtb.addEventListener('click', function(){ sendCmd('ftb'); });
  btnDsk.addEventListener('click', function(){ sendCmd('dsk_toggle'); });
  btnPip.addEventListener('click', function(){ sendCmd('pip_toggle'); });
  btnMute.addEventListener('click', function(){ sendCmd('pgm_mute'); });
  mediaPlayBtn.addEventListener('click', function(){ sendCmd('media_playpause'); });
  mediaStopBtn.addEventListener('click', function(){ sendCmd('media_stop'); });

  function findSourceName(sources, id){
    if (!id || !sources) return '—';
    for (var i = 0; i < sources.length; i++){
      if (sources[i].id === id) return sources[i].name;
    }
    return '—';
  }

  function syncTallySelector(sources){
    var sig = sources.map(function(s){ return s.id + '|' + s.name; }).join(';');
    if (sig === sourceListSig) return;
    sourceListSig = sig;

    var prev = selectedTallyId;
    tallySelect.innerHTML = '';
    var emptyOpt = document.createElement('option');
    emptyOpt.value = '';
    emptyOpt.textContent = '— Seleziona sorgente —';
    tallySelect.appendChild(emptyOpt);

    var foundPrev = false;
    for (var i = 0; i < sources.length; i++){
      var s = sources[i];
      var opt = document.createElement('option');
      opt.value = s.id;
      opt.textContent = s.name;
      tallySelect.appendChild(opt);
      if (s.id === prev) foundPrev = true;
    }

    if (foundPrev){
      tallySelect.value = prev;
    } else if (!prev && sources.length > 0){
      var firstUser = null;
      for (var j = 0; j < sources.length; j++){
        if (!sources[j].isSystemSource){ firstUser = sources[j]; break; }
      }
      var autoSrc = firstUser || sources[0];
      selectedTallyId = autoSrc.id;
      tallySelect.value = selectedTallyId;
    } else {
      tallySelect.value = '';
    }
  }

  function renderTally(st){
    var sources = st.sources || [];
    syncTallySelector(sources);

    var sid = selectedTallyId;
    var src = null;
    for (var i = 0; i < sources.length; i++){
      if (sources[i].id === sid){ src = sources[i]; break; }
    }

    var isPgm = !!sid && sid === st.programSourceId;
    var isPipLive = !!sid && st.includePipInTally && st.isPipOnAir && sid === st.pipSourceId;
    var isPvw = !!sid && sid === st.previewSourceId;
    var isOnAir = isPgm || isPipLive;

    tallyScreen.classList.remove('state-live','state-pvw','state-ftb','state-standby');
    tallySub.classList.remove('show');
    tallySub.textContent = '';

    if (st.isFtbActive && isOnAir){
      tallyScreen.classList.add('state-ftb');
      tallyMain.textContent = 'FTB · NERO';
      tallySub.textContent = isPipLive && !isPgm ? 'PROGRAM OSCURATO · PiP' : 'PROGRAM OSCURATO';
      tallySub.classList.add('show');
    } else if (isOnAir){
      tallyScreen.classList.add('state-live');
      tallyMain.textContent = 'IN ONDA';
      if (isPipLive && isPgm){
        tallySub.textContent = 'LIVE · PGM + PiP';
        tallySub.classList.add('show');
      } else if (isPipLive){
        tallySub.textContent = 'LIVE · PiP';
        tallySub.classList.add('show');
      }
    } else if (isPvw){
      tallyScreen.classList.add('state-pvw');
      tallyMain.textContent = 'ANTEPRIMA';
      if (st.isFtbActive){
        tallySub.textContent = 'FTB ATTIVO SU PGM';
        tallySub.classList.add('show');
      }
    } else {
      tallyScreen.classList.add('state-standby');
      tallyMain.textContent = 'STAND-BY';
      if (st.isFtbActive){
        tallySub.textContent = 'FTB · NERO SU PGM';
        tallySub.classList.add('show');
      }
    }

    tallySrcName.textContent = src ? src.name : 'Seleziona sorgente dal menu';
    tallyWarn.classList.toggle('show', !!(src && src.isSignalLost));
  }

  function renderRegia(st){
    var sources = st.sources || [];
    var canCmd = !!st.allowRemoteCommands;

    readonlyBanner.classList.toggle('show', !canCmd);

    pvwName.textContent = findSourceName(sources, st.previewSourceId);
    pgmName.textContent = findSourceName(sources, st.programSourceId);
    pgmBox.classList.toggle('ftb', !!st.isFtbActive);
    pgmBox.classList.toggle('pgm', !st.isFtbActive);
    pgmLbl.textContent = st.isFtbActive ? 'PROGRAM · FTB NERO' : 'PROGRAM (PGM)';

    if (st.khTimer && st.khTimer.timeText){
      khtStrip.classList.add('show');
      khtStrip.classList.toggle('warn', !!st.khTimer.isWarning && !st.khTimer.isOvertime);
      khtStrip.classList.toggle('over', !!st.khTimer.isOvertime);
      khtTime.textContent = st.khTimer.timeText;
      khtPart.textContent = st.khTimer.partTitle || '';
    } else {
      khtStrip.classList.remove('show','warn','over');
    }

    var nextGridSig = canCmd + '|' + (st.previewSourceId || '') + '|' + (st.programSourceId || '') + '|' +
      (st.isPipOnAir ? (st.pipSourceId || '') : '') + '|' +
      sources.map(function(s){ return s.id + ':' + s.name + ':' + (s.isSignalLost ? 1 : 0) + ':' + (s.isPlaying ? 1 : 0); }).join(',');

    if (nextGridSig !== regiaGridSig){
      regiaGridSig = nextGridSig;
      srcGrid.innerHTML = '';
      for (var i = 0; i < sources.length; i++){
        var s = sources[i];
        var b = document.createElement('button');
        b.type = 'button';
        b.className = 'src-btn';
        if (s.id === st.programSourceId) b.classList.add('is-pgm');
        else if (s.id === st.previewSourceId) b.classList.add('is-pvw');
        b.disabled = !canCmd;
        (function(sourceId){
          b.addEventListener('click', function(){ sendCmd('preview', sourceId); });
        })(s.id);

        var nameEl = document.createElement('div');
        nameEl.className = 'src-name';
        nameEl.textContent = s.name;

        var metaEl = document.createElement('div');
        metaEl.className = 'src-meta';
        var kindEl = document.createElement('span');
        kindEl.textContent = s.kind || '';
        metaEl.appendChild(kindEl);

        var badges = document.createElement('span');
        badges.style.display = 'flex';
        badges.style.gap = '4px';
        if (s.id === st.programSourceId){
          var p1 = document.createElement('span'); p1.className = 'pill pill-pgm'; p1.textContent = 'PGM'; badges.appendChild(p1);
        } else if (s.id === st.previewSourceId){
          var p2 = document.createElement('span'); p2.className = 'pill pill-pvw'; p2.textContent = 'PVW'; badges.appendChild(p2);
        }
        if (st.isPipOnAir && s.id === st.pipSourceId){
          var p3 = document.createElement('span'); p3.className = 'pill pill-pip'; p3.textContent = 'PiP'; badges.appendChild(p3);
        }
        if (s.isSignalLost){
          var p4 = document.createElement('span'); p4.className = 'pill pill-off'; p4.textContent = 'OFFLINE'; badges.appendChild(p4);
        } else if (s.isPlaying){
          var p5 = document.createElement('span'); p5.className = 'pill pill-pvw'; p5.textContent = 'PLAY'; badges.appendChild(p5);
        }
        metaEl.appendChild(badges);

        b.appendChild(nameEl);
        b.appendChild(metaEl);
        srcGrid.appendChild(b);
      }
    }

    if (st.activeMedia){
      mediaBar.classList.add('show');
      mediaName.textContent = st.activeMedia.sourceName || 'Video';
      mediaTc.textContent = (st.activeMedia.elapsedText || '') + (st.activeMedia.remainingText ? '  (' + st.activeMedia.remainingText + ')' : '');
      mediaPlayBtn.textContent = st.activeMedia.isPlaying ? 'PAUSE' : 'PLAY';
      mediaPlayBtn.classList.toggle('playing', !!st.activeMedia.isPlaying);
      mediaPlayBtn.disabled = !canCmd;
      mediaStopBtn.disabled = !canCmd;
    } else {
      mediaBar.classList.remove('show');
    }

    btnCut.disabled = !canCmd;
    btnFade.disabled = !canCmd || !!st.isTransitioning;
    btnFade.classList.toggle('fading', !!st.isTransitioning);
    fadeMsLbl.textContent = (st.transitionDurationMs || 500) + 'ms';

    btnFtb.disabled = !canCmd;
    btnFtb.classList.toggle('on', !!st.isFtbActive);
    btnDsk.disabled = !canCmd;
    btnDsk.classList.toggle('on', !!st.isDskOnAir);
    btnPip.disabled = !canCmd;
    btnPip.classList.toggle('on', !!st.isPipOnAir);
    btnMute.disabled = !canCmd;
    btnMute.classList.toggle('on', !!st.pgmMuted);
    btnMute.textContent = st.pgmMuted ? 'PGM MUTO' : 'MUTE PGM';
  }

  function markSessionExpired(){
    sessionExpired = true;
    clearTimeout(pollTimer);
    setConnState('err', 'SESSIONE SCADUTA');
    expiredBar.classList.add('show');
  }

  function schedulePoll(ms){
    if (sessionExpired) return;
    clearTimeout(pollTimer);
    pollTimer = setTimeout(pollOnce, ms);
  }

  function pollOnce(){
    if (sessionExpired) return;
    var headers = {};
    if (lastEtag) headers['If-None-Match'] = lastEtag;

    var ctrl = typeof AbortController !== 'undefined' ? new AbortController() : null;
    var abortTimer = ctrl ? setTimeout(function(){ ctrl.abort(); }, 2200) : null;

    fetch('/api/state', {
      method: 'GET',
      credentials: 'same-origin',
      cache: 'no-store',
      headers: headers,
      signal: ctrl ? ctrl.signal : undefined
    }).then(function(res){
      if (abortTimer) clearTimeout(abortTimer);
      if (res.status === 401){
        markSessionExpired();
        return null;
      }
      if (res.status === 304){
        setConnState('ok', 'CONNESSO');
        schedulePoll(280);
        return null;
      }
      if (!res.ok){
        setConnState('warn', 'RICONNESSIONE...');
        schedulePoll(900);
        return null;
      }
      var et = res.headers.get('ETag');
      if (et) lastEtag = et;
      return res.json();
    }).then(function(data){
      if (!data) return;
      lastState = data;
      setConnState('ok', 'CONNESSO');
      renderTally(data);
      renderRegia(data);
      schedulePoll(280);
    }).catch(function(){
      if (abortTimer) clearTimeout(abortTimer);
      if (!sessionExpired){
        setConnState('warn', 'RICONNESSIONE...');
        schedulePoll(1000);
      }
    });
  }

  pollOnce();
})();
</script>
</body>
</html>
""".Replace("__CSRF_TOKEN__", safeCsrf, StringComparison.Ordinal);
    }
}
