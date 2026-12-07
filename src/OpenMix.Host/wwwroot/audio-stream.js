// Plays OpenMix's mix from /audio/ws on this device (see AudioStream.cs and audio-worklet.js).
// start() must be called from a tap: browsers (iOS especially) only start audio from a user gesture.
'use strict';
(function (root) {
  function create(opts) {
    const st = { state: 'off', bufferedMs: 0, underruns: 0, error: null };
    let ctx = null, gainNode = null, sink = null, ws = null, timer = null, rate = 24000, wanted = false, volume = 1;
    const log = t => { try { opts.log && opts.log(t); } catch (e) { /* ui */ } };
    const update = p => { Object.assign(st, p); try { opts.onState && opts.onState({ ...st }); } catch (e) { /* ui */ } };

    /** Call from a tap. Creates and resumes the audio context synchronously, then sets up the rest. */
    function start() {
      if (wanted) { if (ctx && ctx.state !== 'running') ctx.resume(); return Promise.resolve(); }
      wanted = true;
      const AC = root.AudioContext || root.webkitAudioContext;
      if (!AC) { update({ state: 'off', error: 'This browser has no Web Audio.' }); return Promise.resolve(); }
      try { if (root.navigator && navigator.audioSession) navigator.audioSession.type = 'playback'; } catch (e) { /* iOS 17+ only */ }
      ctx = new AC({ latencyHint: 'interactive' });
      ctx.resume();
      // iOS unlock: play one silent sample inside the gesture
      try { const b = ctx.createBuffer(1, 1, 22050), s = ctx.createBufferSource(); s.buffer = b; s.connect(ctx.destination); s.start(0); } catch (e) { /* ok */ }
      gainNode = ctx.createGain(); gainNode.gain.value = volume; gainNode.connect(ctx.destination);
      update({ state: 'starting', error: null });
      return setupSink().then(connect).catch(e => { update({ state: 'off', error: 'Sound: ' + (e && e.message || e) }); });
    }

    async function setupSink() {
      if (ctx.audioWorklet && root.AudioWorkletNode) {
        try {
          await ctx.audioWorklet.addModule(opts.workletUrl || 'audio-worklet.js');
          const node = new AudioWorkletNode(ctx, 'om-stream', { numberOfInputs: 0, outputChannelCount: [2] });
          node.port.onmessage = e => { if (e.data && e.data.type === 'stats') update(e.data.stats); };
          node.connect(gainNode);
          sink = { push: buf => node.port.postMessage(buf, [buf]), rate: r => node.port.postMessage({ type: 'rate', rate: r }) };
          log(`sound: AudioWorklet at ${ctx.sampleRate} Hz`);
          return;
        } catch (e) { log('sound: AudioWorklet unavailable (' + (e && e.message || e) + '), using fallback'); }
      }
      // fallback: ScriptProcessor on the main thread (needs audio-worklet.js loaded as a script)
      const P = root.OMStreamPlayer;
      if (!P) throw new Error('audio-worklet.js not loaded');
      const p = new P(ctx.sampleRate, { target: 0.18 });
      const sp = ctx.createScriptProcessor(2048, 0, 2);
      sp.onaudioprocess = ev => { const o = ev.outputBuffer; p.fill(o.getChannelData(0), o.getChannelData(1)); };
      sp.connect(gainNode);
      setInterval(() => update(p.stats()), 500);
      sink = { push: buf => p.push(buf), rate: r => p.setRate(r) };
      log(`sound: ScriptProcessor at ${ctx.sampleRate} Hz`);
    }

    function connect() {
      clearTimeout(timer);
      if (!wanted) return;
      const sock = new WebSocket(opts.url);
      sock.binaryType = 'arraybuffer';
      ws = sock;
      update({ state: 'connecting' });
      sock.onmessage = ev => {
        if (typeof ev.data === 'string') {
          try { const h = JSON.parse(ev.data); if (h.rate) { rate = h.rate; sink.rate(rate); } } catch (e) { /* ignore */ }
          update({ state: 'playing' }); log(`sound: streaming ${rate} Hz from OpenMix`);
        } else if (sink) sink.push(ev.data);
      };
      sock.onclose = () => {
        if (ws !== sock) return;
        ws = null;
        if (wanted) { update({ state: 'retrying' }); timer = setTimeout(connect, 2000); } else update({ state: 'off' });
      };
      sock.onerror = () => { /* onclose follows */ };
    }

    function setVolume(v) { volume = v; if (gainNode) gainNode.gain.value = v; }

    // iOS suspends the audio context when the page is hidden or another app takes audio; resume on return
    if (root.document) root.document.addEventListener('visibilitychange', () => {
      if (!root.document.hidden && ctx && ctx.state !== 'running') ctx.resume();
    });

    return { start, setVolume, state: () => ({ ...st, context: ctx ? ctx.state : 'none' }) };
  }
  const api = { create };
  if (typeof module !== 'undefined' && module.exports) module.exports = api; else root.OMAudio = api;
})(typeof window !== 'undefined' ? window : globalThis);
