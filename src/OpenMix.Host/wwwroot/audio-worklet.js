// Plays OpenMix's streamed mix (16-bit stereo PCM from /audio/ws) in the browser.
// StreamPlayer is a jitter buffer with a resampler: it waits until `target` seconds are buffered, then plays,
// nudging its playback rate (±1%) to keep the buffer near the target, so the PC's and the device's audio clocks
// can't drift apart. Too much buffered (after a stall) → it skips ahead; empty → it refills before resuming.
// Loaded as an AudioWorklet module (registers 'om-stream'), or as a plain script for the ScriptProcessor fallback.
'use strict';

class StreamPlayer {
  constructor(outRate, opts = {}) {
    this.outRate = outRate;
    this.inRate = opts.inRate || 24000;
    this.target = opts.target || 0.12;          // seconds buffered before/while playing
    this.maxExtra = opts.maxExtra || 0.25;      // beyond target + this, skip ahead
    this.cap = 1 << 17;                         // frames (≈5.5 s at 24 kHz)
    this.l = new Float32Array(this.cap); this.r = new Float32Array(this.cap);
    this.rd = 0; this.wr = 0; this.count = 0; this.frac = 0;
    this.playing = false; this.gain = 1;
    this.underruns = 0; this.skips = 0; this.received = 0;
    this.err = 0;                               // smoothed fill error
  }
  setRate(inRate) { this.inRate = inRate; }
  targetFrames() { return Math.round(this.target * this.inRate); }
  /** Interleaved little-endian int16 stereo. */
  push(buf) {
    const v = new Int16Array(buf), n = v.length >> 1;
    for (let i = 0; i < n; i++) {
      this.l[this.wr] = v[2 * i] / 32768; this.r[this.wr] = v[2 * i + 1] / 32768;
      this.wr = (this.wr + 1) & (this.cap - 1);
    }
    this.count += n; this.received += n;
    if (this.count > this.cap - 4) { const drop = this.count - (this.cap - 4); this.rd = (this.rd + drop) & (this.cap - 1); this.count -= drop; }
  }
  /** Fill one output block (arrays of equal length). */
  fill(outL, outR) {
    const n = outL.length, tf = this.targetFrames();
    if (!this.playing) {
      if (this.count >= tf) this.playing = true;
      else { outL.fill(0); if (outR !== outL) outR.fill(0); return; }
    }
    if (this.count > tf + this.maxExtra * this.inRate) {      // too far behind: jump back to the target
      const drop = this.count - tf;
      this.rd = (this.rd + drop) & (this.cap - 1); this.count -= drop; this.skips++;
    }
    this.err += 0.02 * ((this.count - tf) / tf - this.err);
    const adj = Math.max(-0.01, Math.min(0.01, this.err * 0.02));
    const step = (this.inRate / this.outRate) * (1 + adj);
    const m = this.cap - 1, g = this.gain;
    for (let i = 0; i < n; i++) {
      if (this.count < 2) {                                    // ran dry: silence, then refill to the target
        this.playing = false; this.underruns++;
        for (; i < n; i++) { outL[i] = 0; if (outR !== outL) outR[i] = 0; }
        return;
      }
      const a = this.rd, b = (a + 1) & m, f = this.frac;
      outL[i] = (this.l[a] + (this.l[b] - this.l[a]) * f) * g;
      if (outR !== outL) outR[i] = (this.r[a] + (this.r[b] - this.r[a]) * f) * g;
      this.frac += step;
      while (this.frac >= 1) { this.frac -= 1; this.rd = (this.rd + 1) & m; this.count--; }
    }
  }
  stats() {
    return { bufferedMs: Math.round(1000 * this.count / this.inRate), underruns: this.underruns, skips: this.skips,
             playing: this.playing, rateAdj: +(this.err * 0.02).toFixed(4) };
  }
}

if (typeof AudioWorkletProcessor !== 'undefined' && typeof registerProcessor === 'function') {
  class OMStreamProcessor extends AudioWorkletProcessor {
    constructor() {
      super();
      this.p = new StreamPlayer(sampleRate);
      this.t = 0;
      this.port.onmessage = e => {
        const d = e.data;
        if (d instanceof ArrayBuffer) this.p.push(d);
        else if (d && d.type === 'rate') this.p.setRate(d.rate);
        else if (d && d.type === 'gain') this.p.gain = d.gain;
        else if (d && d.type === 'target') this.p.target = d.target;
      };
    }
    process(inputs, outputs) {
      const o = outputs[0];
      if (o && o.length) this.p.fill(o[0], o[1] || o[0]);
      if ((this.t += o && o[0] ? o[0].length : 128) >= sampleRate / 2) { this.t = 0; this.port.postMessage({ type: 'stats', stats: this.p.stats() }); }
      return true;
    }
  }
  registerProcessor('om-stream', OMStreamProcessor);
}

if (typeof module !== 'undefined' && module.exports) module.exports = { StreamPlayer };
else if (typeof window !== 'undefined') window.OMStreamPlayer = StreamPlayer;
