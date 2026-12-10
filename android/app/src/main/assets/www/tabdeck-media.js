/* TabDeck: the media widget follows the shape of its cover. A video's thumbnail (YouTube in the browser, say) is wide,
   so the cover frame turns 16:9 instead of cropping it to a square; and any cover also shows, very faint, behind the
   whole card. Nothing tells the panel that a player is a video, so the picture's own proportions decide.
   Not part of PhoneBox: own file, loaded by one line in index.html. Plain script for Chromium 83. */
(function () {
  function sync(img) {
    var card = img && img.closest && img.closest('.w-media');
    if (!card) return;
    var on = img.classList.contains('on') && img.naturalWidth > 0 && img.naturalHeight > 0;
    card.classList.toggle('td-art-wide', on && img.naturalWidth / img.naturalHeight > 1.3);
    card.classList.toggle('td-art-bg', on);
    if (on) card.style.setProperty('--td-art', 'url("' + (img.currentSrc || img.src).replace(/["\\]/g, encodeURIComponent) + '")');
    else card.style.removeProperty('--td-art');
  }
  function isArt(t) { return t && t.tagName === 'IMG' && t.classList.contains('art'); }
  // the widget marks a shown cover with the class "on" (and takes it off when there is none): follow that
  new MutationObserver(function (list) {
    for (var i = 0; i < list.length; i++) if (isArt(list[i].target)) sync(list[i].target);
  }).observe(document.documentElement, { subtree: true, attributes: true, attributeFilter: ['class'] });
  document.addEventListener('load', function (e) {
    var img = e.target; // read now: the event's target is gone once it has been dispatched
    if (isArt(img)) setTimeout(function () { sync(img); }, 0);
  }, true);
})();

/* TabDeck: "watch on the tablet". A button on a video's cover (a wide one) moves the video playing in the PC's browser
   into this card: the agent pauses the browser, plays the sound on the PC (mpv) and hands the picture over the cable
   (TabletVideo.cs). The picture here is muted and follows the PC's sound clock. Back to the PC resumes it there. */
(function () {
  var API = '/agent/api/tabdeck/video';
  var card = null, box = null, video = null, timer = 0, state = null, hideTimer = 0, seeking = false;

  function call(path, method, timeout) {
    var h = { 'X-PhoneBox-Panel': '1', 'X-PhoneBox-Timeout': String(timeout || 4000) };
    return fetch(API + path, { method: method || 'GET', headers: h, cache: 'no-store' })
      .then(function (r) { return r.ok ? r.json() : null; }).catch(function () { return null; });
  }
  function fmt(ms) {
    var s = Math.max(0, Math.floor(ms / 1000)), m = Math.floor(s / 60);
    return m + ':' + ('0' + (s % 60)).slice(-2);
  }
  function el(tag, cls, html) { var e = document.createElement(tag); e.className = cls; if (html) e.innerHTML = html; return e; }
  function stop(e) { e.stopPropagation(); }

  // the button, on every media card's cover (CSS shows it while the PC plays a video: class td-v-can)
  function addButton(c) {
    var wrap = c.querySelector('.art-wrap');
    if (!wrap || wrap.querySelector('.td-tv')) return;
    var b = el('button', 'td-tv', '<svg viewBox="0 0 24 24" aria-hidden="true"><rect x="5" y="2" width="14" height="20" rx="2.5" fill="none" stroke="currentColor" stroke-width="2"/><path d="m10 8.5 5 3.5-5 3.5z" fill="currentColor"/></svg>');
    b.type = 'button';
    b.setAttribute('aria-label', 'Assistir no tablet');
    b.addEventListener('click', function (e) {
      e.stopPropagation();
      try { window.Android && Android.haptic && Android.haptic(); } catch (_) {}
      card = c;
      c.classList.add('td-v-opening');
      call('/start', 'POST', 45000).then(function (r) {
        c.classList.remove('td-v-opening');
        if (!r || !r.ok) { toast(c, (r && r.error) || 'Não deu para abrir o vídeo'); return; }
        poll(true);
      });
    });
    wrap.appendChild(b);
  }
  var toasted = '', toastedAt = 0;
  function toast(c, text) {
    if (!c || (text === toasted && Date.now() - toastedAt < 12000)) return; // the same one from the reply and from the state
    toasted = text; toastedAt = Date.now();
    if (getComputedStyle(c).position === 'static') c.style.position = 'relative'; // the notice sits at the card's foot
    var t = el('div', 'td-v-toast');
    t.textContent = text;
    c.appendChild(t);
    setTimeout(function () { t.remove(); }, 5000);
  }
  var can = false, scanQueued = false;
  function scan() {
    scanQueued = false;
    var cards = document.querySelectorAll('.w-media');
    for (var i = 0; i < cards.length; i++) { addButton(cards[i]); cards[i].classList.toggle('td-v-can', can); }
  }
  new MutationObserver(function () { if (!scanQueued) { scanQueued = true; setTimeout(scan, 200); } }).observe(document.documentElement, { subtree: true, childList: true });
  scan();

  // ---- the player in the card
  function showControls() {
    if (!box) return;
    box.classList.add('td-v-ui');
    clearTimeout(hideTimer);
    hideTimer = setTimeout(function () { box && box.classList.remove('td-v-ui', 'td-v-volopen'); }, 4000);
  }
  function open() {
    if (!card || !document.documentElement.contains(card)) card = document.querySelector('.w-media');
    if (!card) return;
    box = el('div', 'td-video');
    box.innerHTML =
      '<video muted playsinline preload="auto"></video>' +
      '<div class="td-v-load">Abrindo no tablet…</div>' +
      '<div class="td-v-top"><span class="td-v-title"></span>' +
        '<button type="button" class="td-v-vol" aria-label="Volume"><svg viewBox="0 0 24 24" aria-hidden="true"><path d="M4 9h4l5-4v14l-5-4H4z" fill="currentColor"/><path class="td-v-wave" d="M16 8.5a5 5 0 0 1 0 7M18.5 6a8.5 8.5 0 0 1 0 12" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"/><path class="td-v-mute" d="m16 9 6 6m0-6-6 6" stroke="currentColor" stroke-width="2" stroke-linecap="round"/></svg></button>' +
        '<button type="button" class="td-v-big" aria-label="Tela cheia"><svg viewBox="0 0 24 24" aria-hidden="true"><path d="M4 9V4h5M15 4h5v5M20 15v5h-5M9 20H4v-5" fill="none" stroke="currentColor" stroke-width="2.2"/></svg></button>' +
        '<button type="button" class="td-v-close" aria-label="Fechar">✕</button></div>' +
      '<div class="td-v-volbox"><input type="range" min="0" max="100" step="1" aria-label="Volume"><span class="td-v-volnum"></span></div>' +
      '<div class="td-v-bottom"><button type="button" class="td-v-play" aria-label="Tocar ou pausar"></button>' +
        '<span class="td-v-pos">0:00</span><div class="td-v-bar"><div class="td-v-fill"></div></div><span class="td-v-dur">0:00</span>' +
        '<button type="button" class="td-v-pc">Voltar ao PC</button></div>';
    video = box.querySelector('video');
    video.muted = true;
    box.addEventListener('click', function () {
      if (box.classList.contains('td-v-ui')) box.classList.remove('td-v-ui'); else showControls();
    });
    box.addEventListener('pointerdown', stop); // not a swipe between pages or between players
    box.querySelector('.td-v-play').addEventListener('click', function (e) {
      stop(e); showControls();
      var want = !(state && state.paused);
      if (state) state.paused = want;
      paint();
      call('/pause?paused=' + (want ? 1 : 0), 'POST').then(take);
    });
    box.querySelector('.td-v-bar').addEventListener('click', function (e) {
      stop(e); showControls();
      if (!state || !state.dur) return;
      var r = this.getBoundingClientRect();
      var ms = Math.round(Math.min(1, Math.max(0, (e.clientX - r.left) / r.width)) * state.dur);
      seeking = true;
      video.currentTime = ms / 1000;
      call('/seek?ms=' + ms, 'POST').then(function (s) { seeking = false; take(s); });
    });
    // the sound's volume (mpv on the PC): the speaker opens a slider under the top bar; a tap on the number mutes
    var volBox = box.querySelector('.td-v-volbox'), volIn = volBox.querySelector('input'), volNum = volBox.querySelector('.td-v-volnum');
    var volSend = 0, volHeld = false, beforeMute = 60;
    volBox.addEventListener('click', stop);
    box.querySelector('.td-v-vol').addEventListener('click', function (e) {
      stop(e); box.classList.toggle('td-v-volopen'); showControls();
    });
    // the panel's sliders paint their filled part from --p (style.css)
    function paintVolume(v) { volIn.style.setProperty('--p', v + '%'); volNum.textContent = v; }
    function sendVolume(v) {
      paintVolume(v);
      box.classList.toggle('td-v-muted', v === 0);
      if (state) state.volume = v;
      clearTimeout(volSend);
      volSend = setTimeout(function () { call('/volume?v=' + v, 'POST'); }, 120);
    }
    volIn.addEventListener('input', function () { volHeld = true; showControls(); sendVolume(+volIn.value); });
    volIn.addEventListener('change', function () { volHeld = false; });
    volNum.addEventListener('click', function () {
      var v = +volIn.value;
      if (v > 0) beforeMute = v;
      volIn.value = v > 0 ? 0 : beforeMute;
      showControls(); sendVolume(+volIn.value);
    });
    box._volume = function (v) {
      if (volHeld || typeof v !== 'number') return;
      volIn.value = v; paintVolume(v);
      box.classList.toggle('td-v-muted', v === 0);
    };
    box.querySelector('.td-v-pc').addEventListener('click', function (e) { stop(e); end(true); });
    box.querySelector('.td-v-close').addEventListener('click', function (e) { stop(e); end(false); });
    box.querySelector('.td-v-big').addEventListener('click', function (e) {
      stop(e);
      // the card is a size container, which holds position: fixed inside it: the whole screen needs the body
      var full = box.classList.toggle('td-v-full');
      (full ? document.body : card).appendChild(box);
      showControls();
    });
    card.appendChild(box);
    card.classList.add('td-v-on');
    showControls();
  }
  function close() {
    if (video) { video.pause(); video.removeAttribute('src'); try { video.load(); } catch (_) {} }
    if (box) box.remove(); // in the card, or on the body while full screen
    if (card) card.classList.remove('td-v-on');
    box = video = null; state = null;
  }
  function end(resume) {
    close();
    call('/stop?resume=' + (resume ? 1 : 0), 'POST', 6000);
  }
  function paint() {
    if (!box || !state) return;
    box.classList.toggle('td-v-paused', !!state.paused);
    box.classList.toggle('td-v-loading', !!state.loading);
    box.querySelector('.td-v-title').textContent = state.title || '';
    box._volume(state.volume);
    box.querySelector('.td-v-pos').textContent = fmt(state.pos);
    box.querySelector('.td-v-dur').textContent = fmt(state.dur);
    box.querySelector('.td-v-fill').style.width = (state.dur ? Math.min(100, state.pos / state.dur * 100) : 0) + '%';
  }
  // keep the picture on the PC's sound: a jump when far off, a slightly faster or slower picture when close
  function sync(asked) {
    if (!video || !state || state.loading) { if (video) video.pause(); return; }
    if (video.getAttribute('src') !== state.src) { video.src = state.src; video.currentTime = state.pos / 1000; }
    var lag = (performance.now() - asked) / 2;
    var target = (state.pos + (state.paused ? 0 : lag)) / 1000;
    if (state.paused) { if (!video.paused) video.pause(); if (Math.abs(video.currentTime - target) > 0.3) video.currentTime = target; return; }
    if (video.paused) { var p = video.play(); if (p && p.catch) p.catch(function () {}); }
    if (seeking || video.readyState < 2) return;
    var off = video.currentTime - target;
    if (Math.abs(off) > 1) { video.currentTime = target + 0.15; video.playbackRate = 1; }
    else if (Math.abs(off) > 0.12) video.playbackRate = off > 0 ? 0.93 : 1.07;
    else video.playbackRate = 1;
  }
  function visibleCard() {
    if (document.hidden) return false;
    var cards = document.querySelectorAll('.w-media');
    for (var i = 0; i < cards.length; i++) if (cards[i].offsetParent) return true;
    return false;
  }
  function take(s) {
    if (!s || typeof s.active !== 'boolean') return;
    state = s;
  }
  function poll(soon) {
    clearTimeout(timer);
    var asked = performance.now();
    call('').then(function (s) {
      if (s && s.active) {
        if (box && !document.documentElement.contains(box)) { box = video = null; } // the card was built again (new config)
        if (!box) open();
        take(s);
        paint();
        sync(asked);
        timer = setTimeout(poll, 1000);
      } else {
        if (s && s.error) toast(card && document.documentElement.contains(card) ? card : document.querySelector('.w-media'), s.error);
        if (box && s) close(); // ended, or stopped from elsewhere
        // the button shows while the PC plays a video with an address; asked every 3 s while a media card is on screen
        can = !!(s && s.can);
        scan();
        timer = setTimeout(poll, s && s.starting || soon ? 1000 : visibleCard() ? 3000 : 10000);
      }
    });
  }
  // after a reload of the panel, a video still going comes back
  setTimeout(poll, 3000);
  document.addEventListener('visibilitychange', function () { if (!document.hidden) poll(); });
})();
