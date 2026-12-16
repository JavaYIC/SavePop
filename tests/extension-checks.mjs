// Offline checks for the Edge extension. No Edge profile, native host or network is used.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { setImmediate } from "node:timers/promises";
import vm from "node:vm";

const load = name => readFile(new URL("../extension/" + name, import.meta.url), "utf8");
const [targets, background, popup] = await Promise.all(["media-target.js", "background.js", "popup.js"].map(load));
const context = { URL };
vm.runInNewContext(targets, context);
const { webUrl, videoPage, downloadAddress } = context.LuoDianMedia;
const yt = "https://www.youtube.com/watch?v=abcdefghijk";
const bili = "https://www.bilibili.com/video/BV1234567890";
const page = "https://example.invalid/watch";
const mp4 = "https://example.invalid/movie.mp4?q=x&v=1";

test("YouTube details and Shorts prefer the page over preview media", () => {
  assert.equal(downloadAddress(yt + "&list=other", mp4), yt);
  assert.equal(videoPage("https://www.youtube.com/shorts/abcdefghijk"), yt);
  assert.equal(videoPage("https://youtu.be/abcdefghijk"), yt);
  assert.equal(downloadAddress("https://www.youtube.com/", mp4), null);
});

test("Bilibili detail and embedded pages preserve the video part", () => {
  assert.equal(videoPage(bili + "/?p=2&tracking=extra"), bili + "?p=2");
  assert.equal(videoPage("https://player.bilibili.com/player.html?bvid=BV1234567890&page=3"), bili + "?p=3");
  assert.equal(downloadAddress("https://www.bilibili.com/", mp4), null);
});

test("direct and generic media keep query parameters and drop fragments", () => {
  assert.equal(downloadAddress(page, mp4 + "#preview"), mp4);
  assert.equal(downloadAddress(page, "blob:https://example.invalid/video"), page);
  assert.equal(downloadAddress(page, "https://example.invalid/video.m3u8"), "https://example.invalid/video.m3u8");
});

test("address validation matches host length after URL normalization", () => {
  assert.equal(webUrl(mp4.padEnd(8192, "a")).href.length, 8192);
  for (const address of [mp4.padEnd(8193, "a"), mp4 + "页".repeat(1000), mp4 + "\n",
    "file:///movie.mp4", "https://user@example.invalid/"]) assert.equal(webUrl(address), null);
});

test("background accepts only its extension and keeps URL titles out of history", async () => {
  const calls = [];
  let receive;
  const runtime = {
    id: "test", onMessage: { addListener: fn => { receive = fn; } },
    sendNativeMessage: async (host, request) => { calls.push({ host, request }); return { ok: true }; }
  };
  vm.runInNewContext(background, { chrome: { runtime }, LuoDianMedia: context.LuoDianMedia, importScripts() {} });
  const message = { action: "download", url: mp4, title: mp4 };
  assert.equal(receive(message, { id: "other" }, () => assert.fail()), false);
  const response = await new Promise(resolve => receive(message, { id: "test" }, resolve));
  assert.equal(response.ok, true);
  assert.equal(calls.length, 1);
  assert.equal(calls[0].host, "com.luodian.download");
  assert.equal(calls[0].request.url, mp4);
  assert.equal(calls[0].request.title, undefined);
});

async function popupFixture(media, reply = { ok: true }) {
  const downloads = [];
  const elements = {
    media: {}, connection: { dataset: {} },
    download: { disabled: true, addEventListener(type, fn) { this[type] = fn; }, setAttribute() {}, removeAttribute() {} }
  };
  const tab = { id: 10, url: yt, title: "Video" };
  vm.runInNewContext(popup, {
    document: { getElementById: id => elements[id] },
    LuoDianMedia: context.LuoDianMedia,
    chrome: {
      tabs: { query: async () => [tab], get: async () => tab, sendMessage: media },
      runtime: { sendMessage: async request => {
        if (request.action === "ping") return { ok: true };
        downloads.push(request);
        return reply;
      } }
    }
  });
  await setImmediate();
  return { ...elements, downloads };
}

test("popup respects a negative content-script response", async () => {
  const view = await popupFixture(async () => null);
  assert.equal(view.download.disabled, true);
  assert.equal(view.media.hidden, true);
});

test("popup falls back to the current tab when the content script is unavailable", async () => {
  const view = await popupFixture(async () => { throw new Error("No content script"); });
  assert.equal(view.media.textContent, "Video");
  await view.download.click({ isTrusted: false });
  assert.equal(view.downloads.length, 0);
  await view.download.click({ isTrusted: true });
  assert.equal(view.downloads[0].url, yt);
  assert.equal(view.download.disabled, true);
  assert.equal(view.connection.textContent, "已交给 SavePop");
});

test("popup hides URL titles and offers retry after rejection", async () => {
  const view = await popupFixture(async () => ({ url: mp4, title: mp4 }), { ok: false, error: "连接失败" });
  assert.equal(view.media.textContent, "example.invalid");
  await view.download.click({ isTrusted: true });
  assert.equal(view.download.disabled, false);
  assert.equal(view.connection.dataset.state, "error");
  assert.equal(view.connection.textContent, "连接失败");
});
