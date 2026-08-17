(() => {
  "use strict";

  const MAGIC = 0x3154414c;
  const SOURCE_RATE = 48000;
  const CHANNELS = 2;
  const HEADER_BYTES = 24;
  const RING_SECONDS = 2;

  const ui = {
    start: document.querySelector("#start"),
    tone: document.querySelector("#tone"),
    buffer: document.querySelector("#buffer"),
    bufferValue: document.querySelector("#bufferValue"),
    status: document.querySelector("#status"),
    latency: document.querySelector("#latency"),
    queued: document.querySelector("#queued"),
    underruns: document.querySelector("#underruns"),
    missing: document.querySelector("#missing"),
    outputBuffer: document.querySelector("#outputBuffer"),
    macPrompt: document.querySelector("#macPrompt"),
    copyPrompt: document.querySelector("#copyPrompt")
  };

  let context;
  let processor;
  let socket;
  let ring;
  let clockOffsetMs = 0;
  let targetBufferMs = Number(ui.buffer.value);
  let startedPlayback = false;
  let underruns = 0;
  let missingPackets = 0;
  let lastSequence;
  let latencyEstimateMs = 0;
  let tonePlaying = false;
  let packetsReceived = 0;
  let lastPacketAt = 0;
  let pendingUnderrunAt;
  let metricTimer;
  let startPromise;
  let lastTelemetryAt = 0;
  let metricsResetAt = performance.now();

  class StereoRing {
    constructor(capacityFrames) {
      this.capacity = capacityFrames;
      this.left = new Float32Array(capacityFrames);
      this.right = new Float32Array(capacityFrames);
      this.read = 0;
      this.write = 0;
      this.available = 0;
      this.fraction = 0;
    }

    clear() {
      this.read = 0;
      this.write = 0;
      this.available = 0;
      this.fraction = 0;
    }

    discard(frames) {
      const amount = Math.min(frames, this.available);
      this.read = (this.read + amount) % this.capacity;
      this.available -= amount;
      return amount;
    }

    writeInterleaved(view, frames) {
      if (frames >= this.capacity) {
        const skipped = frames - this.capacity + 1;
        view = new DataView(
          view.buffer,
          view.byteOffset + skipped * CHANNELS * 2,
          view.byteLength - skipped * CHANNELS * 2
        );
        frames -= skipped;
        this.clear();
      }

      const overflow = Math.max(0, this.available + frames - this.capacity);
      if (overflow > 0) {
        this.discard(overflow);
      }

      let byteOffset = 0;
      for (let frame = 0; frame < frames; frame++) {
        this.left[this.write] = view.getInt16(byteOffset, true) / 32768;
        this.right[this.write] = view.getInt16(byteOffset + 2, true) / 32768;
        byteOffset += 4;
        this.write = (this.write + 1) % this.capacity;
      }
      this.available += frames;
    }

    render(leftOut, rightOut, outputRate, targetFrames) {
      if (!startedPlayback && this.available >= targetFrames) {
        startedPlayback = true;
      }

      let outputFrame = 0;
      if (!startedPlayback) {
        leftOut.fill(0);
        rightOut.fill(0);
        return;
      }

      const nominalRatio = SOURCE_RATE / outputRate;
      const error = this.available - targetFrames;
      const correction = clamp(error / (SOURCE_RATE * 2), -0.005, 0.005);
      const ratio = nominalRatio * (1 + correction);

      for (; outputFrame < leftOut.length; outputFrame++) {
        if (this.available < 2) {
          if (pendingUnderrunAt === undefined) {
            pendingUnderrunAt = performance.now();
          }
          startedPlayback = false;
          break;
        }

        const next = (this.read + 1) % this.capacity;
        leftOut[outputFrame] =
          this.left[this.read] +
          (this.left[next] - this.left[this.read]) * this.fraction;
        rightOut[outputFrame] =
          this.right[this.read] +
          (this.right[next] - this.right[this.read]) * this.fraction;

        const advanced = this.fraction + ratio;
        const wholeFrames = Math.floor(advanced);
        this.fraction = advanced - wholeFrames;
        this.read = (this.read + wholeFrames) % this.capacity;
        this.available -= wholeFrames;
      }

      if (outputFrame < leftOut.length) {
        leftOut.fill(0, outputFrame);
        rightOut.fill(0, outputFrame);
      }
    }
  }

  function clamp(value, minimum, maximum) {
    return Math.max(minimum, Math.min(maximum, value));
  }

  async function synchronizeClock() {
    let best = { rtt: Infinity, offset: 0 };
    for (let probe = 0; probe < 8; probe++) {
      const clientStart = Date.now();
      const perfStart = performance.now();
      const response = await fetch(`/clock?probe=${probe}&t=${clientStart}`, {
        cache: "no-store"
      });
      const serverTime = Number(await response.text());
      const perfEnd = performance.now();
      const clientEnd = Date.now();
      const rtt = perfEnd - perfStart;
      const midpoint = (clientStart + clientEnd) / 2;
      if (rtt < best.rtt) {
        best = { rtt, offset: serverTime - midpoint };
      }
    }
    clockOffsetMs = best.offset;
  }

  function start() {
    if (socket?.readyState === WebSocket.OPEN) {
      return Promise.resolve(true);
    }
    if (startPromise) {
      return startPromise;
    }

    startPromise = startInternal().finally(() => {
      startPromise = undefined;
    });
    return startPromise;
  }

  async function startInternal() {
    ui.start.disabled = true;
    ui.status.textContent = "Starting…";

    try {
      const AudioContextClass = window.AudioContext || window.webkitAudioContext;
      try {
        context = new AudioContextClass({
          latencyHint: "interactive",
          sampleRate: SOURCE_RATE
        });
      } catch {
        context = new AudioContextClass();
      }
      await context.resume();
      await synchronizeClock();

      ring = new StereoRing(SOURCE_RATE * RING_SECONDS);
      processor = context.createScriptProcessor(256, 0, CHANNELS);
      processor.onaudioprocess = event => {
        const left = event.outputBuffer.getChannelData(0);
        const right = event.outputBuffer.getChannelData(1);
        ring.render(
          left,
          right,
          context.sampleRate,
          Math.round(targetBufferMs * SOURCE_RATE / 1000)
        );
      };
      processor.connect(context.destination);

      const protocol = location.protocol === "https:" ? "wss:" : "ws:";
      socket = new WebSocket(`${protocol}//${location.host}/ws`);
      socket.binaryType = "arraybuffer";
      socket.onmessage = receivePacket;
      socket.onerror = () => {
        ui.status.textContent = "Connection error";
      };
      socket.onclose = () => {
        ui.status.textContent = "Disconnected";
        ui.start.disabled = false;
        ui.start.textContent = "Start live PC audio";
        tonePlaying = false;
        ui.tone.textContent = "Run continuous tone test";
        startedPlayback = false;
      };

      const connected = await new Promise((resolve, reject) => {
        const timeout = window.setTimeout(
          () => reject(new Error("Audio connection timed out")),
          5000
        );
        socket.addEventListener("open", () => {
          window.clearTimeout(timeout);
          ui.status.textContent = "Connected";
          ui.start.textContent = "Live PC audio connected";
          resolve(true);
        }, { once: true });
        socket.addEventListener("error", () => {
          window.clearTimeout(timeout);
          reject(new Error("Could not open the audio connection"));
        }, { once: true });
      });

      ui.outputBuffer.textContent =
        `${(256 / context.sampleRate * 1000).toFixed(1)} ms`;
      metricTimer = window.setInterval(updateMetrics, 250);
      return connected;
    } catch (error) {
      ui.status.textContent = "Could not start";
      ui.start.disabled = false;
      console.error(error);
      window.alert(`Could not start audio: ${error.message}`);
      return false;
    }
  }

  function receivePacket(event) {
    if (!(event.data instanceof ArrayBuffer) || event.data.byteLength < HEADER_BYTES) {
      return;
    }

    const header = new DataView(event.data, 0, HEADER_BYTES);
    if (header.getUint32(0, true) !== MAGIC) {
      return;
    }

    const sequence = header.getUint32(4, true);
    const senderPacketEndMs = header.getFloat64(8, true);
    const sampleRate = header.getUint32(16, true);
    const frames = header.getUint16(20, true);
    const channels = header.getUint8(22);
    const format = header.getUint8(23);

    if (sampleRate !== SOURCE_RATE || channels !== CHANNELS || format !== 1) {
      ui.status.textContent = "Unsupported audio format";
      return;
    }

    const expectedBytes = HEADER_BYTES + frames * channels * 2;
    if (event.data.byteLength < expectedBytes) {
      return;
    }

    if (lastSequence !== undefined) {
      const expected = (lastSequence + 1) >>> 0;
      if (sequence !== expected) {
        missingPackets += (sequence - expected) >>> 0;
      }
    }
    lastSequence = sequence;

    if (pendingUnderrunAt !== undefined) {
      const gapMs = performance.now() - pendingUnderrunAt;
      if (tonePlaying && gapMs < 500 && lastPacketAt > 0) {
        underruns++;
      }
      pendingUnderrunAt = undefined;
    }

    const queueBeforeMs = ring.available * 1000 / SOURCE_RATE;
    const arrivalServerTimeMs = Date.now() + clockOffsetMs;
    const packetAgeMs = Math.max(0, arrivalServerTimeMs - senderPacketEndMs);
    const outputLatencyMs =
      ((context.outputLatency || context.baseLatency || 0) * 1000);
    const predicted = packetAgeMs + queueBeforeMs + outputLatencyMs;
    latencyEstimateMs =
      latencyEstimateMs === 0
        ? predicted
        : latencyEstimateMs * 0.88 + predicted * 0.12;

    ring.writeInterleaved(
      new DataView(event.data, HEADER_BYTES, frames * channels * 2),
      frames
    );

    const maximumFrames = Math.round((targetBufferMs + 80) * SOURCE_RATE / 1000);
    if (ring.available > maximumFrames) {
      ring.discard(ring.available - Math.round(targetBufferMs * SOURCE_RATE / 1000));
    }

    packetsReceived++;
    lastPacketAt = performance.now();
  }

  function updateMetrics() {
    const queuedMs = ring ? ring.available * 1000 / SOURCE_RATE : 0;
    ui.queued.textContent = `${queuedMs.toFixed(1)} ms`;
    ui.underruns.textContent = String(underruns);
    ui.missing.textContent = String(missingPackets);
    ui.latency.textContent =
      packetsReceived > 5 ? `≈ ${Math.round(latencyEstimateMs)} ms` : "Measuring…";

    if (socket && socket.readyState === WebSocket.OPEN) {
      if (performance.now() - lastPacketAt > 1500) {
        ui.status.textContent = "Connected — waiting for PC audio";
      } else if (startedPlayback) {
        ui.status.textContent = "Playing";
      } else {
        ui.status.textContent = "Buffering";
      }
    }

    sendTelemetry(queuedMs);
  }

  function sendTelemetry(queuedMs) {
    const now = performance.now();
    if (!socket || socket.readyState !== WebSocket.OPEN ||
        now - lastTelemetryAt < 2000) {
      return;
    }
    lastTelemetryAt = now;

    const browserOverheadMs =
      context ? 256 / context.sampleRate * 1000 : 0;
    fetch("/telemetry", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        clientTimeUnixMs: Date.now(),
        safetyBufferMs: targetBufferMs,
        estimatedLatencyMs: latencyEstimateMs,
        queuedAudioMs: queuedMs,
        crackleEvents: underruns,
        networkLosses: missingPackets,
        browserOverheadMs,
        packetsReceived,
        testDurationSeconds: (now - metricsResetAt) / 1000,
        status: ui.status.textContent,
        tonePlaying
      }),
      cache: "no-store"
    }).catch(() => {});
  }

  function resetMetrics() {
    underruns = 0;
    missingPackets = 0;
    latencyEstimateMs = 0;
    packetsReceived = 0;
    metricsResetAt = performance.now();
    lastTelemetryAt = 0;
    lastSequence = undefined;
    pendingUnderrunAt = undefined;
    startedPlayback = false;
    ring?.clear();
  }

  ui.buffer.addEventListener("input", () => {
    targetBufferMs = Number(ui.buffer.value);
    ui.bufferValue.value = `${targetBufferMs} ms`;
    resetMetrics();
  });

  ui.start.addEventListener("click", start);
  ui.copyPrompt.addEventListener("click", async () => {
    await navigator.clipboard.writeText(ui.macPrompt.value);
    ui.copyPrompt.textContent = "Copied";
    window.setTimeout(() => {
      ui.copyPrompt.textContent = "Copy Mac build prompt";
    }, 1500);
  });
  ui.tone.addEventListener("click", async () => {
    ui.tone.disabled = true;
    try {
      if (!tonePlaying && !(await start())) {
        return;
      }
      const endpoint = tonePlaying ? "/tone/stop" : "/tone/start";
      await fetch(endpoint, { method: "POST" });
      tonePlaying = !tonePlaying;
      if (tonePlaying) {
        resetMetrics();
      }
      ui.tone.textContent = tonePlaying
        ? "Stop test tone"
        : "Run continuous tone test";
    } finally {
      ui.tone.disabled = false;
    }
  });

  window.addEventListener("pagehide", () => {
    if (tonePlaying) {
      navigator.sendBeacon("/tone/stop");
    }
  });
})();
