// OpenMix board bridge: this phone connects to the DropMix board with Web Bluetooth and relays its GATT traffic
// to OpenMix on the PC over a WebSocket. OpenMix keeps all the board logic (polling, card tracking, lights);
// this page only moves bytes. Message format: see WebSocketBoardLink.cs.
'use strict';
(function (root) {
  const U = n => n + 'cfd4-2730-4bb8-b160-502596e4c2fe';
  const SVC = U('0001');
  const CH = { reqOp: U('0002'), dataTx: U('0003'), opSts: U('0004'), btnSts: U('0005'),
               imdLed: U('0006'), ledBrtSeq: U('0007'), ledTime: U('0008') };
  const BATT = '00002a19-0000-1000-8000-00805f9b34fb';   // OpenMix names it by full UUID; looked up by name below
  const REQUIRED = [CH.reqOp, CH.dataTx, CH.opSts];
  const NOTIFY = [CH.dataTx, CH.opSts, CH.btnSts];
  const COALESCE = new Set([CH.imdLed, CH.ledBrtSeq]);   // light frames: only the newest queued one matters

  const short = u => String(u).slice(0, 8);
  const hex = v => { const b = new Uint8Array(v.buffer, v.byteOffset, v.byteLength); let s = ''; for (const x of b) s += x.toString(16).padStart(2, '0'); return s.toUpperCase(); };
  const unhex = s => { const out = new Uint8Array((s || '').length / 2); for (let i = 0; i < out.length; i++) out[i] = parseInt(s.substr(i * 2, 2), 16); return out; };
  const sleep = ms => new Promise(r => setTimeout(r, ms));
  // Bluefy sometimes rejects with a bare number or an object without a message
  const describe = e => e == null ? 'unknown error'
    : typeof e !== 'object' ? `Bluetooth error ${e}`
    : [e.name, e.message].filter(Boolean).join(': ') || JSON.stringify(e);
  // errors that can only mean a pairing problem: iOS's own words, or its bare codes 14 (the board dropped its side of
  // the pairing) and 15 (encryption failed). Bluefy often gives just "2", which ensurePaired recognises by when it happens.
  const isPairingError = e => e === 14 || e === 15 || /encrypt|authenticat|removed pairing/i.test(describe(e));

  /** deps: { bluetooth, WebSocket, wsUrl, onState(state), log(text) } */
  function create(deps) {
    const st = { board: 'off', pc: 'off', name: null, fw: null, writes: 0, notes: 0, error: null, notPaired: false };
    const chars = new Map();
    const queue = [];
    let device = null, ws = null, busy = false, wantBoard = false, wsTimer = null, reconnecting = false;
    let attempt = 0;                         // goes up with every connect and disconnect, so an older attempt that is still waiting can't undo a newer one

    const log = t => { try { deps.log && deps.log(t); } catch (e) { /* ui */ } };
    const update = patch => { Object.assign(st, patch); try { deps.onState && deps.onState({ ...st }); } catch (e) { /* ui */ } };
    const send = m => { if (ws && ws.readyState === 1) ws.send(JSON.stringify(m)); };

    // ---- board (Web Bluetooth) ----
    async function connectBoard() {          // must run from a tap: requestDevice needs a user gesture
      // Look Bluetooth up at tap time, as Dropboard does: Bluefy installs navigator.bluetooth after the page loads.
      const bt = typeof deps.bluetooth === 'function' ? deps.bluetooth() : deps.bluetooth;
      if (!bt) throw new Error('This browser has no Web Bluetooth. Open the page in Bluefy.');
      let request;
      try {
        // Same request Dropboard makes, called straight from the tap before anything else runs.
        request = bt.requestDevice({
          filters: [{ namePrefix: 'DropMix' }],
          optionalServices: [SVC, 'battery_service', 'device_information'],
        });
        update({ board: 'choosing', error: null, notPaired: false });
        device = await request;
      } catch (e) {
        const msg = e && e.name === 'NotFoundError' ? 'No board chosen.' : describe(e);
        update({ board: 'off', error: msg }); throw e;
      }
      device.removeEventListener && device.removeEventListener('gattserverdisconnected', onBoardLost);
      device.addEventListener('gattserverdisconnected', onBoardLost);
      const mine = ++attempt;
      wantBoard = true;
      try { await openBoard(); }
      catch (e) {
        if (mine !== attempt) throw e;
        wantBoard = false;
        try { device.gatt.connected && device.gatt.disconnect(); } catch (x) { /* gone */ }
        update({ board: 'off', error: e && e.notPaired ? e.message : describe(e), notPaired: st.notPaired || isPairingError(e) });
        throw e;
      }
    }

    async function openBoard() {
      update({ board: 'connecting', name: device.name || 'DropMix' });
      const server = await device.gatt.connect();
      const svc = await server.getPrimaryService(SVC);
      chars.clear();
      for (const u of Object.values(CH)) {
        try { chars.set(u, await svc.getCharacteristic(u)); } catch (e) { log(`board has no ${short(u)}`); }
      }
      for (const u of REQUIRED) if (!chars.has(u)) throw new Error(`board is missing ${short(u)}`);
      try { const b = await server.getPrimaryService('battery_service'); chars.set(BATT, await b.getCharacteristic('battery_level')); }
      catch (e) { log('no battery service'); }
      await ensurePaired();
      update({ board: 'connecting' });
      let fw = null;
      try { const d = await server.getPrimaryService('device_information'); const c = await d.getCharacteristic('firmware_revision_string'); fw = new TextDecoder().decode(await c.readValue()).replace(/\0+$/, ''); }
      catch (e) { /* optional */ }
      for (const u of NOTIFY) {
        const c = chars.get(u);
        if (!c) continue;
        if (!c.__omHooked) {
          c.__omHooked = true;
          c.addEventListener('characteristicvaluechanged', ev => { st.notes++; send({ t: 'n', c: u, d: hex(ev.target.value) }); });
        }
        await c.startNotifications();
      }
      update({ board: 'connected', fw, notPaired: false });
      log(`board connected: ${device.name}${fw ? ' (fw ' + fw + ')' : ''}`);
      connectPc();
    }

    // The board refuses every read and write until the link is encrypted (ATT error 15), and Bluefy reports a
    // subscribe as done even then, so a connected board isn't necessarily usable. One harmless protected write
    // first: it makes iOS show its pairing request. Then keep the link up and stay quiet while the user answers;
    // more traffic, or dropping the link, can cancel the request. Subscribing waits until this has worked.
    async function ensurePaired() {
      const probe = async () => {
        const c = chars.get(CH.ledTime);
        if (c) return writeTo(c, new Uint8Array([0x14]));
        const b = chars.get(BATT);
        if (b) return b.readValue();
      };
      const mine = attempt, until = Date.now() + (deps.pairTimeout || 60000);
      for (let n = 1; ; n++) {
        try { await probe(); if (n > 1) log('board paired'); return; }
        catch (e) {
          if (mine !== attempt) throw e;
          log(`pairing check ${n}: ${describe(e)}`);
          // notPaired opens the page's reset steps. Not when a board that was working just went out of range again.
          update({ board: 'pairing', notPaired: st.notPaired || !reconnecting || device.gatt.connected });
          if (Date.now() >= until) break;
        }
        await sleep(deps.pairRetry || 5000);
        if (mine !== attempt || !wantBoard || !device.gatt.connected || !chars.size) throw new Error('The board disconnected while pairing. Tap Connect board to try again.');
      }
      const err = new Error('Connected, but not paired. The board only remembers one device and refuses all others until you clear it. To clear it: with the light chasing, hold the DropMix button until one slot turns blue, let go, then press it about four times until every slot flashes green. Then connect again and tap Pair.');
      err.notPaired = true;
      throw err;
    }

    async function onBoardLost() {
      chars.clear();
      queue.splice(0).forEach(j => send({ t: 'err', id: j.id, e: 'board disconnected' }));
      send({ t: 'bye', e: 'board disconnected' });
      closePc();
      if (reconnecting) return;                // a failed attempt inside the reconnect loop
      if (!wantBoard) { update({ board: 'off' }); return; }
      reconnecting = true;
      const mine = attempt, current = () => wantBoard && mine === attempt;
      update({ board: 'lost' });
      log('board connection lost; reconnecting…');
      for (let i = 0; i < 20 && current(); i++) {
        await sleep(i === 0 ? 500 : 2500);
        if (!current()) break;
        try { await openBoard(); reconnecting = false; return; }
        catch (e) {
          if (!current()) break;
          log(`reconnect ${i + 1}: ${describe(e)}`);
          if (e && (e.notPaired || isPairingError(e))) {
            wantBoard = reconnecting = false;
            try { device.gatt.connected && device.gatt.disconnect(); } catch (x) { /* gone */ }
            update({ board: 'off', error: e.notPaired ? e.message : describe(e), notPaired: true });
            return;
          }
        }
      }
      reconnecting = false;
      if (!current()) return;                  // stopped, or connectBoard already reported why
      update({ board: 'off', error: 'Lost the board. Tap Connect board to try again.' });
    }

    function disconnect() {
      attempt++;
      wantBoard = false;
      closePc();
      try { device && device.gatt.connected && device.gatt.disconnect(); } catch (e) { /* gone */ }
      update({ board: 'off', pc: 'off' });
    }

    // ---- PC (WebSocket) ----
    function connectPc() {
      clearTimeout(wsTimer);
      if (st.board !== 'connected') return;
      if (ws && ws.readyState <= 1) return;
      update({ pc: 'connecting' });
      const sock = new deps.WebSocket(deps.wsUrl);
      ws = sock;
      sock.onopen = () => {
        update({ pc: 'connected' });
        log('OpenMix connected');
        sock.send(JSON.stringify({ t: 'hello', name: device.name || 'DropMix', fw: st.fw }));
      };
      sock.onmessage = ev => {
        let m; try { m = JSON.parse(ev.data); } catch (e) { return; }
        if ((m.t === 'w' || m.t === 'r') && typeof m.id === 'number') enqueue(m);
      };
      sock.onclose = () => {
        if (ws !== sock) return;
        ws = null;
        queue.splice(0);                       // OpenMix fails its own pending requests when the socket closes
        update({ pc: st.board === 'connected' ? 'retrying' : 'off' });
        if (st.board === 'connected') wsTimer = setTimeout(connectPc, 2000);
      };
      sock.onerror = () => { /* onclose follows */ };
    }

    function closePc() {
      clearTimeout(wsTimer);
      const s = ws; ws = null;
      if (s) try { s.close(1000, 'bridge stopped'); } catch (e) { /* closed */ }
      update({ pc: 'off' });
    }

    // ---- relaying requests: one GATT operation at a time ----
    function enqueue(job) {
      if (job.t === 'w' && COALESCE.has(job.c))
        for (const q of queue) if (q.t === 'w' && q.c === job.c && !q.dropped) { q.dropped = true; send({ t: 'ok', id: q.id }); }
      queue.push(job);
      pump();
    }

    async function pump() {
      if (busy) return;
      busy = true;
      try {
        while (queue.length) {
          const j = queue.shift();
          if (j.dropped) continue;
          try {
            const d = await run(j);
            send(d == null ? { t: 'ok', id: j.id } : { t: 'ok', id: j.id, d });
          } catch (e) {
            send({ t: 'err', id: j.id, e: describe(e) });
          }
        }
      } finally { busy = false; }
    }

    async function run(j) {
      const c = chars.get(j.c);
      if (!c) throw new Error(`no characteristic ${short(j.c)}`);
      if (j.t === 'r') return hex(await c.readValue());
      const buf = unhex(j.d);
      st.writes++;
      await writeTo(c, buf);
      return null;
    }

    function writeTo(c, buf) { return c.writeValueWithResponse ? c.writeValueWithResponse(buf) : c.writeValue(buf); }   // as Dropboard does

    return { connectBoard, disconnect, state: () => ({ ...st }) };
  }

  const api = { create, hex, unhex, CH, SVC };
  if (typeof module !== 'undefined' && module.exports) module.exports = api; else root.OMBridge = api;
})(typeof window !== 'undefined' ? window : globalThis);
