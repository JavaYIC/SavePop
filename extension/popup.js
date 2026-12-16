"use strict";

const statusText = document.getElementById("connection");
const downloadButton = document.getElementById("download");
const mediaTitle = document.getElementById("media");
let tab;

function statusMessage(text, state = "") {
  statusText.dataset.state = state;
  statusText.textContent = text;
}

function displayMedia(media) {
  const title = media?.title?.trim();
  const label = title && !/https?:\/\//i.test(title) ? title : LuoDianMedia.webUrl(media?.url)?.hostname;
  mediaTitle.textContent = mediaTitle.title = label || "";
  mediaTitle.hidden = !label;
}

async function currentMedia() {
  if (typeof tab?.id !== "number") return null;
  try {
    const media = await chrome.tabs.sendMessage(tab.id, { action: "inspect" }, { frameId: 0 });
    return media?.url ? media : null;
  } catch {
    // Existing tabs may not yet have the content script after installation or reload.
  }
  const current = await chrome.tabs.get(tab.id);
  const url = LuoDianMedia.videoPage(current.url);
  return url ? { url, title: current.title } : null;
}

async function setup() {
  const [tabs, response] = await Promise.all([
    chrome.tabs.query({ active: true, currentWindow: true }),
    chrome.runtime.sendMessage({ action: "ping" })
  ]);
  [tab] = tabs;
  if (!response?.ok) {
    statusMessage(response?.error || "桌面端连接失败", "error");
    return;
  }
  const media = await currentMedia();
  displayMedia(media);
  if (media) statusMessage("可发送至桌面端", "ready");
  else statusMessage("当前页面未识别到可下载的视频");
  downloadButton.disabled = !media;
}

downloadButton.addEventListener("click", async event => {
  if (!event.isTrusted || downloadButton.disabled) return;
  downloadButton.disabled = true;
  downloadButton.setAttribute("aria-busy", "true");
  statusMessage("正在发送…");
  let canRetry = true;
  try {
    const media = await currentMedia();
    displayMedia(media);
    if (!media) {
      canRetry = false;
      statusMessage("当前页面未识别到可下载的视频");
      return;
    }
    const response = await chrome.runtime.sendMessage({ action: "download", ...media });
    if (response?.ok) {
      canRetry = false;
      statusMessage("已交给 SavePop", "ready");
    } else {
      statusMessage(response?.error || "发送失败", "error");
    }
  } catch {
    statusMessage("发送失败，请重新打开扩展后重试", "error");
  } finally {
    downloadButton.removeAttribute("aria-busy");
    downloadButton.disabled = !canRetry;
  }
});

setup().catch(() => { statusMessage("无法读取视频，请重新打开扩展", "error"); });
