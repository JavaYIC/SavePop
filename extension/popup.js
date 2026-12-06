"use strict";

const statusText = document.getElementById("connection");
const downloadButton = document.getElementById("download");
let tab;

async function currentMedia() {
  if (typeof tab?.id !== "number") return null;
  try {
    const media = await chrome.tabs.sendMessage(tab.id, { action: "inspect" }, { frameId: 0 });
    if (media?.url) return media;
  } catch {
    // Existing tabs may not yet have the content script after installation or reload.
  }
  const url = LuoDianMedia.videoPage(tab.url);
  return url ? { url, title: tab.title } : null;
}

async function setup() {
  const [tabs, response] = await Promise.all([
    chrome.tabs.query({ active: true, currentWindow: true }),
    chrome.runtime.sendMessage({ action: "ping" })
  ]);
  [tab] = tabs;
  if (!response?.ok) {
    statusText.textContent = response?.error || "桌面端连接失败";
    return;
  }
  const media = await currentMedia();
  statusText.textContent = media ? "已连接桌面端" : "已连接，当前页面未识别到视频";
  downloadButton.disabled = !media;
}

downloadButton.addEventListener("click", async event => {
  if (!event.isTrusted) return;
  downloadButton.disabled = true;
  statusText.textContent = "正在发送…";
  try {
    const media = await currentMedia();
    if (!media) {
      statusText.textContent = "当前页面未识别到视频";
      return;
    }
    const response = await chrome.runtime.sendMessage({ action: "download", ...media });
    statusText.textContent = response?.ok ? "已交给 SavePop" : response?.error || "发送失败";
  } catch {
    statusText.textContent = "发送失败，请重新打开扩展后重试";
  } finally {
    downloadButton.disabled = false;
  }
});

setup().catch(() => { statusText.textContent = "桌面端连接失败"; });
