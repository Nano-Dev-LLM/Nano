(function () {
  const el = (id) => document.getElementById(id);
  const cmdHistory = [];
  let histCursor = -1;
  let chatPresets = [];
  let streamingPresets = [];
  let activeConfirmId = null;
  let activeInputId = null;
  let countdownTimer = null;
  let currentSettings = {};
  let nativeMicSupported = false;

  // Hoisted tooltip state (declared above applyTheme/renderThemeControls to avoid TDZ)
  let tipEl = null;
  let tipAnchor = null;
  let tipTimer = null;
  let lastTipMouseAt = 0;

  // Hoisted TTS / WebSpeech fallback state
  let localTtsSpeaking = false;
  let localTtsEndedAt = 0;
  let ttsPreSuppressUntil = 0;
  let activeSpeechRec = null;
  let speechStartTimer = null;
  let speechWantActive = false;
  let speechDeferCount = 0;

  // Hoisted MCP Servers & Vector DB state + unified secret masking state
  let mcpServersState = [];
  let vectorDbsState = [];
  let chatKeyState = { value: "", hasSaved: false, maskedOrigin: false, dirty: false, cleared: false };
  let liveKeyState = { value: "", hasSaved: false, maskedOrigin: false, dirty: false, cleared: false };
  const pendingToolReqs = new Map();
  let lastPendingMcpId = "";
  let lastPendingVdbId = "";

  const DEFAULT_THEMES = [
    { id: "midnight", label: "Midnight Sky", bgHex: "#0B0E17", accentHex: "#38BDF8" },
    { id: "emerald", label: "Obsidian Emerald", bgHex: "#0B110F", accentHex: "#10B981" },
    { id: "nord", label: "Nordic Slate", bgHex: "#1B202B", accentHex: "#88C0D0" },
    { id: "light", label: "Daylight Pearl", bgHex: "#E2E8F0", accentHex: "#0284C7" }
  ];
  let themes = DEFAULT_THEMES.slice();
  let activeTheme = "midnight";

  // Tight control-anchored custom tooltip (#ns-tooltip)
  function ensureTipEl() {
    if (tipEl && tipEl.isConnected) return tipEl;
    let node = el("ns-tooltip");
    if (!node) {
      node = document.createElement("div");
      node.id = "ns-tooltip";
      node.className = "ns-tooltip hidden";
      node.setAttribute("role", "tooltip");
      document.body.appendChild(node);
    } else if (node.parentElement !== document.body) {
      document.body.appendChild(node);
    }
    tipEl = node;
    return tipEl;
  }

  function migrateTitleAttr(node) {
    if (!node || !node.hasAttribute || !node.hasAttribute("title")) return;
    const raw = String(node.getAttribute("title") || "").trim();
    node.removeAttribute("title");
    if (raw && !node.dataset.tooltip) node.dataset.tooltip = raw;
  }

  function hideTip() {
    if (tipTimer) { clearTimeout(tipTimer); tipTimer = null; }
    tipAnchor = null;
    const tip = tipEl || el("ns-tooltip");
    if (tip) {
      tip.classList.add("hidden");
      tip.style.visibility = "";
    }
  }

  function showTip(target) {
    if (!target || !target.isConnected || target.closest(".hidden")) { hideTip(); return; }
    migrateTitleAttr(target);
    const txt = String(target.dataset?.tooltip || "").trim();
    if (!txt) { hideTip(); return; }
    const r = target.getBoundingClientRect();
    if (r.width <= 0 || r.height <= 0) { hideTip(); return; }
    const tip = ensureTipEl();
    tip.textContent = txt;
    tip.style.left = "0px";
    tip.style.top = "0px";
    tip.style.visibility = "hidden";
    tip.classList.remove("hidden");
    const tw = tip.offsetWidth;
    const th = tip.offsetHeight;
    const vw = window.innerWidth || document.documentElement.clientWidth || 380;
    const vh = window.innerHeight || document.documentElement.clientHeight || 74;
    let top = r.bottom + 3;
    if (top + th > vh - 2) {
      const above = r.top - th - 3;
      if (above >= 2 || r.top >= (vh - r.bottom)) top = above;
    }
    top = Math.max(2, Math.min(vh - th - 2, top));
    const left = Math.max(4, Math.min(vw - tw - 4, r.left + (r.width - tw) / 2));
    tip.style.left = Math.round(left) + "px";
    tip.style.top = Math.round(top) + "px";
    tip.style.visibility = "";
    tipAnchor = target;
  }

  function scheduleTip(target) {
    if (!target || !target.isConnected || target.closest(".hidden")) { hideTip(); return; }
    migrateTitleAttr(target);
    const txt = String(target.dataset?.tooltip || "").trim();
    if (!txt) return;
    if (tipAnchor === target && tipEl && (!tipEl.classList.contains("hidden") || tipTimer)) return;
    hideTip();
    tipAnchor = target;
    tipTimer = setTimeout(() => {
      tipTimer = null;
      if (tipAnchor === target) showTip(target);
    }, 165);
  }

  function setTip(target, text) {
    if (!target) return;
    if (target.hasAttribute && target.hasAttribute("title")) target.removeAttribute("title");
    const val = String(text || "").trim();
    if (val) target.dataset.tooltip = val;
    else delete target.dataset.tooltip;
    if (tipAnchor === target && tipEl && !tipEl.classList.contains("hidden")) {
      if (val) showTip(target);
      else hideTip();
    }
  }

  // Cross-platform JS -> Host bridge:
  // 1. Windows WebView2 (window.chrome.webview.postMessage)
  // 2. Linux loopback WebSocket host (window.nanoskyHostSend)
  // 3. macOS / iOS / Android MAUI iframe queue (nanosky://bridge?m=)
  const bridgeQueue = [];
  let bridgeFlushing = false;
  let bridgeFrame = null;

  function flushBridgeQueue() {
    if (bridgeQueue.length === 0) { bridgeFlushing = false; return; }
    bridgeFlushing = true;
    const raw = bridgeQueue.shift();
    if (!bridgeFrame) {
      bridgeFrame = document.createElement("iframe");
      bridgeFrame.style.display = "none";
      document.documentElement.appendChild(bridgeFrame);
    }
    bridgeFrame.src = "nanosky://bridge?m=" + encodeURIComponent(raw);
    setTimeout(flushBridgeQueue, 12);
  }

  function post(payload) {
    try {
      if (payload && payload.type === "tts_state") {
        localTtsSpeaking = !!payload.speaking;
        if (localTtsSpeaking) ttsPreSuppressUntil = 0;
        else localTtsEndedAt = Date.now();
      }
      const raw = JSON.stringify(payload);
      if (window.chrome && window.chrome.webview && window.chrome.webview.postMessage) {
        window.chrome.webview.postMessage(raw);
        return;
      }
      if (typeof window.nanoskyHostSend === "function") {
        window.nanoskyHostSend(raw);
        return;
      }
      bridgeQueue.push(raw);
      if (!bridgeFlushing) flushBridgeQueue();
    } catch (_) {}
  }

  window.nanoskyPost = post;

  // Apply persisted theme immediately (avoids flicker on startup)
  function applyTheme(themeId, persistLocal) {
    const valid = themes.find((t) => t.id === String(themeId || "").toLowerCase()) || themes[0];
    activeTheme = valid.id;
    document.documentElement.dataset.theme = valid.id;
    const btn = el("btn-theme");
    if (btn) setTip(btn, `Switch Theme (${valid.label})`);
    const sel = el("theme-select");
    if (sel && sel.value !== valid.id) sel.value = valid.id;
    document.querySelectorAll(".theme-swatch").forEach((sw) => {
      sw.classList.toggle("selected", sw.dataset.themeId === valid.id);
    });
    if (persistLocal) {
      try { localStorage.setItem("nanosky-theme", valid.id); } catch (_) {}
    }
  }

  function renderThemeControls() {
    const box = el("theme-swatches");
    const sel = el("theme-select");
    if (box) {
      box.innerHTML = "";
      themes.forEach((t) => {
        const b = document.createElement("button");
        b.type = "button";
        b.className = "theme-swatch" + (t.id === activeTheme ? " selected" : "");
        b.dataset.themeId = t.id;
        setTip(b, t.label);
        b.setAttribute("aria-label", t.label);
        b.style.background = `linear-gradient(135deg, ${t.bgHex} 45%, ${t.accentHex} 55%)`;
        b.addEventListener("click", () => {
          applyTheme(t.id, true);
          redrawPad();
          post({ type: "set_theme", theme: t.id });
        });
        box.appendChild(b);
      });
    }
    if (sel) {
      sel.innerHTML = "";
      themes.forEach((t) => {
        const o = document.createElement("option");
        o.value = t.id;
        o.textContent = t.label;
        if (t.id === activeTheme) o.selected = true;
        sel.appendChild(o);
      });
    }
  }

  try {
    const saved = localStorage.getItem("nanosky-theme");
    if (saved) applyTheme(saved, false);
  } catch (_) {}
  renderThemeControls();

  // Startup tooltip sweep + lifecycle wiring
  ensureTipEl();
  document.querySelectorAll("[title]").forEach(migrateTitleAttr);

  document.addEventListener("mouseover", (e) => {
    const t = e.target?.closest?.("[title]");
    if (t) migrateTitleAttr(t);
  }, true);

  document.addEventListener("pointerover", (e) => {
    const t = e.target?.closest?.("[data-tooltip], [title]");
    if (!t || t.closest(".hidden")) return;
    migrateTitleAttr(t);
    scheduleTip(t);
  });

  document.addEventListener("pointerout", (e) => {
    const leaving = e.target?.closest?.("[data-tooltip], [title]");
    if (!leaving) return;
    const entering = e.relatedTarget?.closest?.("[data-tooltip], [title]");
    if (entering !== leaving) hideTip();
  });

  document.documentElement.addEventListener("pointerleave", hideTip);

  document.addEventListener("focusin", (e) => {
    const target = e.target;
    if (!target || !target.matches || !target.matches('button, [role="tab"]')) {
      hideTip();
      return;
    }
    if (target.closest(".hidden")) { hideTip(); return; }
    let isFocusVis = false;
    try { isFocusVis = !!target.matches(":focus-visible"); } catch (_) {}
    if (!isFocusVis && (Date.now() - lastTipMouseAt <= 250)) return;
    showTip(target);
  });

  document.addEventListener("focusout", hideTip);
  document.addEventListener("pointerdown", () => { lastTipMouseAt = Date.now(); hideTip(); }, true);
  document.addEventListener("keydown", () => hideTip(), true);
  document.addEventListener("scroll", hideTip, true);
  window.addEventListener("blur", hideTip);
  window.addEventListener("resize", hideTip);

  // Window drag handling for frameless desktop shells (uses screenX/screenY deltas to avoid drift)
  let dragging = false;
  let dragOriginX = 0;
  let dragOriginY = 0;
  let pendingDragDx = 0;
  let pendingDragDy = 0;
  let dragRaf = 0;

  document.addEventListener("pointerdown", (e) => {
    if (e.button !== 0) return;
    if (e.target.closest("button, input, select, textarea, label, a, [data-no-drag='true'], .modal-card")) return;
    if (!e.target.closest("[data-drag='true']")) return;
    dragging = true;
    dragOriginX = e.screenX;
    dragOriginY = e.screenY;
    pendingDragDx = 0;
    pendingDragDy = 0;
    document.body.classList.add("dragging");
    post({ type: "drag_start" });
  });

  window.addEventListener("pointermove", (e) => {
    if (!dragging) return;
    pendingDragDx = Math.round(e.screenX - dragOriginX);
    pendingDragDy = Math.round(e.screenY - dragOriginY);
    if (!dragRaf) {
      dragRaf = requestAnimationFrame(() => {
        dragRaf = 0;
        if (dragging) post({ type: "drag_move", dx: pendingDragDx, dy: pendingDragDy });
      });
    }
  });

  function stopDrag() {
    if (!dragging) return;
    dragging = false;
    document.body.classList.remove("dragging");
    if (dragRaf) { cancelAnimationFrame(dragRaf); dragRaf = 0; }
  }
  window.addEventListener("pointerup", stopDrag);
  window.addEventListener("pointercancel", stopDrag);

  function notifyResize() {
    const settingsOpen = !el("settings-panel").classList.contains("hidden");
    const historyOpen = !el("history-panel").classList.contains("hidden");
    const chatOpen = el("chat-panel") && !el("chat-panel").classList.contains("hidden");
    const actionsOpen = !el("actions-menu").classList.contains("hidden");
    const drawOpen = el("draw-backdrop") && !el("draw-backdrop").classList.contains("hidden");
    const noteOrMsgOpen =
      (el("annotation-backdrop") && !el("annotation-backdrop").classList.contains("hidden")) ||
      (el("message-backdrop") && !el("message-backdrop").classList.contains("hidden"));
    const modalOpen =
      !el("confirm-backdrop").classList.contains("hidden") ||
      !el("input-backdrop").classList.contains("hidden") ||
      !el("inspect-backdrop").classList.contains("hidden");

    if (drawOpen) post({ type: "resize_window", expanded: true, width: 480, height: 420 });
    else if (modalOpen) {
      let fw = 420, fh = 290;
      const inspOpen = el("inspect-backdrop") && !el("inspect-backdrop").classList.contains("hidden");
      const cfOpen = el("confirm-backdrop") && !el("confirm-backdrop").classList.contains("hidden");
      const inOpen = el("input-backdrop") && !el("input-backdrop").classList.contains("hidden");
      const calcFit = (txt, minW, minH, chromeW, chromeH, chW, lnH, pre, title) => {
        const lines = String(txt || "").replace(/\r/g, "").split("\n");
        const titleNeed = title ? Math.ceil(String(title).length * 7.6) + 120 : 0;
        let maxLen = 20;
        lines.forEach((l) => { if (l.length > maxLen) maxLen = l.length; });
        const w = Math.max(Math.max(200 + chromeW, minW), Math.min(820 + chromeW, Math.max(chromeW + Math.ceil(maxLen * chW) + 24, titleNeed)));
        const cpl = Math.max(24, Math.floor((w - chromeW) / chW));
        const wrapped = pre ? lines.length : lines.reduce((s, l) => s + Math.max(1, Math.ceil(l.length / cpl)), 0);
        const h = Math.max(Math.max(150 + chromeH, minH), Math.min(605 + chromeH, chromeH + Math.max(1, wrapped) * lnH + 20));
        return [w, h];
      };
      if (inspOpen) [fw, fh] = calcFit(el("insp-content")?.textContent, 360, 246, 68, 96, 7.2, 18, true, el("insp-title")?.textContent);
      else if (cfOpen) [fw, fh] = calcFit([el("cf-action")?.textContent, el("cf-app")?.textContent, el("cf-target")?.textContent, el("cf-reasons")?.textContent].join("\n"), 410, 276, 114, 190, 7.4, 20, false, el("cf-title")?.textContent);
      else if (inOpen) {
        const pTxt = el("in-prompt")?.textContent || "";
        const chLen = el("in-choices")?.children.length || 0;
        const choiceRows = chLen > 0 ? Math.max(1, Math.ceil(chLen / 3)) : 0;
        const ch = (pTxt.trim() ? 148 : 120) + choiceRows * 34;
        [fw, fh] = calcFit(pTxt, 280, 246 + choiceRows * 28, 68, ch, 7.4, 19, false, el("in-title")?.textContent);
      }
      post({ type: "resize_window", expanded: true, width: fw, height: fh });
    }
    else if (noteOrMsgOpen) {
      const msgActive = el("message-backdrop") && !el("message-backdrop").classList.contains("hidden");
      const activeText = (msgActive ? el("msg-body")?.textContent : el("ann-body")?.textContent) || "";
      const titleText = (msgActive ? el("msg-title")?.textContent : el("ann-title")?.textContent) || "";
      const lines = activeText.replace(/\r/g, "").split("\n");
      let maxLen = Math.max(20, titleText.length + 12);
      lines.forEach((l) => { if (l.length > maxLen) maxLen = l.length; });
      const fw = Math.max(268, Math.min(888, Math.max(84 + Math.ceil(maxLen * 7.6), Math.ceil(titleText.length * 7.6) + 120)));
      const cpl = Math.max(24, Math.floor((fw - 84) / 7.6));
      const estLines = lines.reduce((sum, s) => sum + Math.max(1, Math.ceil(s.length / cpl)), 0);
      const fh = Math.max(246, Math.min(705, 118 + Math.max(1, estLines) * 20));
      post({ type: "resize_window", expanded: true, width: fw, height: fh });
    }
    else if (settingsOpen) post({ type: "resize_window", expanded: true, width: 560, height: 495 });
    else if (chatOpen) post({ type: "resize_window", expanded: true, width: 500, height: 444 });
    else if (historyOpen) post({ type: "resize_window", expanded: true, width: 420, height: 340 });
    else if (actionsOpen) {
      const toastCount = el("toast-stack").children.length;
      const statusShown = el("status-strip") && !el("status-strip").classList.contains("hidden");
      const toastH = toastCount > 0 ? Math.max(toastCount * 50, (el("toast-stack")?.offsetHeight || 0) + 6) : 0;
      const extraH = (statusShown ? 28 : 0) + toastH;
      const menuH = el("actions-menu")?.offsetHeight || 114;
      const barH = (el("bar-card") || document.querySelector(".bar-card"))?.offsetHeight || 74;
      post({ type: "resize_window", expanded: true, width: 380, height: Math.max(196, barH + 5 + menuH) + extraH });
    }
    else {
      const toastCount = el("toast-stack").children.length;
      const statusShown = el("status-strip") && !el("status-strip").classList.contains("hidden");
      const toastH = toastCount > 0 ? Math.max(toastCount * 50, (el("toast-stack")?.offsetHeight || 0) + 6) : 0;
      const extraH = (statusShown ? 28 : 0) + toastH;
      if (extraH > 0) post({ type: "resize_window", expanded: true, width: 380, height: 74 + extraH });
      else post({ type: "resize_window", expanded: false, width: 380, height: 74 });
    }
  }

  let statusHideTimer = null;
  function showStatus(text, forceVisible) {
    const msg = String(text || "");
    el("status-line").textContent = msg;
    setTip(el("cmd-input"), msg ? `${msg} (Ctrl+Shift+Space)` : "Ask Nano (Ctrl+Shift+Space)");
    const strip = el("status-strip");
    if (!strip) return;
    if (statusHideTimer) { clearTimeout(statusHideTimer); statusHideTimer = null; }
    const isIdle = !msg || msg === "Ready" || msg === "Stopped.";
    if (!forceVisible && isIdle) {
      strip.classList.add("hidden");
      notifyResize();
      return;
    }
    strip.classList.remove("hidden");
    notifyResize();
    if (!forceVisible) {
      statusHideTimer = setTimeout(() => {
        strip.classList.add("hidden");
        notifyResize();
      }, 4500);
    }
  }

  function closeDrawers() {
    hideTip();
    el("settings-panel").classList.add("hidden");
    el("history-panel").classList.add("hidden");
    el("actions-menu").classList.add("hidden");
    el("chat-panel")?.classList.add("hidden");
    el("btn-settings")?.classList.remove("active");
    el("btn-history")?.classList.remove("active");
    el("btn-actions")?.classList.remove("active");
    el("btn-chat")?.classList.remove("active");
  }

  function clearCountdown() {
    if (countdownTimer) { clearInterval(countdownTimer); countdownTimer = null; }
  }

  function showToast(msg) {
    if (!msg || !msg.message) return;
    const strip = el("status-strip");
    if (strip && !strip.classList.contains("hidden") && el("status-line")?.textContent?.trim() === String(msg.message).trim()) {
      strip.classList.add("hidden");
    }
    const stack = el("toast-stack");
    const existing = msg.id ? stack.querySelector(`[data-tid="${msg.id}"]`) : null;
    if (existing) existing.remove();
    while (stack.children.length >= 2) stack.firstElementChild.remove();

    const div = document.createElement("div");
    div.className = "ns-toast kind-" + (msg.kind || "warning").toLowerCase();
    if (msg.id) div.dataset.tid = msg.id;

    const body = document.createElement("div");
    body.className = "ns-toast-body";
    const t = document.createElement("div");
    t.className = "ns-toast-title";
    t.textContent = msg.title || "Nano";
    const m = document.createElement("div");
    m.className = "ns-toast-msg";
    m.textContent = msg.message;
    body.appendChild(t);
    body.appendChild(m);

    const closeBtn = document.createElement("button");
    closeBtn.className = "icon-btn sm";
    closeBtn.type = "button";
    closeBtn.setAttribute("aria-label", "Dismiss");
    setTip(closeBtn, "Dismiss");
    closeBtn.innerHTML = '<svg width="11" height="11" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round"><line x1="6" y1="6" x2="18" y2="18"/><line x1="18" y1="6" x2="6" y2="18"/></svg>';
    closeBtn.addEventListener("click", () => { hideTip(); div.remove(); notifyResize(); });

    div.appendChild(body);
    div.appendChild(closeBtn);
    stack.appendChild(div);
    notifyResize();

    const ms = Math.max(2500, Math.min(15000, Number(msg.durationMs) || 6000));
    setTimeout(() => { if (div.parentNode) { div.remove(); notifyResize(); } }, ms);
  }

  function applyModeUi(mode) {
    const isLive = String(mode || "Chat").toLowerCase() === "live";
    el("lbl-mode").textContent = isLive ? "Live" : "Chat";
    el("ico-mode-chat").classList.toggle("hidden", isLive);
    el("ico-mode-live").classList.toggle("hidden", !isLive);
    el("btn-mode").classList.toggle("active", isLive);
    el("btn-mode").classList.toggle("mode-chip", isLive);
    setTip(el("btn-mode"), isLive
      ? "Mode: Streaming API (click to switch to Chat API)"
      : "Mode: Chat API (click to switch to Streaming API)");
    el("radio-chat").checked = !isLive;
    el("radio-live").checked = isLive;
    el("card-chat").classList.toggle("selected", !isLive);
    el("card-live").classList.toggle("selected", isLive);
    el("fs-chat").classList.toggle("disabled", isLive);
    el("fs-live").classList.toggle("disabled", !isLive);
    if (el("tab-dot-chat")) el("tab-dot-chat").classList.toggle("hidden", isLive);
    if (el("tab-dot-live")) el("tab-dot-live").classList.toggle("hidden", !isLive);
    if (el("btn-chat")) el("btn-chat").classList.toggle("hidden", isLive);
    if (isLive && el("chat-panel") && !el("chat-panel").classList.contains("hidden")) {
      el("chat-panel").classList.add("hidden");
      el("btn-chat")?.classList.remove("active");
      notifyResize();
    }
  }

  function applySpeakUi(on) {
    el("ico-speak-on").classList.toggle("hidden", !on);
    el("ico-speak-off").classList.toggle("hidden", on);
    el("btn-speak").classList.toggle("active", on);
    setTip(el("btn-speak"), on ? "Voice Replies On — click to mute" : "Voice Replies Muted — click to enable");
  }

  function updatePresetHints() {
    const cp = chatPresets[Number(el("chat-preset").value)];
    el("chat-hint").textContent = cp?.hint || "";
    const lp = streamingPresets[Number(el("live-preset").value)];
    el("live-hint").textContent = lp?.hint || "";
  }

  // Unified Secret Masking & Preservation Helpers
  function isMaskedSecret(v) {
    return typeof v === "string" && /^[•*●]+$/.test(v.trim());
  }

  function normalizeSecretState(rawVal, hasFlag) {
    const s = typeof rawVal === "string" ? rawVal : "";
    if (isMaskedSecret(s)) {
      return { value: "", hasSaved: true, maskedOrigin: true, dirty: false, cleared: false };
    }
    if (s.length > 0) {
      return { value: s, hasSaved: true, maskedOrigin: false, dirty: false, cleared: false };
    }
    const saved = !!hasFlag;
    return { value: "", hasSaved: saved, maskedOrigin: saved, dirty: false, cleared: false };
  }

  function syncSecretUi(inputEl, savedPill, clearBtn, st, defaultPlaceholder) {
    const showSaved = !!(st && st.hasSaved && !st.cleared && !st.dirty && !st.value && st.maskedOrigin);
    if (inputEl) {
      inputEl.value = st?.value || "";
      inputEl.placeholder = showSaved ? "Saved (leave blank to keep)" : defaultPlaceholder;
    }
    if (savedPill) savedPill.classList.toggle("hidden", !showSaved);
    if (clearBtn) clearBtn.classList.toggle("hidden", !(st && st.hasSaved && !st.cleared));
  }

  function onSecretInputEdit(rawValue, st, savedPill, clearBtn, inputEl, defaultPlaceholder) {
    if (!st) return;
    const v = String(rawValue || "");
    if (st.maskedOrigin && v.length === 0 && !st.cleared) {
      st.value = "";
      st.dirty = false;
      st.cleared = false;
    } else if (v.length === 0) {
      st.value = "";
      st.dirty = true;
      st.cleared = true;
      st.hasSaved = false;
    } else {
      st.value = v;
      st.dirty = true;
      st.cleared = false;
    }
    const showSaved = !!(st.hasSaved && !st.cleared && !st.dirty && !st.value && st.maskedOrigin);
    if (inputEl) inputEl.placeholder = showSaved ? "Saved (leave blank to keep)" : defaultPlaceholder;
    if (savedPill) savedPill.classList.toggle("hidden", !showSaved);
    if (clearBtn) clearBtn.classList.toggle("hidden", !(st.hasSaved && !st.cleared));
  }

  function clearSecretState(st, inputEl, savedPill, clearBtn, defaultPlaceholder) {
    if (!st) return;
    st.value = "";
    st.hasSaved = false;
    st.maskedOrigin = false;
    st.dirty = true;
    st.cleared = true;
    if (inputEl) {
      inputEl.value = "";
      inputEl.placeholder = defaultPlaceholder;
    }
    if (savedPill) savedPill.classList.add("hidden");
    if (clearBtn) clearBtn.classList.add("hidden");
  }

  function applySecretToPayload(payload, keyName, hasKeyName, st) {
    const s = st || { value: "", hasSaved: false, maskedOrigin: false, dirty: false, cleared: false };
    const trimmed = String(s.value || "").trim();
    if (!s.dirty && !s.cleared && s.hasSaved && !trimmed) {
      payload[hasKeyName] = true;
      return;
    }
    if (s.cleared || (s.dirty && !trimmed)) {
      payload[keyName] = "";
      payload[hasKeyName] = false;
      return;
    }
    if (trimmed && !isMaskedSecret(trimmed)) {
      payload[keyName] = trimmed;
      payload[hasKeyName] = true;
      return;
    }
    if (s.hasSaved) {
      payload[hasKeyName] = true;
      return;
    }
    payload[keyName] = "";
    payload[hasKeyName] = false;
  }

  // MCP Servers & Vector DB Config Helpers
  function genId(prefix) {
    if (typeof crypto !== "undefined" && typeof crypto.randomUUID === "function") {
      return prefix + "_" + crypto.randomUUID().slice(0, 8);
    }
    return prefix + "_" + Date.now().toString(36) + "_" + Math.random().toString(36).slice(2, 7);
  }

  function isValidHttpUrl(str) {
    const raw = String(str || "").trim();
    if (!raw) return false;
    try {
      const u = new URL(raw);
      return u.protocol === "http:" || u.protocol === "https:";
    } catch (_) {
      return false;
    }
  }

  function clampInt(val, min, max, fallback) {
    const n = Math.round(Number(val));
    return Number.isFinite(n) ? Math.max(min, Math.min(max, n)) : fallback;
  }

  function clampFloat(val, min, max, fallback) {
    const n = Number(val);
    return Number.isFinite(n) ? Math.max(min, Math.min(max, n)) : fallback;
  }

  function normalizeMcpTransport(t) {
    const v = String(t || "stdio").trim().toLowerCase();
    if (v === "http" || v === "streamablehttp" || v === "streamable_http") return "http";
    if (v === "sse") return "sse";
    return "stdio";
  }

  function normalizeVdbProvider(p) {
    const v = String(p || "localjson").trim().toLowerCase();
    if (v === "qdrant") return "qdrant";
    if (v === "chroma") return "chroma";
    if (v === "pinecone") return "pinecone";
    if (v === "customhttp" || v === "custom") return "customhttp";
    return "localjson";
  }

  function normalizeVdbEmbedding(e) {
    const v = String(e || "local").trim().toLowerCase();
    if (v === "openai" || v === "openaicompatible") return "openai";
    if (v === "gemini" || v === "gemininative") return "gemini";
    if (v === "ollama" || v === "ollamanative") return "ollama";
    return "local";
  }

  function normalizeMcpServer(raw) {
    const r = raw && typeof raw === "object" ? raw : {};
    return {
      id: String(r.id || "").trim() || genId("mcp"),
      name: String(r.name || "").trim(),
      transport: normalizeMcpTransport(r.transport),
      command: String(r.command || ""),
      arguments: String(r.arguments || ""),
      endpointUrl: String(r.endpointUrl || ""),
      authTokenState: normalizeSecretState(r.authToken, !!r.hasAuthToken),
      showAuthToken: false,
      enabled: r.enabled !== false,
      confirmCalls: r.confirmCalls !== false,
      expanded: false,
      testing: false,
      statusText: "",
      statusKind: "",
      tools: Array.isArray(r.tools) ? r.tools : []
    };
  }

  function normalizeVectorDb(raw) {
    const r = raw && typeof raw === "object" ? raw : {};
    return {
      id: String(r.id || "").trim() || genId("vdb"),
      name: String(r.name || "").trim(),
      enabled: r.enabled !== false,
      provider: normalizeVdbProvider(r.provider),
      endpointUrl: String(r.endpointUrl || ""),
      collection: String(r.collection || "nanosky"),
      apiKeyState: normalizeSecretState(r.apiKey, !!r.hasApiKey),
      showApiKey: false,
      embedding: normalizeVdbEmbedding(r.embedding),
      embeddingEndpointUrl: String(r.embeddingEndpointUrl || ""),
      embeddingModel: String(r.embeddingModel || ""),
      embeddingApiKeyState: normalizeSecretState(r.embeddingApiKey, !!r.hasEmbeddingApiKey),
      showEmbeddingApiKey: false,
      topK: clampInt(r.topK, 1, 50, 5),
      minScore: clampFloat(r.minScore, 0, 1, 0.25),
      autoInjectRag: r.autoInjectRag !== false,
      expanded: false,
      ingestOpen: false,
      ingestSource: "",
      ingestFilePath: "",
      ingestText: "",
      confirmClearUntil: 0,
      confirmClearTimer: null,
      busy: false,
      statusText: "",
      statusKind: ""
    };
  }

  function serializeMcpServer(srv, idx) {
    const obj = {
      id: srv.id,
      name: String(srv.name || "").trim() || `MCP Server ${idx + 1}`,
      transport: normalizeMcpTransport(srv.transport),
      command: String(srv.command || "").trim(),
      arguments: String(srv.arguments || "").trim(),
      endpointUrl: String(srv.endpointUrl || "").trim(),
      enabled: !!srv.enabled,
      confirmCalls: !!srv.confirmCalls
    };
    applySecretToPayload(obj, "authToken", "hasAuthToken", srv.authTokenState);
    return obj;
  }

  function serializeVectorDb(vdb, idx) {
    const obj = {
      id: vdb.id,
      name: String(vdb.name || "").trim() || `Vector DB ${idx + 1}`,
      enabled: !!vdb.enabled,
      provider: normalizeVdbProvider(vdb.provider),
      endpointUrl: String(vdb.endpointUrl || "").trim(),
      collection: String(vdb.collection || "").trim() || "nanosky",
      embedding: normalizeVdbEmbedding(vdb.embedding),
      embeddingEndpointUrl: String(vdb.embeddingEndpointUrl || "").trim(),
      embeddingModel: String(vdb.embeddingModel || "").trim(),
      topK: clampInt(vdb.topK, 1, 50, 5),
      minScore: clampFloat(vdb.minScore, 0, 1, 0.25),
      autoInjectRag: !!vdb.autoInjectRag
    };
    applySecretToPayload(obj, "apiKey", "hasApiKey", vdb.apiKeyState);
    applySecretToPayload(obj, "embeddingApiKey", "hasEmbeddingApiKey", vdb.embeddingApiKeyState);
    return obj;
  }

  function updateToolsTabDot() {
    const activeMcp = mcpServersState.filter((s) => !!s.enabled).length;
    const activeVdb = vectorDbsState.filter((d) => !!d.enabled).length;
    const total = activeMcp + activeVdb;
    const dot = el("tab-dot-tools");
    if (dot) dot.classList.toggle("hidden", total === 0);
    const pill = el("tools-active-pill");
    if (pill) pill.textContent = total === 0 ? "0 active" : `${activeMcp} MCP · ${activeVdb} DB`;
  }

  function clearPendingToolReq(reqKey) {
    const t = pendingToolReqs.get(reqKey);
    if (t) {
      clearTimeout(t);
      pendingToolReqs.delete(reqKey);
    }
  }

  function startPendingToolReq(reqKey, onTimeout) {
    clearPendingToolReq(reqKey);
    const timer = setTimeout(() => {
      pendingToolReqs.delete(reqKey);
      onTimeout();
    }, 10000);
    pendingToolReqs.set(reqKey, timer);
  }

  function makeLabeledInput(labelText, inputEl) {
    const lbl = document.createElement("label");
    lbl.appendChild(document.createTextNode(labelText));
    lbl.appendChild(inputEl);
    return lbl;
  }

  function makeSecretField(labelText, st, showFlag, onToggleShow, placeholder) {
    const wrap = document.createElement("div");
    wrap.className = "secret-row";
    const inp = document.createElement("input");
    inp.type = showFlag ? "text" : "password";
    const savedPill = document.createElement("span");
    savedPill.className = "saved-pill hidden";
    savedPill.textContent = "Saved";
    const clearBtn = document.createElement("button");
    clearBtn.type = "button";
    clearBtn.className = "pill-btn xs-btn hidden";
    clearBtn.textContent = "Clear";
    setTip(clearBtn, "Clear saved token");
    const showBtn = document.createElement("button");
    showBtn.type = "button";
    showBtn.className = "pill-btn xs-btn";
    showBtn.textContent = showFlag ? "Hide" : "Show";
    setTip(showBtn, showFlag ? "Hide token" : "Reveal typed token");

    syncSecretUi(inp, savedPill, clearBtn, st, placeholder);
    inp.addEventListener("input", () => onSecretInputEdit(inp.value, st, savedPill, clearBtn, inp, placeholder));
    clearBtn.addEventListener("click", () => clearSecretState(st, inp, savedPill, clearBtn, placeholder));
    showBtn.addEventListener("click", () => {
      const next = !onToggleShow();
      inp.type = next ? "text" : "password";
      showBtn.textContent = next ? "Hide" : "Show";
      setTip(showBtn, next ? "Hide token" : "Reveal typed token");
    });

    wrap.appendChild(inp);
    wrap.appendChild(savedPill);
    wrap.appendChild(clearBtn);
    wrap.appendChild(showBtn);
    return makeLabeledInput(labelText, wrap);
  }

  function renderMcpList() {
    const box = el("mcp-list");
    if (!box) return;
    hideTip();
    box.innerHTML = "";
    if (mcpServersState.length === 0) {
      const empty = document.createElement("div");
      empty.className = "cfg-empty";
      empty.textContent = "No MCP servers configured. Click \"+ Add Server\" to connect external tools.";
      box.appendChild(empty);
      updateToolsTabDot();
      return;
    }

    mcpServersState.forEach((srv, idx) => {
      const card = document.createElement("div");
      card.className = "cfg-item" + (srv.enabled ? "" : " is-disabled");
      card.dataset.mcpId = srv.id;

      const head = document.createElement("div");
      head.className = "cfg-item-head";

      const titleWrap = document.createElement("div");
      titleWrap.className = "cfg-item-title";

      const sw = document.createElement("input");
      sw.type = "checkbox";
      sw.className = "cfg-switch";
      sw.checked = !!srv.enabled;
      sw.setAttribute("aria-label", "Enable MCP Server");
      setTip(sw, srv.enabled ? "Disable MCP server" : "Enable MCP server");
      sw.addEventListener("change", () => {
        srv.enabled = sw.checked;
        card.classList.toggle("is-disabled", !srv.enabled);
        setTip(sw, srv.enabled ? "Disable MCP server" : "Enable MCP server");
        updateToolsTabDot();
      });

      const nameSpan = document.createElement("span");
      nameSpan.className = "cfg-item-name";
      nameSpan.textContent = srv.name.trim() || `MCP Server #${idx + 1}`;
      nameSpan.addEventListener("click", () => {
        srv.expanded = !srv.expanded;
        renderMcpList();
      });

      const badge = document.createElement("span");
      badge.className = "cfg-badge";
      badge.textContent = srv.transport.toUpperCase();

      titleWrap.appendChild(sw);
      titleWrap.appendChild(nameSpan);
      titleWrap.appendChild(badge);

      const actions = document.createElement("div");
      actions.className = "cfg-item-actions";

      const testBtn = document.createElement("button");
      testBtn.type = "button";
      testBtn.className = "pill-btn xs-btn";
      testBtn.textContent = srv.testing ? "Testing…" : "Test";
      testBtn.disabled = !!srv.testing;
      setTip(testBtn, "Connect & discover MCP tools");
      testBtn.addEventListener("click", () => testMcpServer(srv, idx));

      const editBtn = document.createElement("button");
      editBtn.type = "button";
      editBtn.className = "pill-btn xs-btn";
      editBtn.textContent = srv.expanded ? "Hide" : "Edit";
      setTip(editBtn, srv.expanded ? "Collapse server fields" : "Edit server settings");
      editBtn.addEventListener("click", () => {
        srv.expanded = !srv.expanded;
        renderMcpList();
      });

      const rmBtn = document.createElement("button");
      rmBtn.type = "button";
      rmBtn.className = "pill-btn xs-btn danger-xs";
      rmBtn.textContent = "×";
      rmBtn.setAttribute("aria-label", "Remove MCP server");
      setTip(rmBtn, "Remove MCP server");
      rmBtn.addEventListener("click", () => {
        clearPendingToolReq("mcp:" + srv.id);
        mcpServersState.splice(idx, 1);
        renderMcpList();
      });

      actions.appendChild(testBtn);
      actions.appendChild(editBtn);
      actions.appendChild(rmBtn);
      head.appendChild(titleWrap);
      head.appendChild(actions);
      card.appendChild(head);

      if (srv.expanded) {
        const body = document.createElement("div");
        body.className = "cfg-item-body";

        const g1 = document.createElement("div");
        g1.className = "grid2";

        const nameInp = document.createElement("input");
        nameInp.type = "text";
        nameInp.value = srv.name;
        nameInp.placeholder = `MCP Server ${idx + 1}`;
        nameInp.addEventListener("input", () => {
          srv.name = nameInp.value;
          nameSpan.textContent = srv.name.trim() || `MCP Server #${idx + 1}`;
        });

        const trSel = document.createElement("select");
        [
          { v: "stdio", l: "Stdio (Local Subprocess)" },
          { v: "http", l: "Streamable HTTP" },
          { v: "sse", l: "SSE Endpoint" }
        ].forEach((opt) => {
          const o = document.createElement("option");
          o.value = opt.v;
          o.textContent = opt.l;
          if (srv.transport === opt.v) o.selected = true;
          trSel.appendChild(o);
        });
        trSel.addEventListener("change", () => {
          srv.transport = normalizeMcpTransport(trSel.value);
          renderMcpList();
        });

        g1.appendChild(makeLabeledInput("Name", nameInp));
        g1.appendChild(makeLabeledInput("Transport", trSel));
        body.appendChild(g1);

        if (srv.transport === "stdio") {
          const gStdio = document.createElement("div");
          gStdio.className = "grid2";
          const cmdInp = document.createElement("input");
          cmdInp.type = "text";
          cmdInp.value = srv.command;
          cmdInp.placeholder = "npx / uvx / python / node";
          cmdInp.addEventListener("input", () => { srv.command = cmdInp.value; });

          const argInp = document.createElement("input");
          argInp.type = "text";
          argInp.value = srv.arguments;
          argInp.placeholder = "-y @modelcontextprotocol/server-...";
          argInp.addEventListener("input", () => { srv.arguments = argInp.value; });

          gStdio.appendChild(makeLabeledInput("Command", cmdInp));
          gStdio.appendChild(makeLabeledInput("Arguments", argInp));
          body.appendChild(gStdio);
        } else {
          const urlInp = document.createElement("input");
          urlInp.type = "text";
          urlInp.value = srv.endpointUrl;
          urlInp.placeholder = "http://localhost:3001/mcp or https://.../sse";
          urlInp.addEventListener("input", () => { srv.endpointUrl = urlInp.value; });
          body.appendChild(makeLabeledInput("Endpoint URL", urlInp));

          const tokField = makeSecretField(
            "Auth / Bearer Token",
            srv.authTokenState,
            srv.showAuthToken,
            () => { srv.showAuthToken = !srv.showAuthToken; return srv.showAuthToken; },
            "Optional Bearer token"
          );
          body.appendChild(tokField);
        }

        const inlineRow = document.createElement("div");
        inlineRow.className = "inline-row";
        const chkLbl = document.createElement("label");
        chkLbl.className = "inline-chk";
        const chk = document.createElement("input");
        chk.type = "checkbox";
        chk.checked = !!srv.confirmCalls;
        chk.addEventListener("change", () => { srv.confirmCalls = chk.checked; });
        chkLbl.appendChild(chk);
        chkLbl.appendChild(document.createTextNode("Require confirmation before tool calls"));
        inlineRow.appendChild(chkLbl);
        body.appendChild(inlineRow);

        card.appendChild(body);
      }

      if (srv.statusText) {
        const stLine = document.createElement("div");
        stLine.className = "item-status-line" + (srv.statusKind === "ok" ? " is-ok" : srv.statusKind === "err" ? " is-err" : "");
        stLine.textContent = srv.statusText;
        card.appendChild(stLine);
      }

      if (Array.isArray(srv.tools) && srv.tools.length > 0) {
        const chips = document.createElement("div");
        chips.className = "tool-chips";
        srv.tools.forEach((t) => {
          const chip = document.createElement("span");
          chip.className = "tool-chip";
          chip.textContent = String(t?.name || t || "tool");
          if (t && t.description) setTip(chip, String(t.description));
          chips.appendChild(chip);
        });
        card.appendChild(chips);
      }

      box.appendChild(card);
    });

    updateToolsTabDot();
  }

  function renderVdbList() {
    const box = el("vdb-list");
    if (!box) return;
    hideTip();
    box.innerHTML = "";
    if (vectorDbsState.length === 0) {
      const empty = document.createElement("div");
      empty.className = "cfg-empty";
      empty.textContent = "No Vector DB configured. Click \"+ Add Vector DB\" to enable RAG memory.";
      box.appendChild(empty);
      updateToolsTabDot();
      return;
    }

    vectorDbsState.forEach((vdb, idx) => {
      const card = document.createElement("div");
      card.className = "cfg-item" + (vdb.enabled ? "" : " is-disabled");
      card.dataset.vdbId = vdb.id;

      const head = document.createElement("div");
      head.className = "cfg-item-head";

      const titleWrap = document.createElement("div");
      titleWrap.className = "cfg-item-title";

      const sw = document.createElement("input");
      sw.type = "checkbox";
      sw.className = "cfg-switch";
      sw.checked = !!vdb.enabled;
      sw.setAttribute("aria-label", "Enable Vector DB");
      setTip(sw, vdb.enabled ? "Disable Vector DB" : "Enable Vector DB");
      sw.addEventListener("change", () => {
        vdb.enabled = sw.checked;
        card.classList.toggle("is-disabled", !vdb.enabled);
        setTip(sw, vdb.enabled ? "Disable Vector DB" : "Enable Vector DB");
        updateToolsTabDot();
      });

      const nameSpan = document.createElement("span");
      nameSpan.className = "cfg-item-name";
      nameSpan.textContent = vdb.name.trim() || `Vector DB #${idx + 1}`;
      nameSpan.addEventListener("click", () => {
        vdb.expanded = !vdb.expanded;
        renderVdbList();
      });

      const badge = document.createElement("span");
      badge.className = "cfg-badge";
      badge.textContent = vdb.provider.toUpperCase();

      titleWrap.appendChild(sw);
      titleWrap.appendChild(nameSpan);
      titleWrap.appendChild(badge);

      const actions = document.createElement("div");
      actions.className = "cfg-item-actions";

      const testBtn = document.createElement("button");
      testBtn.type = "button";
      testBtn.className = "pill-btn xs-btn";
      testBtn.textContent = vdb.busy ? "Wait…" : "Test";
      testBtn.disabled = !!vdb.busy;
      setTip(testBtn, "Test Vector DB connection & count");
      testBtn.addEventListener("click", () => testVectorDb(vdb, idx));

      const ingestBtn = document.createElement("button");
      ingestBtn.type = "button";
      ingestBtn.className = "pill-btn xs-btn" + (vdb.ingestOpen ? " active" : "");
      ingestBtn.textContent = "Ingest";
      ingestBtn.disabled = !!vdb.busy;
      setTip(ingestBtn, "Index text or file into Vector DB");
      ingestBtn.addEventListener("click", () => {
        vdb.ingestOpen = !vdb.ingestOpen;
        renderVdbList();
      });

      const isConfirmClear = vdb.confirmClearUntil > Date.now();
      const clearBtn = document.createElement("button");
      clearBtn.type = "button";
      clearBtn.className = "pill-btn xs-btn" + (isConfirmClear ? " danger-xs" : "");
      clearBtn.textContent = isConfirmClear ? "Confirm?" : "Clear";
      clearBtn.disabled = !!vdb.busy;
      setTip(clearBtn, isConfirmClear ? "Click again to clear all indexed entries" : "Clear entries in this collection");
      clearBtn.addEventListener("click", () => {
        if (vdb.confirmClearUntil > Date.now()) {
          if (vdb.confirmClearTimer) { clearTimeout(vdb.confirmClearTimer); vdb.confirmClearTimer = null; }
          vdb.confirmClearUntil = 0;
          clearVectorDb(vdb, idx);
        } else {
          if (vdb.confirmClearTimer) clearTimeout(vdb.confirmClearTimer);
          vdb.confirmClearUntil = Date.now() + 4000;
          vdb.confirmClearTimer = setTimeout(() => {
            vdb.confirmClearTimer = null;
            vdb.confirmClearUntil = 0;
            renderVdbList();
          }, 4000);
          renderVdbList();
        }
      });

      const editBtn = document.createElement("button");
      editBtn.type = "button";
      editBtn.className = "pill-btn xs-btn";
      editBtn.textContent = vdb.expanded ? "Hide" : "Edit";
      setTip(editBtn, vdb.expanded ? "Collapse Vector DB fields" : "Edit Vector DB settings");
      editBtn.addEventListener("click", () => {
        vdb.expanded = !vdb.expanded;
        renderVdbList();
      });

      const rmBtn = document.createElement("button");
      rmBtn.type = "button";
      rmBtn.className = "pill-btn xs-btn danger-xs";
      rmBtn.textContent = "×";
      rmBtn.setAttribute("aria-label", "Remove Vector DB");
      setTip(rmBtn, "Remove Vector DB");
      rmBtn.addEventListener("click", () => {
        if (vdb.confirmClearTimer) clearTimeout(vdb.confirmClearTimer);
        clearPendingToolReq("vdb:" + vdb.id);
        vectorDbsState.splice(idx, 1);
        renderVdbList();
      });

      actions.appendChild(testBtn);
      actions.appendChild(ingestBtn);
      actions.appendChild(clearBtn);
      actions.appendChild(editBtn);
      actions.appendChild(rmBtn);
      head.appendChild(titleWrap);
      head.appendChild(actions);
      card.appendChild(head);

      if (vdb.expanded) {
        const body = document.createElement("div");
        body.className = "cfg-item-body";

        const g1 = document.createElement("div");
        g1.className = "grid3";

        const nameInp = document.createElement("input");
        nameInp.type = "text";
        nameInp.value = vdb.name;
        nameInp.placeholder = `Vector DB ${idx + 1}`;
        nameInp.addEventListener("input", () => {
          vdb.name = nameInp.value;
          nameSpan.textContent = vdb.name.trim() || `Vector DB #${idx + 1}`;
        });

        const provSel = document.createElement("select");
        [
          { v: "localjson", l: "Local JSON" },
          { v: "qdrant", l: "Qdrant" },
          { v: "chroma", l: "Chroma" },
          { v: "pinecone", l: "Pinecone" },
          { v: "customhttp", l: "Custom HTTP" }
        ].forEach((opt) => {
          const o = document.createElement("option");
          o.value = opt.v;
          o.textContent = opt.l;
          if (vdb.provider === opt.v) o.selected = true;
          provSel.appendChild(o);
        });
        provSel.addEventListener("change", () => {
          vdb.provider = normalizeVdbProvider(provSel.value);
          renderVdbList();
        });

        const colInp = document.createElement("input");
        colInp.type = "text";
        colInp.value = vdb.collection;
        colInp.placeholder = "nanosky";
        colInp.addEventListener("input", () => { vdb.collection = colInp.value; });

        g1.appendChild(makeLabeledInput("Name", nameInp));
        g1.appendChild(makeLabeledInput("Provider", provSel));
        g1.appendChild(makeLabeledInput("Collection", colInp));
        body.appendChild(g1);

        if (vdb.provider !== "localjson") {
          const urlInp = document.createElement("input");
          urlInp.type = "text";
          urlInp.value = vdb.endpointUrl;
          urlInp.placeholder = "http://localhost:6333 or https://...";
          urlInp.addEventListener("input", () => { vdb.endpointUrl = urlInp.value; });
          body.appendChild(makeLabeledInput("Endpoint URL", urlInp));

          const dbKeyField = makeSecretField(
            "Vector DB API Key",
            vdb.apiKeyState,
            vdb.showApiKey,
            () => { vdb.showApiKey = !vdb.showApiKey; return vdb.showApiKey; },
            "Optional API key"
          );
          body.appendChild(dbKeyField);
        }

        const gEmb = document.createElement("div");
        gEmb.className = "grid2";

        const embSel = document.createElement("select");
        [
          { v: "local", l: "Local (Offline)" },
          { v: "openai", l: "OpenAI" },
          { v: "gemini", l: "Gemini" },
          { v: "ollama", l: "Ollama" }
        ].forEach((opt) => {
          const o = document.createElement("option");
          o.value = opt.v;
          o.textContent = opt.l;
          if (vdb.embedding === opt.v) o.selected = true;
          embSel.appendChild(o);
        });
        embSel.addEventListener("change", () => {
          vdb.embedding = normalizeVdbEmbedding(embSel.value);
          renderVdbList();
        });
        gEmb.appendChild(makeLabeledInput("Embedding", embSel));

        if (vdb.embedding !== "local") {
          const embModelInp = document.createElement("input");
          embModelInp.type = "text";
          embModelInp.value = vdb.embeddingModel;
          embModelInp.placeholder = vdb.embedding === "ollama" ? "nomic-embed-text" : vdb.embedding === "gemini" ? "text-embedding-004" : "text-embedding-3-small";
          embModelInp.addEventListener("input", () => { vdb.embeddingModel = embModelInp.value; });
          gEmb.appendChild(makeLabeledInput("Embedding Model", embModelInp));
        }
        body.appendChild(gEmb);

        if (vdb.embedding === "ollama" || vdb.embedding === "openai" || vdb.embeddingEndpointUrl.trim()) {
          const embUrlInp = document.createElement("input");
          embUrlInp.type = "text";
          embUrlInp.value = vdb.embeddingEndpointUrl;
          embUrlInp.placeholder = vdb.embedding === "ollama" ? "http://localhost:11434" : "Optional custom embeddings URL";
          embUrlInp.addEventListener("input", () => { vdb.embeddingEndpointUrl = embUrlInp.value; });
          body.appendChild(makeLabeledInput("Embedding URL", embUrlInp));
        }

        if (vdb.embedding === "openai" || vdb.embedding === "gemini") {
          const embKeyField = makeSecretField(
            "Embedding API Key",
            vdb.embeddingApiKeyState,
            vdb.showEmbeddingApiKey,
            () => { vdb.showEmbeddingApiKey = !vdb.showEmbeddingApiKey; return vdb.showEmbeddingApiKey; },
            "Optional (falls back to Chat key)"
          );
          body.appendChild(embKeyField);
        }

        const gTuning = document.createElement("div");
        gTuning.className = "grid3";

        const topKInp = document.createElement("input");
        topKInp.type = "number";
        topKInp.min = "1";
        topKInp.max = "50";
        topKInp.step = "1";
        topKInp.value = String(vdb.topK);
        topKInp.addEventListener("input", () => {
          vdb.topK = clampInt(topKInp.value, 1, 50, 5);
        });

        const minScoreInp = document.createElement("input");
        minScoreInp.type = "number";
        minScoreInp.min = "0";
        minScoreInp.max = "1";
        minScoreInp.step = "0.05";
        minScoreInp.value = String(vdb.minScore);
        minScoreInp.addEventListener("input", () => {
          vdb.minScore = clampFloat(minScoreInp.value, 0, 1, 0.25);
        });

        const ragLbl = document.createElement("label");
        ragLbl.className = "inline-chk";
        ragLbl.style.marginTop = "14px";
        const ragChk = document.createElement("input");
        ragChk.type = "checkbox";
        ragChk.checked = !!vdb.autoInjectRag;
        ragChk.addEventListener("change", () => { vdb.autoInjectRag = ragChk.checked; });
        ragLbl.appendChild(ragChk);
        ragLbl.appendChild(document.createTextNode("Auto RAG"));

        gTuning.appendChild(makeLabeledInput("Top K", topKInp));
        gTuning.appendChild(makeLabeledInput("Min Score", minScoreInp));
        gTuning.appendChild(ragLbl);
        body.appendChild(gTuning);

        card.appendChild(body);
      }

      if (vdb.ingestOpen) {
        const boxIng = document.createElement("div");
        boxIng.className = "vdb-ingest-box";

        const gIng = document.createElement("div");
        gIng.className = "grid2";

        const srcInp = document.createElement("input");
        srcInp.type = "text";
        srcInp.value = vdb.ingestSource;
        srcInp.placeholder = "Source label (e.g. project-notes)";
        srcInp.addEventListener("input", () => { vdb.ingestSource = srcInp.value; });

        const pathInp = document.createElement("input");
        pathInp.type = "text";
        pathInp.value = vdb.ingestFilePath;
        pathInp.placeholder = "Optional file path (.md, .txt, .json)";
        pathInp.addEventListener("input", () => { vdb.ingestFilePath = pathInp.value; });

        gIng.appendChild(makeLabeledInput("Source", srcInp));
        gIng.appendChild(makeLabeledInput("File Path", pathInp));
        boxIng.appendChild(gIng);

        const txtArea = document.createElement("textarea");
        txtArea.value = vdb.ingestText;
        txtArea.placeholder = "Paste text or notes to chunk and index into this Vector DB…";
        txtArea.addEventListener("input", () => { vdb.ingestText = txtArea.value; });
        boxIng.appendChild(makeLabeledInput("Text to Index", txtArea));

        const footIng = document.createElement("div");
        footIng.className = "cfg-item-actions";
        const runIngBtn = document.createElement("button");
        runIngBtn.type = "button";
        runIngBtn.className = "pill-btn xs-btn";
        runIngBtn.textContent = vdb.busy ? "Ingesting…" : "Ingest Now";
        runIngBtn.disabled = !!vdb.busy;
        setTip(runIngBtn, "Chunk & store text/file into Vector DB");
        runIngBtn.addEventListener("click", () => ingestVectorDb(vdb, idx));

        const cancelIngBtn = document.createElement("button");
        cancelIngBtn.type = "button";
        cancelIngBtn.className = "pill-btn xs-btn";
        cancelIngBtn.textContent = "Close";
        cancelIngBtn.addEventListener("click", () => {
          vdb.ingestOpen = false;
          renderVdbList();
        });

        footIng.appendChild(runIngBtn);
        footIng.appendChild(cancelIngBtn);
        boxIng.appendChild(footIng);
        card.appendChild(boxIng);
      }

      if (vdb.statusText) {
        const stLine = document.createElement("div");
        stLine.className = "item-status-line" + (vdb.statusKind === "ok" ? " is-ok" : vdb.statusKind === "err" ? " is-err" : "");
        stLine.textContent = vdb.statusText;
        card.appendChild(stLine);
      }

      box.appendChild(card);
    });

    updateToolsTabDot();
  }

  function validateMcpServer(srv, requireEnabled) {
    if (requireEnabled && !srv.enabled) return null;
    if (srv.transport === "stdio" && !String(srv.command || "").trim()) {
      return "Command is required for Stdio MCP server.";
    }
    if ((srv.transport === "http" || srv.transport === "sse") && !isValidHttpUrl(srv.endpointUrl)) {
      return "Valid http(s):// Endpoint URL is required for HTTP/SSE MCP server.";
    }
    return null;
  }

  function validateVectorDb(vdb, requireEnabled) {
    if (requireEnabled && !vdb.enabled) return null;
    if (vdb.provider !== "localjson" && !isValidHttpUrl(vdb.endpointUrl)) {
      return "Valid http(s):// Endpoint URL is required for remote Vector DB.";
    }
    if (String(vdb.embeddingEndpointUrl || "").trim() && !isValidHttpUrl(vdb.embeddingEndpointUrl)) {
      return "Embedding URL must start with http:// or https://.";
    }
    return null;
  }

  function validateToolsBeforeSave() {
    let firstErr = "";
    let firstTargetSelector = "";
    mcpServersState.forEach((srv) => {
      const err = validateMcpServer(srv, true);
      if (err) {
        srv.statusText = err;
        srv.statusKind = "err";
        srv.expanded = true;
        if (!firstErr) {
          firstErr = err;
          firstTargetSelector = `[data-mcp-id="${srv.id}"]`;
        }
      } else if (srv.statusKind === "err" && /required|Endpoint URL/i.test(srv.statusText)) {
        srv.statusText = "";
        srv.statusKind = "";
      }
    });
    vectorDbsState.forEach((vdb) => {
      const err = validateVectorDb(vdb, true);
      if (err) {
        vdb.statusText = err;
        vdb.statusKind = "err";
        vdb.expanded = true;
        if (!firstErr) {
          firstErr = err;
          firstTargetSelector = `[data-vdb-id="${vdb.id}"]`;
        }
      } else if (vdb.statusKind === "err" && /required|Endpoint URL|Embedding URL/i.test(vdb.statusText)) {
        vdb.statusText = "";
        vdb.statusKind = "";
      }
    });
    if (firstErr) {
      renderMcpList();
      renderVdbList();
      selectSettingsTab("tools");
      if (el("test-status")) el("test-status").textContent = firstErr;
      if (firstTargetSelector) {
        try { document.querySelector(firstTargetSelector)?.scrollIntoView({ block: "nearest" }); } catch (_) {}
      }
      return false;
    }
    return true;
  }

  function testMcpServer(srv, idx) {
    const err = validateMcpServer(srv, false);
    if (err) {
      srv.statusText = err;
      srv.statusKind = "err";
      srv.expanded = true;
      renderMcpList();
      return;
    }
    srv.testing = true;
    srv.statusText = "Testing MCP server…";
    srv.statusKind = "";
    srv.tools = [];
    lastPendingMcpId = srv.id;
    renderMcpList();
    startPendingToolReq("mcp:" + srv.id, () => {
      srv.testing = false;
      srv.statusKind = "err";
      srv.statusText = "No host response yet — save settings and ensure Core MCP service is active.";
      renderMcpList();
    });
    post({ type: "test_mcp_server", server: serializeMcpServer(srv, idx) });
  }

  function testVectorDb(vdb, idx) {
    const err = validateVectorDb(vdb, false);
    if (err) {
      vdb.statusText = err;
      vdb.statusKind = "err";
      vdb.expanded = true;
      renderVdbList();
      return;
    }
    vdb.busy = true;
    vdb.statusText = "Testing Vector DB…";
    vdb.statusKind = "";
    lastPendingVdbId = vdb.id;
    renderVdbList();
    startPendingToolReq("vdb:" + vdb.id, () => {
      vdb.busy = false;
      vdb.statusKind = "err";
      vdb.statusText = "No host response yet — save settings and ensure Core Vector DB service is active.";
      renderVdbList();
    });
    post({ type: "test_vector_db", vectorDb: serializeVectorDb(vdb, idx) });
  }

  function ingestVectorDb(vdb, idx) {
    const err = validateVectorDb(vdb, false);
    if (err) {
      vdb.statusText = err;
      vdb.statusKind = "err";
      vdb.expanded = true;
      renderVdbList();
      return;
    }
    const text = String(vdb.ingestText || "").trim();
    const filePath = String(vdb.ingestFilePath || "").trim();
    if (!text && !filePath) {
      vdb.statusText = "Enter text or a file path to ingest.";
      vdb.statusKind = "err";
      renderVdbList();
      return;
    }
    vdb.busy = true;
    vdb.statusText = "Ingesting into Vector DB…";
    vdb.statusKind = "";
    lastPendingVdbId = vdb.id;
    renderVdbList();
    startPendingToolReq("vdb:" + vdb.id, () => {
      vdb.busy = false;
      vdb.statusKind = "err";
      vdb.statusText = "No host response yet — save settings and ensure Core Vector DB service is active.";
      renderVdbList();
    });
    post({
      type: "vectordb_ingest",
      vectorDb: serializeVectorDb(vdb, idx),
      source: String(vdb.ingestSource || "").trim() || "manual",
      text,
      filePath
    });
  }

  function clearVectorDb(vdb, idx) {
    const err = validateVectorDb(vdb, false);
    if (err) {
      vdb.statusText = err;
      vdb.statusKind = "err";
      vdb.expanded = true;
      renderVdbList();
      return;
    }
    vdb.busy = true;
    vdb.statusText = "Clearing Vector DB…";
    vdb.statusKind = "";
    lastPendingVdbId = vdb.id;
    renderVdbList();
    startPendingToolReq("vdb:" + vdb.id, () => {
      vdb.busy = false;
      vdb.statusKind = "err";
      vdb.statusText = "No host response yet — save settings and ensure Core Vector DB service is active.";
      renderVdbList();
    });
    post({ type: "vectordb_clear", vectorDb: serializeVectorDb(vdb, idx) });
  }

  function populateSettings(msg) {
    const s = msg.settings || {};
    currentSettings = s;
    nativeMicSupported = !!msg.nativeMicSupported;
    if (Array.isArray(msg.themes) && msg.themes.length > 0) themes = msg.themes;
    applyTheme(s.theme || activeTheme, true);
    renderThemeControls();

    el("platform-pill").textContent = msg.platform ? `· ${msg.platform}` : "";
    el("lbl-speed").textContent = s.speed === "Fastest" ? "Fast" : "Std";
    el("btn-speed").classList.toggle("active", s.speed === "Fastest");
    applySpeakUi(!!s.speakResponses);

    chatPresets = msg.chatPresets || [];
    streamingPresets = msg.streamingPresets || [];

    const cp = el("chat-preset");
    cp.innerHTML = "";
    chatPresets.forEach((p, idx) => {
      const o = document.createElement("option");
      o.value = String(idx);
      o.textContent = p.name;
      if (p.name === s.presetName) o.selected = true;
      cp.appendChild(o);
    });

    const lp = el("live-preset");
    lp.innerHTML = "";
    streamingPresets.forEach((p, idx) => {
      const o = document.createElement("option");
      o.value = String(idx);
      o.textContent = p.name;
      if (p.name === s.streamingPresetName) o.selected = true;
      lp.appendChild(o);
    });

    const acc = el("voice-accent");
    acc.innerHTML = "";
    (msg.accents || []).forEach((a) => {
      const o = document.createElement("option");
      o.value = a.id;
      o.textContent = a.label;
      if (a.id === s.voiceAccent) o.selected = true;
      acc.appendChild(o);
    });

    const disp = el("display-select");
    disp.innerHTML = "";
    (msg.displays || []).forEach((d) => {
      const o = document.createElement("option");
      o.value = String(d.index);
      o.textContent = d.name;
      if (d.index === s.displayIndex) o.selected = true;
      disp.appendChild(o);
    });

    el("chat-protocol").value = s.protocol || "Auto";
    el("chat-url").value = s.endpointUrl || "";
    el("chat-model").value = s.model || "";
    chatKeyState = normalizeSecretState(s.apiKey, !!s.hasApiKey);
    syncSecretUi(el("chat-key"), el("chat-key-saved"), el("btn-clear-chat-key"), chatKeyState, "Optional for local Ollama");
    el("chk-stream-chat").checked = !!s.streamChat;

    el("live-engine").value = s.liveEngine || "ChatModel";
    el("live-protocol").value = s.streamingProtocol || "Auto";
    el("live-url").value = s.streamingEndpointUrl || "";
    el("live-model").value = s.liveModel || "";
    liveKeyState = normalizeSecretState(s.liveApiKey, !!s.hasLiveApiKey);
    syncSecretUi(el("live-key"), el("live-key-saved"), el("btn-clear-live-key"), liveKeyState, "Optional for local Ollama");
    el("chk-live-speak").checked = !!s.liveSpeak;

    el("mouse-speed").value = s.mouseSpeed || "Normal";
    el("daily-cap").value = s.dailyCap || 0;
    el("voice-gender").value = String(s.voiceGender || "Female").toLowerCase() === "male" ? "Male" : "Female";
    el("voice-rate").value = s.voiceRate ?? 1.0;
    el("voice-vol").value = s.voiceVolume ?? 1.0;
    el("chk-speak").checked = !!s.speakResponses;
    el("chk-popups").checked = s.showJsPopups !== false;
    el("chk-confirm").checked = s.confirmRisky !== false;
    el("chk-log").checked = !!s.keepActionLog;
    el("custom-instr").value = s.customInstructions || "";

    vectorDbsState.forEach((v) => { if (v.confirmClearTimer) clearTimeout(v.confirmClearTimer); });
    const rawMcp = Array.isArray(s.mcpServers) ? s.mcpServers : [];
    const rawVdb = Array.isArray(s.vectorDbs) ? s.vectorDbs : (s.vectorDb ? [s.vectorDb] : []);
    mcpServersState = rawMcp.map(normalizeMcpServer);
    vectorDbsState = rawVdb.map(normalizeVectorDb);
    renderMcpList();
    renderVdbList();
    updateToolsTabDot();

    applyModeUi(s.mode);
    updatePresetHints();
    updateVoiceLabels();
  }

  function collectSettings() {
    const isLive = el("radio-live").checked;
    const cpIdx = Number(el("chat-preset").value);
    const lpIdx = Number(el("live-preset").value);
    const out = {
      theme: el("theme-select").value || activeTheme,
      mode: isLive ? "Live" : "Chat",
      speed: currentSettings.speed || "Default",
      mouseSpeed: el("mouse-speed").value || "Normal",
      presetName: chatPresets[cpIdx]?.name || currentSettings.presetName || "",
      protocol: el("chat-protocol").value,
      endpointUrl: el("chat-url").value.trim(),
      model: el("chat-model").value.trim(),
      streamChat: el("chk-stream-chat").checked,
      streamingPresetName: streamingPresets[lpIdx]?.name || currentSettings.streamingPresetName || "",
      streamingProtocol: el("live-protocol").value,
      streamingEndpointUrl: el("live-url").value.trim(),
      liveEngine: el("live-engine").value,
      liveModel: el("live-model").value.trim(),
      liveSpeak: el("chk-live-speak").checked,
      voiceGender: el("voice-gender").value,
      voiceAccent: el("voice-accent").value,
      voiceRate: Number(el("voice-rate").value) || 1.0,
      voiceVolume: Number(el("voice-vol").value) || 1.0,
      speakResponses: el("chk-speak").checked,
      showJsPopups: el("chk-popups").checked,
      confirmRisky: el("chk-confirm").checked,
      keepActionLog: el("chk-log").checked,
      dailyCap: Math.max(0, Number(el("daily-cap").value) || 0),
      displayIndex: Number(el("display-select").value) || 0,
      customInstructions: el("custom-instr").value,
      mcpServers: mcpServersState.map(serializeMcpServer),
      vectorDbs: vectorDbsState.map(serializeVectorDb)
    };
    applySecretToPayload(out, "apiKey", "hasApiKey", chatKeyState);
    applySecretToPayload(out, "liveApiKey", "hasLiveApiKey", liveKeyState);
    return out;
  }

  function renderHistory(entries) {
    const list = el("history-list");
    list.innerHTML = "";
    if (!entries || entries.length === 0) {
      const empty = document.createElement("div");
      empty.className = "status-line";
      empty.style.padding = "12px";
      empty.textContent = "No activity yet.";
      list.appendChild(empty);
      return;
    }
    entries.forEach((e) => {
      const row = document.createElement("div");
      row.className = "hist-row";
      const tm = document.createElement("span"); tm.className = "hist-time"; tm.textContent = e.time || "";
      const kd = document.createElement("span"); kd.className = "hist-kind"; kd.textContent = e.kind || "";
      const sm = document.createElement("span"); sm.textContent = e.summary || "";
      row.appendChild(tm); row.appendChild(kd); row.appendChild(sm);
      list.appendChild(row);
    });
  }

  function showConfirm(req) {
    hideTip();
    clearCountdown();
    activeConfirmId = req.requestId;
    el("cf-title").textContent = String(req.title ?? "").trim() || "Approval Required";
    el("cf-risk").textContent = (req.risk || "High").toUpperCase();
    el("cf-action").textContent = String(req.actionDescription ?? "").trim() ? req.actionDescription : "—";
    el("cf-app").textContent = String(req.targetApplication ?? "").trim() ? req.targetApplication : "—";
    el("cf-target").textContent = String(req.targetControl ?? "").trim() ? req.targetControl : "—";
    const reasonsTxt = Array.isArray(req.reasons) ? req.reasons.filter(Boolean).join("; ") : String(req.reasons || "");
    el("cf-reasons").textContent = reasonsTxt.trim() ? reasonsTxt : "—";
    el("cf-modify").value = "";
    el("confirm-backdrop").classList.remove("hidden");
    notifyResize();

    let sec = Math.max(10, Number(req.timeoutSeconds) || 60);
    el("cf-countdown").textContent = `${sec}s · Say approve/cancel`;
    countdownTimer = setInterval(() => {
      sec--;
      if (sec <= 0) finishConfirm(false, true, "");
      else el("cf-countdown").textContent = `${sec}s · Say approve/cancel`;
    }, 1000);
  }

  function finishConfirm(approved, timedOut, modifiedInstruction) {
    if (!activeConfirmId) return;
    hideTip();
    clearCountdown();
    const id = activeConfirmId;
    activeConfirmId = null;
    el("confirm-backdrop").classList.add("hidden");
    notifyResize();
    post({ type: "confirm_result", requestId: id, approved: !!approved, timedOut: !!timedOut, modifiedInstruction: modifiedInstruction || "" });
  }

  let activeFormCollectors = null;

  const SAFE_HTML_TAGS = new Set([
    "div", "span", "p", "br", "hr", "h1", "h2", "h3", "h4", "h5", "h6",
    "b", "strong", "i", "em", "u", "s", "small", "sub", "sup", "mark", "kbd",
    "ul", "ol", "li", "dl", "dt", "dd", "table", "thead", "tbody", "tfoot", "tr", "th", "td", "caption",
    "code", "pre", "blockquote", "a", "img", "details", "summary", "label", "progress", "meter"
  ]);
  const SAFE_HTML_ATTRS = new Set(["href", "src", "alt", "title", "colspan", "rowspan", "align", "class", "open", "value", "max", "min"]);

  function isSafeHref(raw, allowMailto) {
    const compact = String(raw || "").replace(/[\s\u0000-\u001F]+/g, "").toLowerCase();
    return compact.startsWith("https://") || compact.startsWith("http://") || (allowMailto && compact.startsWith("mailto:"));
  }

  function renderSafeHtml(container, rawHtml) {
    if (!container) return;
    container.innerHTML = "";
    const tpl = document.createElement("template");
    tpl.innerHTML = String(rawHtml || "");
    const cleanNode = (node) => {
      if (node.nodeType === Node.TEXT_NODE) return document.createTextNode(node.nodeValue || "");
      if (node.nodeType !== Node.ELEMENT_NODE) return null;
      const tag = node.tagName.toLowerCase();
      if (tag === "script" || tag === "style" || tag === "iframe" || tag === "object" || tag === "embed" || tag === "svg" || tag === "math" || tag === "form") return null;
      if (!SAFE_HTML_TAGS.has(tag)) {
        const frag = document.createDocumentFragment();
        node.childNodes.forEach((ch) => { const c = cleanNode(ch); if (c) frag.appendChild(c); });
        return frag;
      }
      const out = document.createElement(tag);
      Array.from(node.attributes).forEach((attr) => {
        const name = attr.name.toLowerCase();
        if (name.startsWith("on") || !SAFE_HTML_ATTRS.has(name)) return;
        const val = attr.value || "";
        if (name === "href" && !isSafeHref(val, true)) return;
        if (name === "src" && (tag !== "img" || !isSafeHref(val, false))) return;
        if (name === "class") {
          const safeCls = val.replace(/[^a-zA-Z0-9 _-]/g, "").trim();
          if (!safeCls) return;
          out.setAttribute("class", safeCls);
          return;
        }
        out.setAttribute(name, val);
      });
      if (tag === "a" && out.hasAttribute("href")) {
        out.setAttribute("target", "_blank");
        out.setAttribute("rel", "noopener noreferrer");
      }
      node.childNodes.forEach((ch) => { const c = cleanNode(ch); if (c) out.appendChild(c); });
      return out;
    };
    tpl.content.childNodes.forEach((ch) => { const c = cleanNode(ch); if (c) container.appendChild(c); });
  }

  function showInput(req) {
    hideTip();
    activeInputId = req.requestId;
    activeFormCollectors = null;
    el("in-title").textContent = String(req.title ?? "").trim() || "Input Needed";

    const htmlEl = el("in-html");
    const htmlStr = String(req.html || "").trim();
    if (htmlEl) {
      if (htmlStr) { renderSafeHtml(htmlEl, htmlStr); htmlEl.classList.remove("hidden"); }
      else { htmlEl.innerHTML = ""; htmlEl.classList.add("hidden"); }
    }

    const pStr = String(req.prompt ?? "").trim();
    el("in-prompt").textContent = pStr ? req.prompt : "";
    el("in-prompt").classList.toggle("hidden", !pStr);

    const errEl = el("in-err");
    if (errEl) { errEl.textContent = ""; errEl.classList.add("hidden"); }

    const box = el("in-choices");
    box.innerHTML = "";
    const choices = Array.isArray(req.choices) ? req.choices : [];
    choices.forEach((ch) => {
      const b = document.createElement("button");
      b.type = "button";
      b.className = "pill-btn";
      b.textContent = ch;
      b.addEventListener("click", () => finishInput(true, ch));
      box.appendChild(b);
    });
    box.classList.toggle("hidden", choices.length === 0);

    const submitBtn = el("in-submit");
    if (submitBtn && submitBtn.querySelector("span"))
      submitBtn.querySelector("span").textContent = req.submitLabel || "Send";

    const formEl = el("in-form");
    const fields = Array.isArray(req.fields) ? req.fields : [];
    const singleField = el("in-field");
    if (formEl && fields.length > 0) {
      formEl.innerHTML = "";
      const collectors = [];
      fields.forEach((f, idx) => {
        const wrap = document.createElement("div");
        wrap.className = "dyn-field";
        const fType = String(f.type || "text").toLowerCase();
        const fName = String(f.name || ("field_" + idx));
        const fLabel = String(f.label || fName) + (f.required ? " *" : "");
        if (fType === "checkbox") {
          const lb = document.createElement("label");
          lb.className = "dyn-check";
          const cb = document.createElement("input");
          cb.type = "checkbox";
          cb.checked = String(f.value || "").toLowerCase() === "true";
          lb.appendChild(cb);
          lb.appendChild(document.createTextNode(fLabel));
          wrap.appendChild(lb);
          collectors.push({ name: fName, label: f.label || fName, required: !!f.required, get: () => (cb.checked ? "true" : "false") });
        } else if (fType === "radio" && Array.isArray(f.options)) {
          const lb = document.createElement("label");
          lb.textContent = fLabel;
          wrap.appendChild(lb);
          const grp = document.createElement("div");
          grp.className = "dyn-radio-group";
          const rName = "ns_r_" + idx + "_" + Math.random().toString(36).slice(2, 6);
          const inputs = [];
          f.options.forEach((opt) => {
            const rl = document.createElement("label");
            rl.className = "dyn-check";
            const rb = document.createElement("input");
            rb.type = "radio";
            rb.name = rName;
            rb.value = opt;
            if (opt === f.value) rb.checked = true;
            rl.appendChild(rb);
            rl.appendChild(document.createTextNode(opt));
            grp.appendChild(rl);
            inputs.push(rb);
          });
          wrap.appendChild(grp);
          collectors.push({ name: fName, label: f.label || fName, required: !!f.required, get: () => (inputs.find((x) => x.checked)?.value || "") });
        } else if (fType === "select") {
          const lb = document.createElement("label");
          lb.textContent = fLabel;
          const sel = document.createElement("select");
          sel.className = "cmd-input";
          (Array.isArray(f.options) ? f.options : []).forEach((opt) => {
            const o = document.createElement("option");
            o.value = opt; o.textContent = opt;
            if (opt === f.value) o.selected = true;
            sel.appendChild(o);
          });
          wrap.appendChild(lb); wrap.appendChild(sel);
          collectors.push({ name: fName, label: f.label || fName, required: !!f.required, get: () => sel.value });
        } else if (fType === "textarea") {
          const lb = document.createElement("label");
          lb.textContent = fLabel;
          const ta = document.createElement("textarea");
          ta.className = "cmd-input";
          ta.value = f.value || "";
          ta.placeholder = f.placeholder || "";
          wrap.appendChild(lb); wrap.appendChild(ta);
          collectors.push({ name: fName, label: f.label || fName, required: !!f.required, get: () => ta.value.trim() });
        } else {
          const lb = document.createElement("label");
          lb.textContent = fLabel;
          const inp = document.createElement("input");
          inp.className = "cmd-input";
          inp.type = ["number", "email", "date", "password"].includes(fType) ? fType : "text";
          inp.value = f.value || "";
          inp.placeholder = f.placeholder || "";
          wrap.appendChild(lb); wrap.appendChild(inp);
          collectors.push({ name: fName, label: f.label || fName, required: !!f.required, get: () => inp.value.trim() });
        }
        formEl.appendChild(wrap);
      });
      activeFormCollectors = collectors;
      formEl.classList.remove("hidden");
      if (singleField) singleField.classList.add("hidden");
    } else {
      if (formEl) { formEl.innerHTML = ""; formEl.classList.add("hidden"); }
      if (singleField) {
        singleField.classList.remove("hidden");
        singleField.type = req.sensitive ? "password" : "text";
        singleField.value = req.defaultValue || "";
        singleField.placeholder = req.placeholder || "Type your response…";
      }
    }

    el("input-backdrop").classList.remove("hidden");
    notifyResize();
    if (fields.length > 0) formEl?.querySelector("input,textarea,select")?.focus();
    else singleField?.focus();
  }

  function finishInput(submitted, value) {
    if (!activeInputId) return;
    let formValues = null;
    let finalVal = value || "";
    if (submitted && activeFormCollectors) {
      formValues = {};
      for (const c of activeFormCollectors) {
        const v = c.get();
        if (c.required && (!v || v === "false")) {
          const errEl = el("in-err");
          if (errEl) { errEl.textContent = `${c.label} is required.`; errEl.classList.remove("hidden"); }
          return;
        }
        formValues[c.name] = v;
      }
      if (!finalVal) finalVal = Object.entries(formValues).map(([k, v]) => `${k}=${v}`).join("; ");
    }
    hideTip();
    const id = activeInputId;
    activeInputId = null;
    activeFormCollectors = null;
    el("input-backdrop").classList.add("hidden");
    notifyResize();
    const payload = { type: "input_result", requestId: id, submitted: !!submitted, value: finalVal };
    if (formValues) payload.formValues = formValues;
    post(payload);
  }

  function isTtsEchoActive() {
    const now = Date.now();
    const synth = typeof window !== "undefined" ? window.speechSynthesis : null;
    if (synth && (synth.speaking || synth.pending)) return true;
    const nsv = typeof window !== "undefined" ? window.nsVoice : null;
    if (nsv && (
      nsv.speaking ||
      nsv.isSpeaking ||
      (typeof nsv.isSuppressed === "function" && nsv.isSuppressed()) ||
      (typeof nsv.lastEndedAt === "number" && nsv.lastEndedAt > 0 && (now - nsv.lastEndedAt) < 1000) ||
      (typeof nsv.cooldownUntil === "number" && now < nsv.cooldownUntil)
    )) return true;
    if (localTtsSpeaking || now < ttsPreSuppressUntil) return true;
    if (localTtsEndedAt > 0 && (now - localTtsEndedAt) < 1000) return true;
    return false;
  }

  let activeSpeechTarget = "cmd";

  function resetSpeechUi(statusMsg) {
    el("mic-label").textContent = "OFF";
    setTip(el("mic-badge"), "Microphone / Live status");
    el("mic-badge").classList.remove("active");
    el("btn-voice-in")?.classList.remove("recording");
    el("btn-chat-mic")?.classList.remove("recording");
    activeSpeechTarget = "cmd";
    if (typeof statusMsg === "string") showStatus(statusMsg, false);
  }

  function stopWebSpeechFallback(statusMsg) {
    speechWantActive = false;
    speechDeferCount = 0;
    if (speechStartTimer) {
      clearTimeout(speechStartTimer);
      speechStartTimer = null;
    }
    const rec = activeSpeechRec;
    activeSpeechRec = null;
    if (rec) {
      try {
        if (typeof rec.abort === "function") rec.abort();
        else if (typeof rec.stop === "function") rec.stop();
      } catch (_) {}
    }
    resetSpeechUi(statusMsg);
  }

  function startWebSpeechFallback(target) {
    const forChat = target === "chat";
    if (speechWantActive || activeSpeechRec || speechStartTimer) {
      if (forChat && activeSpeechTarget === "chat") stopWebSpeechFallback("Voice stopped.");
      return;
    }
    const SR = window.SpeechRecognition || window.webkitSpeechRecognition;
    if (!SR) {
      resetSpeechUi(forChat ? "Voice transcription unavailable — type or configure an STT API key." : "Voice unavailable here — type your command.");
      return;
    }
    activeSpeechTarget = forChat ? "chat" : "cmd";
    speechWantActive = true;
    speechDeferCount = 0;

    const beginRecognition = () => {
      if (!speechWantActive) return;
      if (isTtsEchoActive()) {
        if (speechDeferCount >= 30) {
          stopWebSpeechFallback("Voice paused while speaking.");
          return;
        }
        speechDeferCount++;
        speechStartTimer = setTimeout(beginRecognition, 200);
        return;
      }
      speechStartTimer = null;
      const rec = new SR();
      activeSpeechRec = rec;
      rec.lang = "en-US";
      rec.interimResults = false;
      rec.maxAlternatives = 1;
      el("mic-label").textContent = "MIC";
      setTip(el("mic-badge"), forChat ? "Transcribing to Chat" : "Listening (Web Speech)");
      el("mic-badge").classList.add("active");
      el(forChat ? "btn-chat-mic" : "btn-voice-in")?.classList.add("recording");
      showStatus(forChat ? "Listening for chat…" : "Listening…", false);
      rec.onresult = (ev) => {
        if (rec !== activeSpeechRec) return;
        const txt = String(ev.results?.[0]?.[0]?.transcript || "").trim();
        if (!txt) return;
        if (forChat) {
          const ci = el("chat-input");
          if (ci) {
            ci.value = (ci.value ? ci.value + " " : "") + txt;
            ci.focus();
          }
          el("btn-chat-mic")?.classList.remove("recording");
          stopWebSpeechFallback("Transcribed to chat.");
          return;
        }
        const isStopCmd = /^\s*(?:stop|cancel|abort|halt|quiet|shut up|be quiet|never\s?mind)(?:\s+(?:please|now|nano|nanosky))?\s*[.!?]*$/i.test(txt);
        if (isTtsEchoActive() && !isStopCmd) return;
        post({ type: "voice_transcript", text: txt });
      };
      rec.onend = () => {
        if (rec !== activeSpeechRec) return;
        activeSpeechRec = null;
        speechWantActive = false;
        resetSpeechUi();
      };
      rec.onerror = (ev) => {
        if (rec !== activeSpeechRec) return;
        activeSpeechRec = null;
        speechWantActive = false;
        const code = String(ev?.error || "");
        const hint = code === "not-allowed" ? "Microphone permission denied."
          : code === "no-speech" ? "No speech detected — try again."
          : code === "network" ? "Browser speech unavailable (offline/network error)."
          : code === "audio-capture" ? "No microphone detected."
          : "Voice stopped.";
        resetSpeechUi(hint);
      };
      try {
        rec.start();
      } catch (_) {
        if (rec === activeSpeechRec) {
          activeSpeechRec = null;
          speechWantActive = false;
          resetSpeechUi("Voice stopped.");
        }
      }
    };

    beginRecognition();
  }

  function runCommand() {
    const input = el("cmd-input");
    const text = input.value.trim();
    if (!text) return;
    cmdHistory.push(text);
    if (cmdHistory.length > 30) cmdHistory.shift();
    histCursor = cmdHistory.length;
    input.value = "";
    post({ type: "run_command", text });
  }

  // Event wiring
  el("btn-run").addEventListener("click", runCommand);
  el("btn-stop").addEventListener("click", () => { stopWebSpeechFallback(); post({ type: "stop" }); });
  el("btn-pause").addEventListener("click", () => post({ type: "toggle_pause" }));
  el("btn-mode").addEventListener("click", () => post({ type: "toggle_mode" }));
  el("btn-speed").addEventListener("click", () => post({ type: "toggle_speed" }));
  el("btn-speak").addEventListener("click", () => post({ type: "toggle_voice" }));
  el("btn-win-min").addEventListener("click", () => post({ type: "minimize_window" }));
  el("btn-win-restore")?.addEventListener("click", () => {
    hideTip();
    closeDrawers();
    el("chat-panel")?.classList.add("hidden");
    el("btn-chat")?.classList.remove("active");
    post({ type: "restore_window" });
  });
  el("btn-win-close").addEventListener("click", () => post({ type: "close_window" }));
  el("btn-win-zoom")?.addEventListener("click", () => {
    hideTip();
    if (!el("settings-panel").classList.contains("hidden") || !el("history-panel").classList.contains("hidden")) {
      closeDrawers();
      notifyResize();
      return;
    }
    el("btn-actions")?.click();
  });

  el("btn-theme").addEventListener("click", () => {
    const idx = themes.findIndex((t) => t.id === activeTheme);
    const next = themes[(idx + 1) % themes.length];
    applyTheme(next.id, true);
    redrawPad();
    post({ type: "set_theme", theme: next.id });
  });
  el("theme-select").addEventListener("change", (e) => {
    const id = e.target.value;
    applyTheme(id, true);
    redrawPad();
    post({ type: "set_theme", theme: id });
  });

  el("cmd-input").addEventListener("keydown", (e) => {
    if (e.key === "Enter") { e.preventDefault(); runCommand(); }
    else if (e.key === "ArrowUp" && cmdHistory.length > 0) {
      histCursor = Math.max(0, histCursor - 1);
      el("cmd-input").value = cmdHistory[histCursor] || "";
    } else if (e.key === "ArrowDown" && cmdHistory.length > 0) {
      histCursor = Math.min(cmdHistory.length, histCursor + 1);
      el("cmd-input").value = cmdHistory[histCursor] || "";
    } else if (e.key === "Escape") {
      if (document.querySelector(".modal-backdrop:not(.hidden)")) return;
      stopWebSpeechFallback();
      post({ type: "stop" });
    }
  });

  el("btn-voice-in").addEventListener("click", () => {
    if (nativeMicSupported) post({ type: "toggle_mic" });
    else if (speechWantActive || activeSpeechRec || speechStartTimer) stopWebSpeechFallback("Voice stopped.");
    else startWebSpeechFallback();
  });

  el("btn-actions").addEventListener("click", () => {
    hideTip();
    const open = el("actions-menu").classList.contains("hidden");
    closeDrawers();
    el("actions-menu").classList.toggle("hidden", !open);
    el("btn-actions").classList.toggle("active", open);
    notifyResize();
  });
  el("actions-menu").addEventListener("click", (e) => {
    const btn = e.target.closest("button");
    if (!btn) return;
    hideTip();
    el("actions-menu").classList.add("hidden");
    el("btn-actions")?.classList.remove("active");
    notifyResize();
    if (btn.dataset.action === "draw") post({ type: "start_draw" });
    else if (btn.dataset.action === "draw_pad") post({ type: "open_draw_pad" });
    else if (btn.dataset.action === "clear_draw") post({ type: "clear_drawings" });
    else if (btn.dataset.action === "inspect") post({ type: "quick_inspect" });
    else if (btn.dataset.action === "open_log") post({ type: "open_log" });
    else if (btn.dataset.cmd) post({ type: "run_command", text: btn.dataset.cmd });
  });

  function selectSettingsTab(tabId) {
    hideTip();
    document.querySelectorAll(".tab-btn").forEach((b) => {
      const on = b.dataset.tab === tabId;
      b.classList.toggle("active", on);
      b.setAttribute("aria-selected", on ? "true" : "false");
    });
    document.querySelectorAll(".tab-pane").forEach((p) => {
      p.classList.toggle("hidden", p.id !== "tab-pane-" + tabId);
    });
  }
  document.querySelectorAll(".tab-btn").forEach((b) => {
    b.addEventListener("click", () => selectSettingsTab(b.dataset.tab));
  });

  function syncSliderPct(inp) {
    if (!inp) return;
    const min = Number(inp.min) || 0;
    const max = Number(inp.max) || 1;
    const val = Number(inp.value) || min;
    const pct = Math.max(0, Math.min(100, ((val - min) / Math.max(0.001, max - min)) * 100));
    inp.style.setProperty("--slider-pct", pct.toFixed(1) + "%");
  }
  function updateVoiceLabels() {
    const rateEl = el("voice-rate");
    const volEl = el("voice-vol");
    if (el("rate-val")) el("rate-val").textContent = (Number(rateEl?.value) || 1.0).toFixed(2).replace(/\.00$/, ".0") + "×";
    if (el("vol-val")) el("vol-val").textContent = Math.round((Number(volEl?.value) || 1.0) * 100) + "%";
    syncSliderPct(rateEl);
    syncSliderPct(volEl);
  }
  el("voice-rate").addEventListener("input", updateVoiceLabels);
  el("voice-vol").addEventListener("input", updateVoiceLabels);

  el("btn-settings").addEventListener("click", () => {
    hideTip();
    const open = el("settings-panel").classList.contains("hidden");
    closeDrawers();
    el("settings-panel").classList.toggle("hidden", !open);
    el("btn-settings").classList.toggle("active", open);
    if (open) {
      updateVoiceLabels();
      selectSettingsTab(el("radio-live").checked ? "live" : "chat");
    }
    notifyResize();
  });
  el("btn-close-settings").addEventListener("click", () => {
    hideTip();
    el("settings-panel").classList.add("hidden");
    el("btn-settings")?.classList.remove("active");
    notifyResize();
  });

  el("btn-history").addEventListener("click", () => {
    hideTip();
    const open = el("history-panel").classList.contains("hidden");
    closeDrawers();
    el("history-panel").classList.toggle("hidden", !open);
    el("btn-history").classList.toggle("active", open);
    if (open) post({ type: "get_history" });
    notifyResize();
  });
  el("btn-close-history").addEventListener("click", () => {
    hideTip();
    el("history-panel").classList.add("hidden");
    el("btn-history")?.classList.remove("active");
    notifyResize();
  });
  el("btn-open-log-2").addEventListener("click", () => post({ type: "open_log" }));
  el("btn-clear-history").addEventListener("click", () => post({ type: "clear_history" }));
  el("btn-reset-session").addEventListener("click", () => post({ type: "reset_session" }));

  el("chat-key").addEventListener("input", (e) => {
    onSecretInputEdit(e.target.value, chatKeyState, el("chat-key-saved"), el("btn-clear-chat-key"), el("chat-key"), "Optional for local Ollama");
  });
  el("btn-clear-chat-key")?.addEventListener("click", () => {
    clearSecretState(chatKeyState, el("chat-key"), el("chat-key-saved"), el("btn-clear-chat-key"), "Optional for local Ollama");
  });
  el("live-key").addEventListener("input", (e) => {
    onSecretInputEdit(e.target.value, liveKeyState, el("live-key-saved"), el("btn-clear-live-key"), el("live-key"), "Optional for local Ollama");
  });
  el("btn-clear-live-key")?.addEventListener("click", () => {
    clearSecretState(liveKeyState, el("live-key"), el("live-key-saved"), el("btn-clear-live-key"), "Optional for local Ollama");
  });

  el("chk-show-chat-key").addEventListener("change", (e) => {
    el("chat-key").type = e.target.checked ? "text" : "password";
  });
  el("chk-show-live-key").addEventListener("change", (e) => {
    el("live-key").type = e.target.checked ? "text" : "password";
  });

  el("radio-chat").addEventListener("change", () => applyModeUi("Chat"));
  el("radio-live").addEventListener("change", () => applyModeUi("Live"));

  el("chat-preset").addEventListener("change", () => {
    const p = chatPresets[Number(el("chat-preset").value)];
    if (!p) return;
    el("chat-protocol").value = p.protocol || "Auto";
    if (p.endpointUrl) el("chat-url").value = p.endpointUrl;
    if (p.model) el("chat-model").value = p.model;
    updatePresetHints();
  });
  el("live-preset").addEventListener("change", () => {
    const p = streamingPresets[Number(el("live-preset").value)];
    if (!p) return;
    el("live-engine").value = p.engine || "ChatModel";
    el("live-protocol").value = p.protocol || "Auto";
    if (p.endpointUrl) el("live-url").value = p.endpointUrl;
    if (p.model) el("live-model").value = p.model;
    updatePresetHints();
  });

  el("btn-add-mcp")?.addEventListener("click", () => {
    const srv = normalizeMcpServer({ id: genId("mcp"), name: "", transport: "stdio", enabled: true, confirmCalls: true });
    srv.expanded = true;
    mcpServersState.push(srv);
    renderMcpList();
    updateToolsTabDot();
  });

  el("btn-add-vdb")?.addEventListener("click", () => {
    const vdb = normalizeVectorDb({ id: genId("vdb"), name: "", provider: "localjson", collection: "nanosky", embedding: "local", topK: 5, minScore: 0.25, enabled: true, autoInjectRag: true });
    vdb.expanded = true;
    vectorDbsState.push(vdb);
    renderVdbList();
    updateToolsTabDot();
  });

  el("btn-save-settings").addEventListener("click", () => {
    hideTip();
    if (!validateToolsBeforeSave()) return;
    post({ type: "save_settings", settings: collectSettings() });
    el("settings-panel").classList.add("hidden");
    el("btn-settings")?.classList.remove("active");
    notifyResize();
  });
  el("btn-test-api").addEventListener("click", () => {
    post({ type: "save_settings", settings: collectSettings() });
    el("test-status").textContent = "Testing…";
    post({ type: "test_active_api" });
  });
  el("btn-preview-voice").addEventListener("click", () => {
    const s = collectSettings();
    post({ type: "save_settings", settings: s });
    post({
      type: "preview_voice",
      voiceGender: s.voiceGender,
      voiceAccent: s.voiceAccent,
      voiceRate: s.voiceRate,
      voiceVolume: s.voiceVolume
    });
  });
  el("btn-refresh-chat-models").addEventListener("click", () => {
    const url = el("chat-url").value.trim() || "http://localhost:11434";
    el("chat-hint").textContent = "Checking local Ollama models…";
    post({ type: "list_ollama_models", target: "chat", url });
  });
  el("btn-refresh-live-models").addEventListener("click", () => {
    const url = el("live-url").value.trim() || "http://localhost:11434";
    el("live-hint").textContent = "Checking local Ollama models…";
    post({ type: "list_ollama_models", target: "live", url });
  });

  el("cf-approve").addEventListener("click", () => finishConfirm(true, false, ""));
  el("cf-deny").addEventListener("click", () => finishConfirm(false, false, ""));
  el("cf-close")?.addEventListener("click", () => finishConfirm(false, false, ""));
  el("cf-modify-btn").addEventListener("click", () => finishConfirm(false, false, el("cf-modify").value.trim()));
  el("in-submit").addEventListener("click", () => finishInput(true, el("in-field").value.trim()));
  el("in-cancel").addEventListener("click", () => finishInput(false, ""));
  el("in-close")?.addEventListener("click", () => finishInput(false, ""));
  el("in-field").addEventListener("keydown", (e) => {
    if (e.key === "Enter") { e.preventDefault(); finishInput(true, el("in-field").value.trim()); }
    else if (e.key === "Escape") finishInput(false, "");
  });

  const closeInspect = () => { hideTip(); el("inspect-backdrop").classList.add("hidden"); notifyResize(); };
  el("insp-close").addEventListener("click", closeInspect);
  el("insp-ok").addEventListener("click", closeInspect);

  let annTimer = null;
  let msgTimer = null;
  const closeAnn = () => { hideTip(); if (annTimer) { clearTimeout(annTimer); annTimer = null; } el("annotation-backdrop").classList.add("hidden"); notifyResize(); };
  const closeMsg = () => { hideTip(); if (msgTimer) { clearTimeout(msgTimer); msgTimer = null; } el("message-backdrop").classList.add("hidden"); notifyResize(); };
  el("ann-close").addEventListener("click", closeAnn);
  el("ann-ok").addEventListener("click", closeAnn);
  el("ann-clear").addEventListener("click", () => { post({ type: "clear_annotations" }); closeAnn(); });
  el("msg-close").addEventListener("click", closeMsg);
  el("msg-ok").addEventListener("click", closeMsg);

  // Interactive HTML5 Canvas Draw & Annotate Pad (theme-matched across all platforms)
  const drawShapes = [];
  let drawTool = "pen";
  let drawCur = null;
  function redrawPad() {
    const cvs = el("draw-canvas");
    if (!cvs) return;
    const ctx = cvs.getContext("2d");
    const accent = getComputedStyle(document.documentElement).getPropertyValue("--accent").trim() || "#38bdf8";
    ctx.clearRect(0, 0, cvs.width, cvs.height);
    ctx.strokeStyle = accent;
    ctx.fillStyle = accent;
    ctx.lineWidth = 2.5;
    ctx.lineCap = "round";
    const list = drawCur ? drawShapes.concat([drawCur]) : drawShapes;
    list.forEach((s) => {
      if (s.t === "pen") {
        ctx.beginPath();
        s.pts.forEach((p, i) => (i ? ctx.lineTo(p[0], p[1]) : ctx.moveTo(p[0], p[1])));
        ctx.stroke();
      } else if (s.t === "box") {
        ctx.strokeRect(s.x, s.y, s.x2 - s.x, s.y2 - s.y);
      } else if (s.t === "arrow") {
        ctx.beginPath(); ctx.moveTo(s.x, s.y); ctx.lineTo(s.x2, s.y2); ctx.stroke();
        ctx.beginPath(); ctx.arc(s.x2, s.y2, 4, 0, Math.PI * 2); ctx.fill();
      }
    });
    if (el("draw-count")) el("draw-count").textContent = `${drawShapes.length} shape${drawShapes.length === 1 ? "" : "s"}`;
  }
  const canvasEl = el("draw-canvas");
  if (canvasEl) {
    const padPt = (e) => {
      const r = canvasEl.getBoundingClientRect();
      return [(e.clientX - r.left) * (canvasEl.width / Math.max(1, r.width)), (e.clientY - r.top) * (canvasEl.height / Math.max(1, r.height))];
    };
    canvasEl.addEventListener("pointerdown", (e) => {
      const [x, y] = padPt(e);
      drawCur = drawTool === "pen" ? { t: "pen", pts: [[x, y]] } : { t: drawTool, x, y, x2: x, y2: y };
      redrawPad();
    });
    canvasEl.addEventListener("pointermove", (e) => {
      if (!drawCur) return;
      const [x, y] = padPt(e);
      if (drawCur.t === "pen") drawCur.pts.push([x, y]);
      else { drawCur.x2 = x; drawCur.y2 = y; }
      redrawPad();
    });
    window.addEventListener("pointerup", () => {
      if (!drawCur) return;
      drawShapes.push(drawCur);
      drawCur = null;
      redrawPad();
    });
  }
  document.querySelectorAll("[data-draw-tool]").forEach((btn) => {
    btn.addEventListener("click", () => {
      drawTool = btn.dataset.drawTool;
      document.querySelectorAll("[data-draw-tool]").forEach((x) => x.classList.toggle("active", x.dataset.drawTool === drawTool));
    });
  });
  const closeDraw = () => { hideTip(); el("draw-backdrop").classList.add("hidden"); notifyResize(); };
  el("draw-close").addEventListener("click", closeDraw);
  el("draw-undo").addEventListener("click", () => { drawShapes.pop(); redrawPad(); });
  el("draw-clear").addEventListener("click", () => { drawShapes.length = 0; redrawPad(); });
  el("draw-pin").addEventListener("click", () => {
    post({ type: "annotation_submitted", note: el("draw-note").value.trim(), strokes: drawShapes.length, run: false });
    el("draw-note").value = "";
    drawShapes.length = 0;
    redrawPad();
    closeDraw();
  });
  el("draw-send").addEventListener("click", () => {
    post({ type: "annotation_submitted", note: el("draw-note").value.trim(), strokes: drawShapes.length, run: true });
    el("draw-note").value = "";
    drawShapes.length = 0;
    redrawPad();
    closeDraw();
  });

  document.addEventListener("keydown", (e) => {
    if (e.key === "Escape") {
      if (!el("input-backdrop").classList.contains("hidden")) finishInput(false, "");
      else if (!el("draw-backdrop").classList.contains("hidden")) closeDraw();
      else if (!el("annotation-backdrop").classList.contains("hidden")) closeAnn();
      else if (!el("message-backdrop").classList.contains("hidden")) closeMsg();
      else if (!el("inspect-backdrop").classList.contains("hidden")) closeInspect();
      else if (!el("confirm-backdrop").classList.contains("hidden")) finishConfirm(false, false, "");
    }
  });

  // ------------------------------------------------------------------ Dedicated Chat Mode Window (Chat mode ONLY)
  const chatAttachments = [];
  let chatRouteMode = "auto";
  let chatBusy = false;
  let chatBusyLabel = "Waiting for API…";
  let chatBusyStartMs = 0;
  let chatBusyTimer = null;
  let chatStreamText = "";
  const CHAT_ROUTE_CYCLE = ["auto", "ask", "act"];
  const CHAT_ROUTE_TIPS = {
    auto: "Mode: Auto (replies to questions, runs desktop/Office actions)",
    ask: "Mode: Ask Only (always reply in chat — zero screenshots)",
    act: "Mode: Action (run desktop/Office commands)"
  };
  function stopChatBusyTimer() {
    if (chatBusyTimer) { clearInterval(chatBusyTimer); chatBusyTimer = null; }
  }
  function removeChatWaitingRow() {
    el("chat-waiting-row")?.remove();
    stopChatBusyTimer();
  }
  function mountChatWaitingRow() {
    const box = el("chat-messages");
    if (!box) return;
    removeChatWaitingRow();
    const row = document.createElement("div");
    row.id = "chat-waiting-row";
    row.className = "chat-waiting-row";
    row.setAttribute("role", "status");
    row.setAttribute("aria-label", chatBusyLabel);
    row.innerHTML =
      '<svg class="chat-waiting-svg" viewBox="0 0 36 36" aria-hidden="true">' +
        '<circle cx="18" cy="18" r="14" fill="none" stroke="currentColor" stroke-opacity="0.22" stroke-width="3"/>' +
        '<path d="M18 4a14 14 0 0 1 14 14" fill="none" stroke="currentColor" stroke-width="3" stroke-linecap="round">' +
          '<animateTransform attributeName="transform" type="rotate" from="0 18 18" to="360 18 18" dur="0.9s" repeatCount="indefinite"/>' +
        '</path>' +
        '<circle cx="13" cy="18" r="1.7" fill="currentColor"><animate attributeName="opacity" values="0.25;1;0.25" dur="1.1s" repeatCount="indefinite"/></circle>' +
        '<circle cx="18" cy="18" r="1.7" fill="currentColor"><animate attributeName="opacity" values="0.25;1;0.25" dur="1.1s" begin="0.2s" repeatCount="indefinite"/></circle>' +
        '<circle cx="23" cy="18" r="1.7" fill="currentColor"><animate attributeName="opacity" values="0.25;1;0.25" dur="1.1s" begin="0.4s" repeatCount="indefinite"/></circle>' +
      '</svg>' +
      '<div class="chat-waiting-meta">' +
        '<span class="chat-waiting-label" id="chat-waiting-label"></span>' +
        '<span class="chat-waiting-elapsed" id="chat-waiting-elapsed">0s</span>' +
      '</div>';
    box.appendChild(row);
    const lbl = el("chat-waiting-label");
    if (lbl) lbl.textContent = chatBusyLabel;
    const updateElapsed = () => {
      const eEl = el("chat-waiting-elapsed");
      if (!eEl) return;
      const secs = Math.max(0, Math.floor((Date.now() - chatBusyStartMs) / 1000));
      eEl.textContent = `${secs}s`;
    };
    updateElapsed();
    chatBusyTimer = setInterval(updateElapsed, 1000);
    box.scrollTop = box.scrollHeight;
  }
  function mountOrUpdateChatStream(text) {
    const box = el("chat-messages");
    if (!box) return;
    let node = el("chat-stream-msg");
    if (!node) {
      node = document.createElement("div");
      node.id = "chat-stream-msg";
      node.className = "chat-msg assistant streaming";
      box.appendChild(node);
    }
    node.textContent = text;
    box.scrollTop = box.scrollHeight;
  }
  const closeChatPanel = () => {
    hideTip();
    el("chat-panel")?.classList.add("hidden");
    el("btn-chat")?.classList.remove("active");
    notifyResize();
  };
  function renderChatAttachments() {
    const bar = el("chat-attachments");
    if (!bar) return;
    bar.innerHTML = "";
    bar.classList.toggle("hidden", chatAttachments.length === 0);
    chatAttachments.forEach((att, idx) => {
      const chip = document.createElement("span");
      chip.className = "chat-att-chip";
      const lbl = document.createElement("span");
      const kb = Math.max(1, Math.round((att.sizeBytes || 0) / 1024));
      lbl.textContent = `${att.name} (${kb}KB)`;
      const rm = document.createElement("button");
      rm.type = "button";
      rm.textContent = "×";
      rm.setAttribute("aria-label", "Remove attachment");
      rm.addEventListener("click", () => { chatAttachments.splice(idx, 1); renderChatAttachments(); });
      chip.appendChild(lbl);
      chip.appendChild(rm);
      bar.appendChild(chip);
    });
  }
  function renderChatState(msg) {
    if (!el("chat-panel")) return;
    const isEnabled = msg.enabled !== false;
    el("btn-chat")?.classList.toggle("hidden", !isEnabled);
    if (!isEnabled) { closeChatPanel(); return; }
    const title = msg.active?.title || "Chat";
    if (el("chat-title")) el("chat-title").textContent = title;
    const histList = el("chat-history-list");
    if (histList) {
      histList.innerHTML = "";
      const convs = Array.isArray(msg.conversations) ? msg.conversations.slice(0, 3) : [];
      if (convs.length === 0) {
        const empty = document.createElement("span");
        empty.className = "hint-line";
        empty.textContent = "No saved chats yet (keeps last 3).";
        histList.appendChild(empty);
      } else {
        convs.forEach((c) => {
          const row = document.createElement("div");
          row.className = "chat-hist-item" + (c.id === msg.activeId ? " active" : "");
          const meta = document.createElement("div");
          meta.className = "chat-hist-meta";
          const t = document.createElement("span");
          t.className = "chat-hist-title";
          t.textContent = c.title || "Chat";
          const tm = document.createElement("span");
          tm.className = "chat-hist-time";
          tm.textContent = `${c.updated || ""} · ${c.count || 0} msg`;
          meta.appendChild(t);
          meta.appendChild(tm);
          meta.addEventListener("click", () => {
            post({ type: "chat_select", id: c.id });
            el("chat-history-bar")?.classList.add("hidden");
          });
          const del = document.createElement("button");
          del.type = "button";
          del.className = "chat-hist-del";
          del.setAttribute("data-tooltip", "Delete chat");
          del.setAttribute("aria-label", "Delete chat");
          del.innerHTML = '<svg width="10" height="10" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.1" stroke-linecap="round"><line x1="6" y1="6" x2="18" y2="18"/><line x1="18" y1="6" x2="6" y2="18"/></svg>';
          del.addEventListener("click", (e) => { e.stopPropagation(); post({ type: "chat_delete", id: c.id }); });
          row.appendChild(meta);
          row.appendChild(del);
          histList.appendChild(row);
        });
      }
    }
    const box = el("chat-messages");
    if (box) {
      box.innerHTML = "";
      const msgs = Array.isArray(msg.active?.messages) ? msg.active.messages : [];
      if (msgs.length === 0 && !chatBusy) {
        const empty = document.createElement("div");
        empty.className = "chat-empty";
        empty.textContent = "Chat with Nano, upload any file (Word, Excel, PDF, images, code), or run desktop & Office tasks. Keeps your last 3 chats.";
        box.appendChild(empty);
      } else {
        msgs.forEach((m) => {
          const b = document.createElement("div");
          const cls = m.role === "user" ? "user" : (m.kind === "action" ? "action" : m.kind === "error" ? "error" : "assistant");
          b.className = "chat-msg " + cls;
          if (Array.isArray(m.attachments) && m.attachments.length > 0) {
            const at = document.createElement("div");
            at.className = "chat-msg-atts";
            m.attachments.forEach((a) => {
              const chip = document.createElement("span");
              chip.className = "chat-att-chip";
              chip.textContent = a.name || "file";
              at.appendChild(chip);
            });
            b.appendChild(at);
          }
          const txt = document.createElement("span");
          txt.textContent = String(m.text || "");
          b.appendChild(txt);
          if (m.time) {
            const tm = document.createElement("span");
            tm.className = "chat-msg-time";
            tm.textContent = m.time;
            b.appendChild(tm);
          }
          box.appendChild(b);
        });
      }
      if (chatBusy) {
        if (chatStreamText) mountOrUpdateChatStream(chatStreamText);
        else mountChatWaitingRow();
      }
      box.scrollTop = box.scrollHeight;
    }
  }
  function sendChatMessage() {
    const inp = el("chat-input");
    const text = (inp?.value || "").trim();
    if (!text && chatAttachments.length === 0) return;
    post({ type: "chat_send", text, routeMode: chatRouteMode, attachments: chatAttachments.slice() });
    if (inp) inp.value = "";
    chatAttachments.length = 0;
    renderChatAttachments();
  }
  el("btn-chat")?.addEventListener("click", () => {
    const panel = el("chat-panel");
    if (!panel) return;
    const open = panel.classList.contains("hidden");
    el("settings-panel")?.classList.add("hidden");
    el("history-panel")?.classList.add("hidden");
    el("actions-menu")?.classList.add("hidden");
    el("btn-actions")?.classList.remove("active");
    el("btn-history")?.classList.remove("active");
    panel.classList.toggle("hidden", !open);
    el("btn-chat")?.classList.toggle("active", open);
    if (open) { post({ type: "chat_get_state" }); el("chat-input")?.focus(); }
    notifyResize();
  });
  el("btn-close-chat")?.addEventListener("click", closeChatPanel);
  el("btn-chat-new")?.addEventListener("click", () => {
    chatAttachments.length = 0;
    renderChatAttachments();
    el("chat-history-bar")?.classList.add("hidden");
    post({ type: "chat_new" });
    el("chat-input")?.focus();
  });
  el("btn-chat-history")?.addEventListener("click", () => {
    const bar = el("chat-history-bar");
    if (!bar) return;
    bar.classList.toggle("hidden");
    if (!bar.classList.contains("hidden")) post({ type: "chat_get_state" });
  });
  el("btn-chat-clear-all")?.addEventListener("click", () => post({ type: "chat_clear_all" }));
  el("btn-chat-route")?.addEventListener("click", () => {
    const nextIdx = (CHAT_ROUTE_CYCLE.indexOf(chatRouteMode) + 1) % CHAT_ROUTE_CYCLE.length;
    chatRouteMode = CHAT_ROUTE_CYCLE[nextIdx];
    const btn = el("btn-chat-route");
    if (btn) {
      btn.classList.toggle("active", chatRouteMode !== "auto");
      setTip(btn, CHAT_ROUTE_TIPS[chatRouteMode]);
    }
  });
  el("btn-chat-attach")?.addEventListener("click", () => el("chat-file-input")?.click());
  el("chat-file-input")?.addEventListener("change", (ev) => {
    const files = Array.from(ev.target?.files || []).slice(0, 6);
    files.forEach((file) => {
      if (chatAttachments.length >= 6) return;
      if (file.size > 8 * 1024 * 1024) {
        chatAttachments.push({ name: file.name, contentType: file.type || "application/octet-stream", sizeBytes: file.size, text: `[Large file attached: ${file.name}, ${file.size} bytes]` });
        renderChatAttachments();
        return;
      }
      const reader = new FileReader();
      reader.onload = () => {
        const res = String(reader.result || "");
        const comma = res.indexOf(",");
        const b64 = comma >= 0 ? res.slice(comma + 1) : "";
        chatAttachments.push({ name: file.name, contentType: file.type || "application/octet-stream", sizeBytes: file.size, base64: b64 });
        renderChatAttachments();
      };
      reader.readAsDataURL(file);
    });
    if (ev.target) ev.target.value = "";
  });
  el("btn-chat-mic")?.addEventListener("click", () => {
    if (activeSpeechRec && activeSpeechTarget === "chat") {
      stopWebSpeechFallback("Chat mic stopped.");
      return;
    }
    post({ type: "chat_transcribe" });
  });
  el("btn-chat-send")?.addEventListener("click", sendChatMessage);
  el("chat-input")?.addEventListener("keydown", (e) => {
    if (e.key === "Enter" && !e.shiftKey) { e.preventDefault(); sendChatMessage(); }
  });

  window.nanoskyReceive = function (raw) {
    try {
      const msg = typeof raw === "string" ? JSON.parse(raw) : raw;
      if (msg && msg.type === "speak" && String(msg.text || "").trim()) {
        ttsPreSuppressUntil = Date.now() + 1200;
      } else if (msg && msg.type === "stop_speech") {
        localTtsSpeaking = false;
        localTtsEndedAt = Date.now();
        ttsPreSuppressUntil = 0;
      }
      if (window.nanoskyVoiceHandle && window.nanoskyVoiceHandle(msg)) return;
      switch (msg.type) {
        case "theme":
          applyTheme(msg.theme, true);
          redrawPad();
          break;
        case "state": {
          const c = msg.color || "#22c55e";
          el("state-text").textContent = msg.label || "Ready";
          el("state-badge").dataset.state = String(msg.label || "Ready").toLowerCase();
          el("state-dot").style.background = c;
          el("state-dot").style.boxShadow = `0 0 7px 1px ${c}`;
          el("btn-run").classList.toggle("hidden", !!msg.isActive);
          el("btn-stop").classList.toggle("hidden", !msg.isActive);
          el("btn-pause").classList.toggle("hidden", !msg.isActive && !msg.isPaused);
          setTip(el("btn-pause"), msg.isPaused ? "Resume" : "Pause");
          el("btn-pause").innerHTML = msg.isPaused
            ? '<svg width="12" height="12" viewBox="0 0 24 24" fill="currentColor"><polygon points="6 4 20 12 6 20 6 4"/></svg>'
            : '<svg width="12" height="12" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="6" y="5" width="4" height="14" rx="1"/><rect x="14" y="5" width="4" height="14" rx="1"/></svg>';
          el("cmd-input").placeholder = msg.isActive ? "Redirect… (Enter)" : "Ask Nano…";
          break;
        }
        case "mic_state": {
          const mb = el("mic-badge");
          const rawLbl = String(msg.label || "OFF");
          const shortLbl = rawLbl.replace("MIC OFF", "OFF").replace("LIVE OFF", "LIVE").replace("LISTENING", "MIC").replace("TRANSCRIBING", "STT");
          el("mic-label").textContent = shortLbl;
          setTip(mb, rawLbl);
          const isLiveLbl = rawLbl.startsWith("LIVE");
          mb.classList.toggle("live", isLiveLbl && !!msg.active);
          mb.classList.toggle("active", !isLiveLbl && !!msg.active);
          el("btn-voice-in").classList.toggle("recording", !!msg.recording);
          break;
        }
        case "usage":
          el("usage-text").textContent = msg.cap > 0 ? `${msg.count}/${msg.cap}` : `${msg.count}`;
          break;
        case "status":
          showStatus(msg.message || "", false);
          break;
        case "toast":
          showToast(msg);
          break;
        case "clear_toasts":
          el("toast-stack").innerHTML = "";
          notifyResize();
          break;
        case "settings":
          populateSettings(msg);
          break;
        case "history":
          renderHistory(msg.entries);
          break;
        case "test_result":
          el("test-status").textContent = (msg.ok ? "OK: " : "Failed: ") + (msg.message || "");
          break;
        case "mcp_test_result": {
          const id = String(msg.id || lastPendingMcpId || "");
          clearPendingToolReq("mcp:" + id);
          const srv = mcpServersState.find((s) => s.id === id) || (mcpServersState.length === 1 ? mcpServersState[0] : null);
          if (srv) {
            srv.testing = false;
            const tools = Array.isArray(msg.tools) ? msg.tools : [];
            srv.tools = tools;
            srv.statusKind = msg.ok ? "ok" : "err";
            if (msg.ok) {
              srv.statusText = tools.length > 0
                ? (msg.message ? `${msg.message} (${tools.length} tool${tools.length === 1 ? "" : "s"})` : `${tools.length} tool${tools.length === 1 ? "" : "s"} ready`)
                : (msg.message || "Connected (0 tools reported)");
            } else {
              srv.statusText = "Failed: " + (msg.message || "MCP test failed");
            }
            renderMcpList();
          }
          break;
        }
        case "vectordb_test_result": {
          const id = String(msg.id || lastPendingVdbId || "");
          clearPendingToolReq("vdb:" + id);
          const vdb = vectorDbsState.find((d) => d.id === id) || (vectorDbsState.length === 1 ? vectorDbsState[0] : null);
          if (vdb) {
            vdb.busy = false;
            vdb.confirmClearUntil = 0;
            const count = Number.isFinite(Number(msg.count)) ? Number(msg.count) : null;
            vdb.statusKind = msg.ok ? "ok" : "err";
            if (msg.ok) {
              vdb.statusText = (count !== null ? `${count} item(s) · ` : "") + (msg.message || "OK");
            } else {
              vdb.statusText = "Failed: " + (msg.message || "Vector DB error");
            }
            renderVdbList();
          }
          break;
        }
        case "vectordb_ingest_result": {
          const id = String(msg.id || lastPendingVdbId || "");
          clearPendingToolReq("vdb:" + id);
          const vdb = vectorDbsState.find((d) => d.id === id) || (vectorDbsState.length === 1 ? vectorDbsState[0] : null);
          if (vdb) {
            vdb.busy = false;
            const added = Number.isFinite(Number(msg.addedChunks)) ? Number(msg.addedChunks) : null;
            const count = Number.isFinite(Number(msg.count)) ? Number(msg.count) : null;
            vdb.statusKind = msg.ok ? "ok" : "err";
            if (msg.ok) {
              vdb.ingestText = "";
              vdb.ingestFilePath = "";
              const parts = [];
              if (added !== null) parts.push(`+${added} chunk(s)`);
              if (count !== null) parts.push(`${count} total`);
              if (msg.message) parts.push(msg.message);
              vdb.statusText = parts.join(" · ") || "Ingested";
            } else {
              vdb.statusText = "Failed: " + (msg.message || "Ingest failed");
            }
            renderVdbList();
          }
          break;
        }
        case "ollama_models": {
          const isLive = String(msg.target || "chat").toLowerCase() === "live";
          const dl = el(isLive ? "ollama-live-models" : "ollama-chat-models");
          const inp = el(isLive ? "live-model" : "chat-model");
          const hint = el(isLive ? "live-hint" : "chat-hint");
          const list = Array.isArray(msg.models) ? msg.models : [];
          if (dl) {
            dl.innerHTML = "";
            list.forEach((m) => {
              const o = document.createElement("option");
              o.value = m;
              dl.appendChild(o);
            });
          }
          if (list.length > 0 && inp && !inp.value.trim()) inp.value = list[0];
          if (hint) hint.textContent = msg.message || "";
          el("test-status").textContent = msg.message || "";
          break;
        }
        case "confirm":
          showConfirm(msg);
          break;
        case "dismiss_confirm":
          if (activeConfirmId && (!msg.requestId || activeConfirmId === msg.requestId)) {
            hideTip();
            clearCountdown();
            activeConfirmId = null;
            el("confirm-backdrop").classList.add("hidden");
            notifyResize();
          }
          break;
        case "input":
          showInput(msg);
          break;
        case "annotation":
          hideTip();
          if (annTimer) { clearTimeout(annTimer); annTimer = null; }
          el("ann-title").textContent = String(msg.title ?? "").trim() || "Annotation";
          el("ann-body").textContent = String(msg.message ?? "").trim() ? msg.message : "No annotation details.";
          el("annotation-backdrop").classList.remove("hidden");
          notifyResize();
          if (Number(msg.durationMs) > 0) annTimer = setTimeout(closeAnn, Math.max(2000, Number(msg.durationMs)));
          break;
        case "message": {
          hideTip();
          if (msgTimer) { clearTimeout(msgTimer); msgTimer = null; }
          const k = String(msg.kind || "info").toLowerCase();
          const isErr = k === "error" || k === "danger";
          const isOk = k === "ok" || k === "success";
          const isWarn = k === "warn" || k === "warning";
          if (el("msg-card")) el("msg-card").className = "modal-card modal-message " + (isErr ? "kind-error" : isOk ? "kind-ok" : isWarn ? "kind-warn" : "");
          if (el("msg-ico")) el("msg-ico").className = "modal-ico " + (isErr ? "danger" : isOk ? "ok" : isWarn ? "warn" : "accent");
          el("msg-title").textContent = String(msg.title ?? "").trim() || "Nano";
          const msgBody = el("msg-body");
          const htmlStr = String(msg.html || "").trim();
          if (msgBody) {
            if (htmlStr) {
              msgBody.className = "rich-html";
              renderSafeHtml(msgBody, htmlStr);
            } else {
              msgBody.className = "note-body";
              msgBody.textContent = String(msg.message ?? "").trim() ? msg.message : "No additional details.";
            }
          }
          if (el("msg-sub")) el("msg-sub").textContent = Number(msg.durationMs) > 0 ? "" : "Nano";
          el("message-backdrop").classList.remove("hidden");
          notifyResize();
          if (Number(msg.durationMs) > 0) msgTimer = setTimeout(closeMsg, Math.max(2000, Number(msg.durationMs)));
          break;
        }
        case "draw_pad":
          hideTip();
          if (msg.theme) applyTheme(msg.theme, false);
          el("draw-backdrop").classList.remove("hidden");
          redrawPad();
          notifyResize();
          break;
        case "inspect_result":
          hideTip();
          el("insp-title").textContent = String(msg.title ?? "").trim() || "Window Elements";
          el("insp-content").textContent = String(msg.content ?? "").trim() ? msg.content : "No window elements detected.";
          el("insp-note").textContent = msg.copied ? "Copied to clipboard." : "";
          el("inspect-backdrop").classList.remove("hidden");
          notifyResize();
          break;
        case "focus_input":
          el("cmd-input").focus();
          el("cmd-input").select();
          break;
        case "chat_state":
          renderChatState(msg);
          break;
        case "chat_busy": {
          const pill = el("chat-status-pill");
          chatBusy = !!msg.busy;
          chatBusyLabel = String(msg.label || "Waiting for API…");
          if (pill) {
            pill.textContent = chatBusyLabel;
            pill.classList.toggle("hidden", !chatBusy);
          }
          if (chatBusy) {
            chatStreamText = "";
            el("chat-stream-msg")?.remove();
            chatBusyStartMs = Date.now();
            mountChatWaitingRow();
          } else {
            chatStreamText = "";
            el("chat-stream-msg")?.remove();
            removeChatWaitingRow();
          }
          break;
        }
        case "chat_delta": {
          const piece = String(msg.text || "");
          if (piece) {
            removeChatWaitingRow();
            chatStreamText += piece;
            mountOrUpdateChatStream(chatStreamText);
          }
          break;
        }
        case "chat_transcribing":
          el("btn-chat-mic")?.classList.toggle("recording", !!msg.active);
          break;
        case "chat_transcript": {
          const ci = el("chat-input");
          const t = String(msg.text || "").trim();
          if (ci && t) {
            ci.value = (ci.value ? ci.value + " " : "") + t;
            ci.focus();
          }
          el("btn-chat-mic")?.classList.remove("recording");
          break;
        }
        case "fallback_web_speech":
          startWebSpeechFallback(msg.target);
          break;
      }
    } catch (_) {}
  };

  renderMcpList();
  renderVdbList();
  updateToolsTabDot();
  updateVoiceLabels();
  post({ type: "ready" });
})();
