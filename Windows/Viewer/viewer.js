"use strict";

let [display, standbyDisplay] = document.querySelectorAll("img.display-frame");
const canvas = document.querySelector("#bitmap-frame");
// The Android WebView can composite a decoded image directly. On these panels a
// bitmaprenderer canvas introduces an extra presentation buffer.
const android = navigator.userAgent.includes("OpenDeskAndroid/");
let bitmapContext = !android && typeof createImageBitmap === "function" ? canvas.getContext("bitmaprenderer") : null;
const indicator = document.querySelector(".connection");
const statusLabel = document.querySelector("#status");
const resolution = document.querySelector("#resolution");
const notice = document.querySelector("#notice");
const heading = document.querySelector("#heading");
const detail = document.querySelector("#detail");
const retry = document.querySelector("#retry");
const fullscreen = document.querySelector("#fullscreen");
const disconnect = document.querySelector("#disconnect");
const revealControls = document.querySelector("#reveal-controls");
const stage = document.querySelector("#stage");
const viewer = document.documentElement;

let socket;
let hideControls;
const pointers = new Set();
let sendingTouch = false;
const pendingTouches = [];

if (android) {
  viewer.classList.add("android-viewer");
  const peer = document.querySelector("#peer");
  peer.textContent = location.hostname;
  peer.hidden = false;
  disconnect.hidden = false;
  revealControls.hidden = false;
  disconnect.addEventListener("click", () => leaveAndroid("disconnect"));
  revealControls.addEventListener("click", () => showControls());
  document.addEventListener("keydown", () => showControls());
  stage.addEventListener("pointerdown", startTouch);
  stage.addEventListener("pointermove", event => updateTouch("m", event));
  stage.addEventListener("pointerup", event => updateTouch("u", event));
  stage.addEventListener("pointercancel", event => updateTouch("c", event));
  stage.addEventListener("lostpointercapture", event => updateTouch("c", event));
}

function touchPoint(event, clamp) {
  const surface = bitmapContext ? canvas : display;
  const nativeWidth = bitmapContext ? canvas.width : display.naturalWidth;
  const nativeHeight = bitmapContext ? canvas.height : display.naturalHeight;
  if (surface.hidden || !nativeWidth)
    return null;
  const rect = surface.getBoundingClientRect();
  const scale = Math.min(rect.width / nativeWidth, rect.height / nativeHeight);
  const width = nativeWidth * scale;
  const height = nativeHeight * scale;
  if (!width || !height)
    return null;
  const x = (event.clientX - rect.left - (rect.width - width) / 2) / width;
  const y = (event.clientY - rect.top - (rect.height - height) / 2) / height;
  if (!clamp && (x < 0 || x > 1 || y < 0 || y > 1))
    return null;
  return [x, y].map(value => Math.round(65535 * Math.max(0, Math.min(1, value))));
}

// The host sends 48 kHz stereo PCM16 in little-endian order. HTTP reads can split any sample.
let audioSession;
const enableSound = document.querySelector("#start-audio");
enableSound.addEventListener("click", () => audioSession?.context.resume().catch(() => {}));
window.addEventListener("pagehide", stopAudio);

function stopAudio() {
  window.OpenDeskAudio?.setEnabled(false);
  const session = audioSession;
  audioSession = undefined;
  enableSound.hidden = true;
  if (!session) return;
  clearTimeout(session.retry);
  session.request.abort();
  session.context.close().catch(() => {});
}

function startAudio(key) {
  if (window.OpenDeskAudio) {
    window.OpenDeskAudio.setEnabled(true);
    return;
  }
  stopAudio();
  const context = new AudioContext({ latencyHint: "interactive" });
  const session = { context, request: new AbortController() };
  audioSession = session;
  const refreshButton = () => {
    if (audioSession === session) enableSound.hidden = context.state === "running";
  };
  context.onstatechange = refreshButton;
  refreshButton();
  context.resume().catch(refreshButton);
  readAudio(key, session);
}

async function readAudio(key, session) {
  const { context, request } = session;
  const block = new Uint8Array(960 * 4);
  const samples = new DataView(block.buffer);
  let filled = 0;
  let nextTime = 0;
  try {
    const response = await fetch("/audio", { method: "POST", headers: { "X-OpenDesk-Key": key },
      signal: request.signal, cache: "no-store" });
    if (!response.ok) throw new Error("Audio source unavailable");
    const reader = response.body.getReader();
    while (audioSession === session) {
      const { value, done } = await reader.read();
      if (done) break;
      for (let pos = 0; pos < value.length;) {
        const count = Math.min(block.length - filled, value.length - pos);
        block.set(value.subarray(pos, pos + count), filled);
        pos += count;
        filled += count;
        if (filled < block.length) continue;
        filled = 0;
        const now = context.currentTime;
        if (context.state !== "running" || nextTime > now + 0.09) continue;
        const buffer = context.createBuffer(2, 960, 48000);
        const left = buffer.getChannelData(0);
        const right = buffer.getChannelData(1);
        for (let frame = 0; frame < 960; frame++) {
          left[frame] = samples.getInt16(frame * 4, true) / 32768;
          right[frame] = samples.getInt16(frame * 4 + 2, true) / 32768;
        }
        if (nextTime < now + 0.005) nextTime = now + 0.025;
        const source = context.createBufferSource();
        source.buffer = buffer;
        source.connect(context.destination);
        source.start(nextTime);
        nextTime += buffer.duration;
      }
    }
  } catch {
    // Device changes and Wi-Fi interruptions can end audio while video stays connected.
  } finally {
    if (audioSession === session)
      session.retry = setTimeout(() => readAudio(key, session), 1500);
  }
}

function startTouch(event) {
  if (pointers.size >= 5 || pointers.has(event.pointerId) || socket?.readyState !== WebSocket.OPEN)
    return;
  const point = touchPoint(event, false);
  if (!point)
    return;
  event.preventDefault();
  stage.setPointerCapture(event.pointerId);
  pointers.add(event.pointerId);
  queueTouch("d", event.pointerId, point);
}

function updateTouch(phase, event) {
  if (!pointers.has(event.pointerId))
    return;
  if (phase !== "m")
    pointers.delete(event.pointerId);
  const point = touchPoint(event, true);
  if (phase === "c" || !point)
    queueTouch("c", event.pointerId, [0, 0]);
  else
    queueTouch(phase, event.pointerId, point);
}

function queueTouch(phase, id, point) {
  if (phase === "m") {
    for (let i = pendingTouches.length - 1; i >= 0 && pendingTouches[i].phase === "m"; i--) {
      if (pendingTouches[i].id === id) {
        pendingTouches.splice(i, 1);
        break;
      }
    }
  }
  pendingTouches.push({ phase, id, point });
  void sendTouches();
}

async function sendTouches() {
  if (sendingTouch)
    return;
  sendingTouch = true;
  try {
    while (pendingTouches.length && socket?.readyState === WebSocket.OPEN) {
      const { phase, id, point } = pendingTouches.shift();
      const response = await fetch("/touch", {
        method: "POST",
        headers: { "X-OpenDesk-Key": location.hash.slice(1) },
        body: [phase, id, ...point].join(" ")
      });
      if (!response.ok && response.status !== 409)
        break;
    }
  } catch {
    // A lost connection releases the touch contact on the host.
  } finally {
    pendingTouches.length = 0;
    sendingTouch = false;
  }
}

function showControls() {
  viewer.classList.remove("controls-hidden");
  clearTimeout(hideControls);
  if (android && (viewer.classList.contains("viewer-fit") || document.fullscreenElement)) {
    hideControls = setTimeout(() => viewer.classList.add("controls-hidden"), 4500);
  }
}

function leaveAndroid(reason) {
  stopAudio();
  const connection = socket;
  socket = undefined;
  connection?.close();
  releaseFrame();
  showControls();
  location.href = `opendesk://${reason}`;
}

function show(state, status, title, message, reconnect = false) {
  indicator.dataset.state = state;
  statusLabel.textContent = status;
  if (state === "live") {
    notice.hidden = true;
    (bitmapContext ? canvas : display).hidden = false;
    return;
  }
  heading.textContent = title;
  detail.textContent = message;
  retry.hidden = !reconnect;
  notice.hidden = false;
  canvas.hidden = true;
  display.hidden = true;
  resolution.hidden = true;
}

function releaseFrame() {
  stopAudio();
  canvas.hidden = true;
  bitmapContext?.transferFromImageBitmap(null);
  pointers.clear();
  pendingTouches.length = 0;
  for (const frame of [display, standbyDisplay]) {
    const url = frame.getAttribute("src");
    if (url) URL.revokeObjectURL(url);
    frame.removeAttribute("src");
    frame.hidden = true;
  }
}

function connect() {
  if (socket) {
    const previous = socket;
    socket = undefined;
    previous.close();
  }
  releaseFrame();
  const key = location.hash.slice(1);
  if (!/^[a-f0-9]{32}$/.test(key)) {
    show("offline", "Waiting", "Open a viewer link",
      "Copy a viewer link from OpenDesk on your Windows PC and open it here.");
    return;
  }

  show("connecting", "Connecting", "Connecting to your PC", "Waiting for the first frame.");
  const connection = new WebSocket(`wss://${location.host}/stream?v=3`);
  socket = connection;
  let receiveTimeout;
  const expectFrame = () => {
    clearTimeout(receiveTimeout);
    receiveTimeout = setTimeout(() => connection.close(), 12000);
  };
  expectFrame();
  connection.addEventListener("open", () => connection.send(key));
  let pendingFrame;
  let decoding = false;
  let displayed = 0;
  let ordinal = 0;
  let latestDrawn = 0;
  let drawScheduled = false;
  let sampledOrdinal = 0;
  let sampledAt = -1000;
  function acknowledge() {
    let feedback = `1 ${displayed}`;
    if (sampledOrdinal) {
      feedback += ` ${sampledOrdinal} ${Math.max(0, Math.round(performance.now() - sampledAt))}`;
      sampledOrdinal = 0;
    }
    connection.send(feedback);
  }
  function present(width, height, drawnOrdinal) {
    displayed++;
    if (indicator.dataset.state !== "live")
      show("live", "Live");
    (bitmapContext ? canvas : display).hidden = false;
    const dimensions = `${width} × ${height}`;
    if (resolution.textContent !== dimensions) resolution.textContent = dimensions;
    resolution.hidden = false;
    latestDrawn = drawnOrdinal;
    if (!drawScheduled && performance.now() - sampledAt >= 250) {
      drawScheduled = true;
      requestAnimationFrame(() => {
        drawScheduled = false;
        if (socket !== connection || document.hidden) return;
        // Count the image current at this rendering opportunity even if decoding replaced it.
        sampledOrdinal = latestDrawn;
        sampledAt = performance.now();
      });
    }
  }
  connection.addEventListener("message", async ({ data }) => {
    if (socket !== connection)
      return;
    expectFrame();
    if (data === "still") {
      ordinal++;
      acknowledge();
      return;
    }
    if (android && data === "audio-on") startAudio(key);
    if (android && data === "audio-off") stopAudio();
    if (!(data instanceof Blob))
      return;

    pendingFrame = { jpeg: data, frameOrdinal: ++ordinal };
    acknowledge();
    if (decoding)
      return;
    decoding = true;
    while (pendingFrame && socket === connection && connection.readyState === WebSocket.OPEN) {
      const { jpeg, frameOrdinal } = pendingFrame;
      pendingFrame = null;
      if (bitmapContext) {
        let bitmap;
        try {
          bitmap = await createImageBitmap(jpeg);
          if (socket !== connection || connection.readyState !== WebSocket.OPEN) return;
          const width = bitmap.width;
          const height = bitmap.height;
          if (canvas.width !== width) canvas.width = width;
          if (canvas.height !== height) canvas.height = height;
          bitmapContext.transferFromImageBitmap(bitmap);
          present(width, height, frameOrdinal);
          continue;
        } catch {
          if (socket !== connection || connection.readyState !== WebSocket.OPEN) return;
          bitmapContext = null;
          canvas.hidden = true;
        } finally {
          bitmap?.close();
        }
      }
      const nextUrl = URL.createObjectURL(jpeg.slice(0, jpeg.size, "image/jpeg"));
      const nextDisplay = standbyDisplay;
      nextDisplay.src = nextUrl;
      try {
        await nextDisplay.decode();
        if (socket !== connection || connection.readyState !== WebSocket.OPEN)
          return;
        const oldUrl = display.getAttribute("src");
        if (oldUrl) URL.revokeObjectURL(oldUrl);
        display.removeAttribute("src");
        display.hidden = true;
        standbyDisplay = display;
        display = nextDisplay;
        present(display.naturalWidth, display.naturalHeight, frameOrdinal);
      } catch {
        connection.close();
      } finally {
        if (socket !== connection || display !== nextDisplay)
          URL.revokeObjectURL(nextUrl);
      }
    }
    decoding = false;
  });
  connection.addEventListener("close", ({ code }) => {
    clearTimeout(receiveTimeout);
    if (socket !== connection)
      return;
    if (android) {
      leaveAndroid("connection-ended");
      return;
    }
    socket = undefined;
    releaseFrame();
    if (code === 1008) {
      show("offline", "Invite expired", "This link is no longer valid",
        "Copy the current viewer link from OpenDesk on your Windows PC.");
    } else {
      show("offline", "Disconnected", "Viewer disconnected",
        "Check that OpenDesk is sharing and that both devices are on the same network.", true);
    }
  });
}

retry.addEventListener("click", connect);
window.addEventListener("hashchange", connect);

function updateFullscreenButton() {
  if (viewer.classList.contains("viewer-fit"))
    fullscreen.textContent = "Exit fitted view";
  else if (document.fullscreenElement)
    fullscreen.textContent = "Exit full screen";
  else
    fullscreen.textContent = document.fullscreenEnabled ? "Full screen" : "Fit to window";
}

fullscreen.hidden = false;
fullscreen.addEventListener("click", async () => {
  if (viewer.classList.contains("viewer-fit")) {
    viewer.classList.remove("viewer-fit");
  } else if (document.fullscreenElement) {
    await document.exitFullscreen();
  } else {
    try {
      if (document.fullscreenEnabled)
        await viewer.requestFullscreen();
      else
        viewer.classList.add("viewer-fit");
    } catch {
      viewer.classList.add("viewer-fit");
    }
  }
  updateFullscreenButton();
  showControls();
});
document.addEventListener("fullscreenchange", () => {
  updateFullscreenButton();
  showControls();
});
updateFullscreenButton();

connect();
