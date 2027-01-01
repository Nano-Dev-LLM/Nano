(function () {
  let cachedVoices = [];
  let pendingRetry = null;

  function isEnglishLang(tag) {
    return /^en([-_]|$)/i.test(String(tag || "").trim());
  }

  function isEnglishVoice(v) {
    if (!v) return false;
    const lang = String(v.lang || "").trim();
    if (isEnglishLang(lang)) return true;
    const name = String(v.name || "").toLowerCase();
    // Explicitly reject CJK/Mandarin voices even if OS reports an ambiguous tag.
    if (/\b(chinese|mandarin|cantonese|huihui|yaoyao|kangkang|xiaoxiao|yunxi|yunjian|hanhan|zhiwei|ting-ting|meijia|sin-ji|普通话|中文|國語)\b/i.test(name)) {
      return false;
    }
    return false;
  }

  function getFreshVoices() {
    if (typeof window === "undefined" || !("speechSynthesis" in window)) return cachedVoices;
    try {
      const live = window.speechSynthesis.getVoices();
      if (Array.isArray(live) && live.length > 0) cachedVoices = live;
    } catch (_) {}
    return cachedVoices || [];
  }

  function refreshVoices() {
    getFreshVoices();
    if (pendingRetry) {
      const req = pendingRetry;
      pendingRetry = null;
      speakNow(req, /*allowRetry*/ false);
    }
  }

  if (typeof window !== "undefined" && "speechSynthesis" in window) {
    getFreshVoices();
    window.speechSynthesis.onvoiceschanged = refreshVoices;
  }

  function pickVoice(req, injectedVoices) {
    const voices = Array.isArray(injectedVoices) ? injectedVoices : getFreshVoices();
    if (!voices || voices.length === 0) return null;

    const requestedLang = String((req && req.lang) || "en-US").trim() || "en-US";
    const wantEnglish = isEnglishLang(requestedLang);
    // CRITICAL: When English is requested (default), NEVER consider or fall back to non-English/Mandarin voices!
    const pool = wantEnglish ? voices.filter(isEnglishVoice) : voices;
    if (pool.length === 0) return null;

    const langLower = requestedLang.toLowerCase().replace("_", "-");
    const gender = String((req && req.gender) || "female").toLowerCase() === "male" ? "male" : "female";
    const femaleRx = /\b(aria|jenny|ava|sonia|libby|maisie|natasha|catherine|hayley|neerja|heera|clara|linda|emily|zira|hazel|susan|samantha|karen|moira|tessa|serena|victoria|kathy|allison|eva|emma|nancy|sara|michelle|google us english|female)\b/i;
    const maleRx = /\b(guy|andrew|christopher|brian|eric|roger|steffan|ryan|thomas|william|james|prabhat|ravi|liam|richard|connor|david|mark|george|daniel|oliver|rishi|alex|fred|aaron|nathan|tom|gordon|male)\b/i;

    function detectGender(v) {
      const n = String((v && v.name) || "").toLowerCase();
      if (/\bfemale\b/.test(n)) return "female";
      if (/\bmale\b/.test(n)) return "male";
      if (femaleRx.test(n)) return "female";
      if (maleRx.test(n)) return "male";
      return "unknown";
    }

    function matchesGender(v) {
      return detectGender(v) === gender;
    }

    function notOppositeGender(v) {
      const g = detectGender(v);
      return g === gender || g === "unknown";
    }

    const preferred = Array.isArray(req && req.preferredVoices) ? req.preferredVoices : [];
    for (const pref of preferred) {
      const pLower = String(pref || "").toLowerCase();
      if (!pLower) continue;
      const hit = pool.find((v) => String(v.name || "").toLowerCase().includes(pLower) && notOppositeGender(v));
      if (hit) return hit;
    }

    const sameLang = pool.filter((v) => String(v.lang || "").toLowerCase().replace("_", "-") === langLower);
    const sameLangNatural = sameLang.find((v) => String(v.name || "").toLowerCase().includes("natural") && matchesGender(v));
    if (sameLangNatural) return sameLangNatural;

    const sameLangGender = sameLang.find(matchesGender);
    if (sameLangGender) return sameLangGender;

    const enUs = pool.filter((v) => String(v.lang || "").toLowerCase().replace("_", "-") === "en-us");
    const enUsNatural = enUs.find((v) => String(v.name || "").toLowerCase().includes("natural") && matchesGender(v));
    if (enUsNatural) return enUsNatural;

    const enUsGender = enUs.find(matchesGender);
    if (enUsGender) return enUsGender;

    const anyEnGender = pool.find(matchesGender);
    if (anyEnGender) return anyEnGender;

    if (sameLang.length > 0) return sameLang[0];
    if (enUs.length > 0) return enUs[0];
    return pool[0] || null;
  }

  let lastSpokenKey = "";
  let lastSpokenAt = 0;
  let speakSeq = 0;
  let keepAliveTimer = null;
  let activeKey = "";
  let queuedReq = null;

  function clearKeepAlive() {
    if (keepAliveTimer) {
      clearInterval(keepAliveTimer);
      keepAliveTimer = null;
    }
  }

  function chunkSpeechText(text, maxLen) {
    const clean = String(text || "").replace(/\s+/g, " ").trim();
    if (clean.length <= maxLen) return clean ? [clean] : [];
    const sentences = clean.match(/[^.!?]+[.!?]+(?:\s+|$)|[^.!?]+$/g) || [clean];
    const chunks = [];
    let cur = "";
    for (const s of sentences) {
      const part = s.trim();
      if (!part) continue;
      if (part.length > maxLen) {
        if (cur) { chunks.push(cur); cur = ""; }
        const clauses = part.split(/(?<=[,;:])\s+/);
        for (const cl of clauses) {
          if (cl.length > maxLen) {
            const words = cl.split(" ");
            for (const w of words) {
              if ((cur + " " + w).trim().length > maxLen) {
                if (cur) chunks.push(cur);
                cur = w;
              } else cur = (cur + " " + w).trim();
            }
          } else if ((cur + " " + cl).trim().length > maxLen) {
            if (cur) chunks.push(cur);
            cur = cl;
          } else cur = (cur + " " + cl).trim();
        }
      } else if ((cur + " " + part).trim().length > maxLen) {
        if (cur) chunks.push(cur);
        cur = part;
      } else {
        cur = (cur + " " + part).trim();
      }
    }
    if (cur) chunks.push(cur);
    return chunks;
  }

  function notifyTtsState(speaking) {
    try {
      if (typeof window !== "undefined" && typeof window.nanoskyPost === "function")
        window.nanoskyPost({ type: "tts_state", speaking: !!speaking });
    } catch (_) {}
  }

  function speakNow(msg, allowRetry) {
    if (typeof window === "undefined" || !("speechSynthesis" in window)) return;
    try {
      const text = String((msg && msg.text) || "").trim();
      if (!text) return;
      const normKey = text.toLowerCase().replace(/[^\p{L}\p{N}]+/gu, " ").trim();
      const now = Date.now();
      if (msg && msg.dedupe !== false && normKey &&
          ((normKey === lastSpokenKey && now - lastSpokenAt < 6000) || normKey === activeKey)) {
        return;
      }

      const reqLang = isEnglishLang(msg.lang) ? String(msg.lang).trim() : "en-US";
      const voices = getFreshVoices();
      const voice = pickVoice(Object.assign({}, msg, { lang: reqLang }), voices);

      // If voices haven't finished loading yet, retry once when onvoiceschanged fires or after 250ms.
      if (!voice && allowRetry && voices.length === 0) {
        pendingRetry = msg;
        setTimeout(() => {
          if (pendingRetry === msg) {
            pendingRetry = null;
            speakNow(msg, false);
          }
        }, 250);
        return;
      }

      const isUrgent = !!(msg && msg.urgent === true);
      const isBusy = window.speechSynthesis.speaking || window.speechSynthesis.pending;
      // Do not chop off an in-flight action response with a different non-urgent reply; queue at most 1 distinct follow-up.
      if (isBusy && !isUrgent && activeKey && normKey !== activeKey) {
        queuedReq = Object.assign({}, msg, { dedupe: false });
        return;
      }

      lastSpokenKey = normKey;
      lastSpokenAt = now;
      activeKey = normKey;
      queuedReq = null;
      const mySeq = ++speakSeq;
      clearKeepAlive();
      if (isBusy) window.speechSynthesis.cancel();

      const chunks = chunkSpeechText(text, 170);
      const rate = Math.max(0.5, Math.min(2.0, Number(msg.rate) || 1.0));
      const volume = Math.max(0.0, Math.min(1.0, Number(msg.volume) ?? 1.0));
      const pitch = Math.max(0.5, Math.min(1.8, Number(msg.pitch) || 1.0));

      const finishSequence = () => {
        if (mySeq !== speakSeq) return;
        clearKeepAlive();
        activeKey = "";
        if (queuedReq) {
          const next = queuedReq;
          queuedReq = null;
          setTimeout(() => speakNow(next, false), 40);
          return;
        }
        notifyTtsState(false);
      };

      const speakChunk = (idx) => {
        if (mySeq !== speakSeq) return;
        if (idx >= chunks.length) {
          finishSequence();
          return;
        }
        const utter = new SpeechSynthesisUtterance(chunks[idx]);
        if (voice) {
          utter.voice = voice;
          utter.lang = isEnglishLang(voice.lang) ? voice.lang : reqLang;
        } else {
          // Leave utter.voice unset (never pick Mandarin/zh-CN) and force explicit English lang tag.
          utter.lang = reqLang;
        }
        utter.rate = rate;
        utter.volume = volume;
        utter.pitch = pitch;
        utter.onstart = () => {
          if (mySeq === speakSeq && idx === 0) notifyTtsState(true);
        };
        utter.onend = () => {
          if (mySeq !== speakSeq) return;
          if (idx + 1 < chunks.length) speakChunk(idx + 1);
          else finishSequence();
        };
        utter.onerror = () => {
          if (mySeq !== speakSeq) return;
          if (idx + 1 < chunks.length) speakChunk(idx + 1);
          else finishSequence();
        };
        window.speechSynthesis.speak(utter);
      };

      const startSequence = () => {
        if (mySeq !== speakSeq) return;
        // Chromium/WebView2 cuts off utterances around 15s unless gently nudged.
        keepAliveTimer = setInterval(() => {
          if (mySeq !== speakSeq) { clearKeepAlive(); return; }
          try {
            if (window.speechSynthesis.speaking && !window.speechSynthesis.paused) {
              window.speechSynthesis.pause();
              window.speechSynthesis.resume();
            }
          } catch (_) {}
        }, 10000);
        speakChunk(0);
      };

      if (isBusy) setTimeout(startSequence, 30);
      else startSequence();
    } catch (_) {}
  }

  if (typeof window !== "undefined") {
    window.nanoskyPickVoice = pickVoice;
    window.nanoskyChunkSpeech = chunkSpeechText;
    window.nanoskyVoiceHandle = function (msg) {
      if (!msg) return false;
      if (msg.type === "stop_speech") {
        pendingRetry = null;
        queuedReq = null;
        activeKey = "";
        speakSeq++;
        lastSpokenKey = "";
        clearKeepAlive();
        notifyTtsState(false);
        if ("speechSynthesis" in window) window.speechSynthesis.cancel();
        return true;
      }
      if (msg.type !== "speak") return false;
      if (!("speechSynthesis" in window)) return true;
      speakNow(msg, /*allowRetry*/ true);
      return true;
    };
  }
})();
