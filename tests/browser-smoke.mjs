import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import path from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { fileURLToPath } from "node:url";

// Usage: node tests/browser-smoke.mjs [--hover-only | loopback fixture URL] [browser executable]
const hoverOnly = process.argv[2] === "--hover-only";
const server = hoverOnly && createServer((_, response) => {
  response.writeHead(200, { "Content-Type": "text/html; charset=utf-8" });
  response.end(`<!doctype html><style>body{margin:64px;min-height:1500px}
    video{background:#37314b;display:block}</style><video width="480" height="270"></video>`);
});
if (server) await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
const fixture = server ? new URL(`http://127.0.0.1:${server.address().port}/fixture.html`)
  : new URL(process.argv[2] || "http://127.0.0.1:8769/fixture.html");
assert.equal(fixture.protocol, "http:");
assert.equal(fixture.hostname, "127.0.0.1", "Use only a local, synthetic video fixture");

const executable = process.argv[3] || path.join(
  process.env["ProgramFiles(x86)"] || "C:/Program Files (x86)",
  "Microsoft/Edge/Application/msedge.exe"
);
const extension = fileURLToPath(new URL("../extension", import.meta.url));
const temp = path.resolve(tmpdir());
const profile = await mkdtemp(path.join(temp, "savepop-browser-test-"));
const browser = spawn(executable, [
  // Keep the headless process attached so cleanup also works when Edge has a launcher.
  ...(path.basename(executable).toLowerCase() === "msedge.exe" ? ["--edge-skip-compat-layer-relaunch"] : []),
  "--headless=new",
  "--disable-gpu",
  "--no-first-run",
  "--disable-background-networking",
  "--remote-debugging-port=0",
  `--user-data-dir=${profile}`,
  `--disable-extensions-except=${extension}`,
  `--load-extension=${extension}`,
  fixture.href
], { windowsHide: true, stdio: ["ignore", "ignore", "pipe"] });

let browserError = "";
let browserLaunchError;
browser.stderr.setEncoding("utf8");
browser.stderr.on("data", text => { browserError = (browserError + text).slice(-1600); });
browser.on("error", error => { browserLaunchError = error; });

async function waitFor(check, description, timeout = 10000) {
  const deadline = Date.now() + timeout;
  while (Date.now() < deadline) {
    if (browserLaunchError) throw browserLaunchError;
    if (browser.exitCode !== null) throw new Error(`Browser stopped with exit code ${browser.exitCode}\n${browserError}`);
    const value = await check();
    if (value) return value;
    await delay(100);
  }
  throw new Error(`Timed out waiting for ${description}`);
}

async function connect(endpoint) {
  const socket = new WebSocket(endpoint);
  await new Promise((resolve, reject) => {
    socket.addEventListener("open", resolve, { once: true });
    socket.addEventListener("error", () => reject(new Error("Cannot connect to the isolated browser")), { once: true });
  });

  let serial = 0;
  const requests = new Map();
  socket.addEventListener("message", event => {
    const packet = JSON.parse(String(event.data));
    const request = requests.get(packet.id);
    if (!request) return;
    requests.delete(packet.id);
    clearTimeout(request.timer);
    if (packet.error) request.reject(new Error(packet.error.message));
    else request.resolve(packet.result);
  });
  socket.addEventListener("close", () => {
    for (const request of requests.values()) {
      clearTimeout(request.timer);
      request.reject(new Error("Isolated browser disconnected"));
    }
    requests.clear();
  });

  return {
    close: () => socket.close(),
    send(method, params = {}) {
      return new Promise((resolve, reject) => {
        const id = ++serial;
        const timer = setTimeout(() => {
          requests.delete(id);
          reject(new Error(`Browser command timed out: ${method}`));
        }, 5000);
        requests.set(id, { timer, resolve, reject });
        socket.send(JSON.stringify({ id, method, params }));
      });
    }
  };
}

let cdp;
try {
  const port = await waitFor(async () => {
    const data = await readFile(path.join(profile, "DevToolsActivePort"), "utf8").catch(() => "");
    return parseInt(data, 10);
  }, "the DevTools endpoint");
  const target = await waitFor(async () => {
    try {
      const tabs = await (await fetch(`http://127.0.0.1:${port}/json/list`, { signal: AbortSignal.timeout(1000) })).json();
      return tabs.find(tab => tab.type === "page" && tab.url === fixture.href);
    } catch {
      return null;
    }
  }, "the local fixture tab");
  cdp = await connect(target.webSocketDebuggerUrl);

  async function evaluate(expression) {
    const response = await cdp.send("Runtime.evaluate", { expression, returnByValue: true });
    if (response.exceptionDetails) throw new Error(response.exceptionDetails.text);
    return response.result.value;
  }

  await waitFor(() => evaluate('Boolean(document.querySelector("[data-savepop-floating]"))'), "the extension content script");
  await cdp.send("Emulation.setEmulatedMedia", { features: [
    { name: "prefers-reduced-motion", value: "no-preference" }
  ] });
  const player = await waitFor(() => evaluate(`(() => {
    const box = document.querySelector("video")?.getBoundingClientRect();
    return box?.width > 150 && box.height > 84 ? { x: box.left + 24, y: box.top + 36 } : null;
  })()`), "a visible video in the fixture");
  const readButton = `(() => {
    const panel = document.querySelector("[data-savepop-floating]");
    const button = panel.shadowRoot.querySelector("button");
    const rail = getComputedStyle(button.parentElement, "::before");
    const box = panel.getBoundingClientRect();
    return { visible: panel.style.visibility === "visible", x: box.left + box.width / 2,
      y: box.top + box.height / 2, state: button.dataset.state || "", detail: button.title,
      glow: rail.backgroundColor, rail: parseFloat(rail.width),
      glass: getComputedStyle(button).backdropFilter, spacing: getComputedStyle(button).letterSpacing };
  })()`;
  const move = (x, y) => cdp.send("Input.dispatchMouseEvent", { type: "mouseMoved", x, y });
  const hidden = () => waitFor(async () => !(await evaluate(readButton)).visible, "the button to hide");
  assert.equal((await evaluate(readButton)).visible, false, "hidden before the first hover");
  await move(player.x, player.y);
  const button = await waitFor(async () => {
    const value = await evaluate(readButton);
    return value.visible && value;
  }, "the floating download button");
  assert.equal(button.glow, "rgb(255, 31, 113)", "pink light behind the glass");
  assert.equal(button.glass, "blur(15px)");

  const { x, y } = button;
  await move(x, y);
  const hover = await waitFor(async () => {
    const value = await evaluate(readButton);
    return value.visible && value.rail > button.rail && value.spacing === "3px" && value;
  }, "the neon hover animation");
  assert.equal(hover.x, x, "hover does not move the button");
  assert.equal(hover.y, y, "hover does not move the button");

  await evaluate('document.querySelector("[data-savepop-floating]").shadowRoot.querySelector("button").click()');
  assert.equal((await evaluate(readButton)).state, "", "untrusted click ignored");

  if (hoverOnly) {
    await move(16, 16);
    await hidden();
    await move(player.x, player.y);
    await waitFor(async () => (await evaluate(readButton)).visible, "hover to restore the button");
    await evaluate("scrollTo(0, 420)");
    await hidden();
    await evaluate("scrollTo(0, 0)");
    await waitFor(async () => (await evaluate(readButton)).visible, "the player to return beneath the pointer");
    await evaluate("document.querySelector('video').remove()");
    await hidden();
    console.log(`Hover, glass animation, exit, scroll and removal passed (${path.basename(executable)}).`);
  } else {
    const click = { x, y, button: "left", clickCount: 1 };
    await cdp.send("Input.dispatchMouseEvent", { type: "mousePressed", ...click });
    await cdp.send("Input.dispatchMouseEvent", { type: "mouseReleased", ...click });
    const result = await waitFor(async () => {
      const value = await evaluate(readButton);
      return ["success", "error"].includes(value.state) && value;
    }, "desktop bridge acknowledgement", 15000);
    assert.equal(result.state, "success", result.detail);
    assert.equal(result.detail, "已交给 SavePop");
    console.log(`Browser extension accepted a real click and received native acknowledgement (${path.basename(executable)}).`);
  }
} finally {
  if (server) server.close();
  cdp?.close();
  if (browser.pid && browser.exitCode === null) browser.kill();
  if (path.dirname(profile) === temp && path.basename(profile).startsWith("savepop-browser-test-")) {
    await rm(profile, { recursive: true, force: true, maxRetries: 3, retryDelay: 100 }).catch(() => {});
  }
}
