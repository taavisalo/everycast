(() => {
  if (document.getElementById('everycast')) return;
  const host = document.createElement('div');
  host.id = 'everycast';
  document.body.append(host);
  const root = host.attachShadow({mode:'open'});
  root.innerHTML = `
    <style>
      :host{font:16px system-ui;color-scheme:dark}
      button,select{font:inherit;color:white;background:#30333c;border:0;border-radius:10px;padding:11px;min-height:44px;cursor:pointer}
      #open{position:fixed;right:14px;bottom:calc(96px + env(safe-area-inset-bottom));z-index:9999;background:#136386;box-shadow:0 2px 8px #0006}
      button:disabled{opacity:.5} dialog{box-sizing:border-box;width:min(92vw,380px);max-height:80vh;max-height:85dvh;border:1px solid #444854;background:#181b22;color:white;border-radius:18px;padding:20px}
      dialog::backdrop{background:#0009} h2{margin:8px 0 18px;font-size:20px}
      label{display:block;color:#c7cbd4;font-size:14px;margin:12px 0}
      select{display:block;margin-top:5px;width:100%;font-size:16px}
      #start{background:#006b91;width:100%;font-weight:600}
      #close{float:right} #remote{display:flex;gap:6px;flex-wrap:wrap;margin-top:12px}
      output{display:block;margin-top:12px;font-size:14px;color:#b1e2fa}
      [hidden]{display:none!important}
    </style>
    <button id="open" hidden aria-label="Google Cast"><svg width="24" height="20" viewBox="0 0 24 20" fill="none" stroke="white" stroke-width="2" aria-hidden="true"><path d="M2 6V2H22V18H14M1 9a10 10 0 0 1 10 10M1 13a6 6 0 0 1 6 6M1 17a2 2 0 0 1 2 2"/></svg></button>
    <dialog aria-label="Google Cast"><button id="close" aria-label="Close">✕</button><h2>Google Cast</h2>
      <strong id="title"></strong>
      <label>Receiver<select id="device"></select></label>
      <section hidden>
        <label>Version<select id="source"></select></label>
        <label>Audio<select id="audio"></select></label>
        <label>Subtitles<select id="subtitle"></select></label>
        <label>Quality<select id="quality"></select></label>
        <button id="start">Cast</button>
      </section>
      <div id="remote">
        <button data-action="PAUSE">Pause</button><button data-action="PLAY">Play</button>
        <button data-action="STOP">Stop</button>
        <button data-action="SEEK" data-offset="-10">−10 s</button>
        <button data-action="SEEK" data-offset="30">+30 s</button>
      </div>
      <output role="status"></output>
    </dialog>`;
  const $ = selector => root.querySelector(selector);
  const dialog = $('dialog');
  if (!dialog.showModal) {
    dialog.hidden = true;
    dialog.style.cssText = 'position:fixed;inset:10% 0 auto;margin:auto;overflow:auto;z-index:10000;background:#181b22;color:white;padding:16px';
    dialog.showModal = () => { dialog.hidden = false; dialog.setAttribute('open',''); };
    dialog.close = () => { dialog.hidden = true; dialog.removeAttribute('open'); };
  }
  const device = $('#device');
  const message = text => $('output').textContent = text;
  let info, item, active, local;
  const guid = value => value?.replaceAll('-','').toLowerCase();
  function current() {
    const media = [...document.querySelectorAll('video,audio')].find(m => m.currentSrc && !m.ended && (!m.paused || m.currentTime));
    const match = media?.currentSrc.match(/\/(?:videos|audio)\/([a-f0-9-]{32,36})\//i);
    const manager = window.PlaybackManager || window.playbackManager;
    const playing = match?.[1] || (media && manager?.currentItem?.()?.Id);
    const detail = new URLSearchParams(location.hash.split('?')[1]).get('id');
    return {id:guid(playing || (media ? undefined : detail)), element:media};
  }
  function refresh() {
    $('#open').hidden = !window.ApiClient?.accessToken?.() || !(active || current().id || current().element);
  }
  addEventListener('hashchange',refresh);
  for (const event of ['playing','ended','loadedmetadata']) document.addEventListener(event,refresh,true);
  setInterval(refresh,3000);
  refresh();

  async function api(action, extra={}) {
    const response = await fetch('/everycast/api',{method:'POST',
      headers:{'Content-Type':'application/json','X-Emby-Token':window.ApiClient.accessToken()},
      body:JSON.stringify({action,id:item,device:device.value,...extra})});
    const result = await response.json();
    if (!response.ok) throw Error(result.error);
    return result;
  }
  function fill(selector, rows, selected) {
    const select = $(selector);
    select.replaceChildren(...rows.map(([value,label]) => new Option(label,value,false,value === selected)));
  }
  function tracks() {
    const source = info.sources.find(s => s.id === $('#source').value);
    const rows = streams => streams.map(t => [t.id,t.label]);
    fill('#audio',[['','Default'],...rows(source.audio)],source.defaultAudio);
    fill('#subtitle',[['','Off'],...rows(source.subtitles)],source.defaultSubtitle);
    $('#subtitle').parentElement.hidden = info.audioOnly || !source.subtitles.length;
    $('#audio').parentElement.hidden = !source.audio.length;
  }
  $('#source').onchange = tracks;
  $('#close').onclick = () => dialog.close();
  async function run(fn) {
    const controls = root.querySelectorAll('select,button:not(#close)');
    controls.forEach(c => c.disabled = true);
    message('Connecting…');
    try { await fn(); } catch (e) { message(e.message); }
    finally { controls.forEach(c => c.disabled = false); }
  }
  // Reuse Jellyfin's Cast SDK when present. Keep the picker inside the click gesture.
  async function browserCast(selection, position) {
    const sender = window.chrome.cast;
    const request = new sender.SessionRequest(sender.media.DEFAULT_MEDIA_RECEIVER_APP_ID);
    const fail = reject => error => reject(Error(error.description || error.code || 'Cast failed'));
    const session = await new Promise((resolve,reject) =>
      sender.requestSession(resolve,fail(reject),request));
    const data = await api('PREPARE',selection);
    const media = Object.assign(new sender.media.MediaInfo(data.contentId,data.contentType), data);
    const load = new sender.media.LoadRequest(media);
    if (!info.live) load.currentTime = position;
    await new Promise((resolve,reject) => session.loadMedia(load,resolve,fail(reject)));
    message('Casting to ' + session.receiver.friendlyName + '. Use Chrome to control playback.');
  }
  async function browserReady() {
    if (location.protocol !== 'https:' || !window.chrome || !navigator.presentation) return false;
    if (window.chrome.cast?.isAvailable) return true;
    return new Promise(resolve => {
      const previous = window.__onGCastApiAvailable;
      const timer = setTimeout(() => resolve(false), 4000);
      window.__onGCastApiAvailable = available => {
        clearTimeout(timer);
        previous?.(available);
        if (!available) return resolve(false);
        const sdk = window.chrome.cast;
        const request = new sdk.SessionRequest(sdk.media.DEFAULT_MEDIA_RECEIVER_APP_ID);
        sdk.initialize(new sdk.ApiConfig(request,()=>{},()=>{}),()=>resolve(true),()=>resolve(false));
      };
      if (!document.querySelector('script[src*="cast_sender.js"]')) {
        const script = document.createElement('script');
        script.src = 'https://www.gstatic.com/cv/js/sender/v1/cast_sender.js';
        script.onerror = () => { script.remove(); resolve(false); };
        document.head.append(script);
      }
    });
  }
  const key = () => item + '/' + device.value;
  function restore() {
    $('#remote').hidden = !device.value;
    const same = active?.key === key();
    $('#start').textContent = same ? 'Apply changes' : 'Cast';
    if (same) {
      $('#source').value = active.source;
      tracks();
      for (const name of ['audio','subtitle','quality']) $('#'+name).value = active[name] ?? '';
    }
  }
  device.onchange = restore;
  $('#open').onclick = () => run(async () => {
    const now = current();
    item = now.id;
    local = now.element;
    $('section').hidden = true;
    $('#remote').hidden = true;
    device.replaceChildren();
    $('#title').textContent = '';
    dialog.showModal();
    if (!item && local && window.ApiClient.deviceId) {
      const session = await api('CURRENT',{deviceId:window.ApiClient.deviceId()});
      item = session.id;
    }
    item ||= active?.item;
    const [browser,names,details] = await Promise.all([
      browserReady(),api('DEVICES').catch(() => []),api('INFO').catch(e => e)]);
    const receivers = names.map(n => [n,n + ' (server network)']);
    if (browser) receivers.unshift(['','Choose on this Wi-Fi…']);
    fill('#device',receivers,active?.device);
    if (!receivers.length) throw Error('No server TVs found. For nearby TVs use Chrome on desktop or Android over HTTPS.');
    if (details instanceof Error) throw details;
    info = details;
    $('#title').textContent = info.title;
    fill('#source',info.sources.map(s => [s.id,s.name]));
    $('#source').parentElement.hidden = info.sources.length < 2;
    fill('#quality',info.audioOnly ? [['auto','320 kbps'],['720p','192 kbps'],['480p','128 kbps']] :
      [['auto','Auto · up to 1080p'],['1080p','1080p · 6.5 Mbps'],['720p','720p · 3.5 Mbps'],
        ['480p','480p · 1.5 Mbps'],['360p','360p · 750 kbps']]);
    tracks();
    restore();
    $('section').hidden = false;
    message('');
  });
  const index = selector => $(selector).value === '' ? null : Number($(selector).value);
  $('#start').onclick = () => run(async () => {
    let position = local?.currentTime || info.resume || 0;
    if (active?.key === key() && !info.live)
      position = (await api('STATUS').catch(() => ({position}))).position;
    const selection = {source:$('#source').value, audio:index('#audio'),
      subtitle:index('#subtitle'), quality:$('#quality').value};
    if (!device.value) {
      await browserCast(selection,position);
      if (local && current().element === local) local.pause();
      return;
    }
    const result = await api('LOAD',{...selection,position:info.live ? 0 : position});
    if (local && current().element === local) local.pause();
    active = {key:key(),item,device:device.value,...selection};
    restore();
    message(result.state + ' · ' + device.value);
  });
  $('#remote').onclick = event => {
    const {action,offset} = event.target.dataset;
    if (!action) return;
    run(async () => {
      const position = offset ? Math.max(0,(await api('STATUS')).position + Number(offset)) : 0;
      const result = await api(action,{position});
      if (action === 'STOP') { active = null; restore(); }
      message(result.state);
    });
  };
})();
