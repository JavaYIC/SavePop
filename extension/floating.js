(() => {
  "use strict";

  const panel = document.createElement("div");
  panel.dataset.luodianFloating = "";
  Object.assign(panel.style, {
    position: "fixed",
    inset: "0 auto auto 0",
    width: "max-content",
    height: "max-content",
    pointerEvents: "none",
    zIndex: "2147483647",
    visibility: "hidden"
  });

  const root = panel.attachShadow({ mode: "open" });
  const styles = document.createElement("link");
  styles.rel = "stylesheet";
  styles.href = chrome.runtime.getURL("floating.css");
  const button = document.createElement("button");
  button.type = "button";
  button.className = "download";
  button.title = "用 SavePop 下载最高画质 MP4";
  button.setAttribute("aria-label", button.title);
  button.innerHTML = `
    <span class="now" aria-hidden="true">NOW</span>
    <svg viewBox="0 0 24 24" width="21" height="21" aria-hidden="true">
      <path d="M12 3v12m-5-5 5 5 5-5M4 16v4h16v-4" fill="none" stroke="currentColor"
        stroke-width="2" stroke-linecap="round" stroke-linejoin="round" />
    </svg>
    <span class="play" aria-hidden="true">下载</span>
    <span class="feedback" aria-live="polite"></span>`;
  const feedback = button.querySelector(".feedback");
  root.append(styles, button);
  document.documentElement.append(panel);

  let styled = false;
  let player = null;
  let showingDetailPage = false;
  let pointer = null;
  let pointingAtPanel = false;
  let requestedFrame = 0;
  let resetTimer = 0;
  let state = "";
  const playerSize = new ResizeObserver(refreshSoon);

  styles.addEventListener("load", () => {
    styled = true;
    refreshSoon();
  }, { once: true });

  function information(media) {
    if (!media?.isConnected) return null;
    const video = media instanceof HTMLVideoElement ? media : media.querySelector("video");
    if (video?.mediaKeys) return null;
    const url = LuoDianMedia.downloadAddress(location.href, video?.currentSrc || video?.src);
    return url ? { url, title: document.title } : null;
  }

  function detailPlayerSelectors() {
    if (self !== top) return null;
    const page = LuoDianMedia.videoPage(location.href);
    if (page?.startsWith("https://www.youtube.com/watch?v=")) {
      return location.pathname.startsWith("/shorts/")
        ? ["ytd-reel-video-renderer[is-active] #movie_player", "#shorts-player"]
        : ["#movie_player", "ytd-watch-flexy #player-container-inner", "ytm-player"];
    }
    if (page?.startsWith("https://www.bilibili.com/")
        && /^\/(?:video\/|bangumi\/play\/)/.test(location.pathname)) {
      return [".bpx-player-video-area", ".bpx-player-container", "#bilibili-player", "#playerWrap"];
    }
    return null;
  }

  function detailPlayer(selectors) {
    // The player's container can have a layout before the video itself is ready.
    let waitingForLayout = null;
    for (const selector of selectors) {
      const candidate = document.querySelector(selector);
      if (!candidate) continue;
      const box = candidate.getBoundingClientRect();
      if (box.width >= 150 && box.height >= 84) return candidate;
      waitingForLayout ??= candidate;
    }
    return waitingForLayout;
  }

  function setPlayer(next) {
    if (next === player) return;
    if (player) playerSize.unobserve(player);
    player = next;
    if (player) playerSize.observe(player);
  }

  function atPointer(media) {
    if (!media?.isConnected || !pointer) return false;
    const box = media.getBoundingClientRect();
    if (box.width < 150 || box.height < 84 || pointer.x < box.left || pointer.x > box.right
      || pointer.y < box.top || pointer.y > box.bottom) return false;
    const display = getComputedStyle(media);
    return display.visibility === "visible" && Number(display.opacity) > 0 && Boolean(information(media));
  }

  function underPointer() {
    if (!pointer) return null;
    if (atPointer(pointer.direct)) return pointer.direct;
    if (atPointer(player)) return player;
    for (const media of document.querySelectorAll("video")) {
      if (atPointer(media)) return media;
    }
    return null;
  }

  function place() {
    const box = player?.getBoundingClientRect();
    const viewport = document.documentElement;
    const right = Math.min(box?.right || 0, viewport.clientWidth);
    const top = Math.max(box?.top || 0, 0);
    const left = Math.max(box?.left || 0, 0);
    const bottom = Math.min(box?.bottom || 0, viewport.clientHeight);
    if (!styled || !player?.isConnected || right - left < panel.offsetWidth + 20 || bottom - top < 48) {
      panel.style.visibility = "hidden";
      return;
    }
    panel.style.transform = `translate(${Math.round(right - panel.offsetWidth - 10)}px, ${Math.round(top + 10)}px)`;
    panel.style.visibility = "visible";
  }

  function refreshSoon() {
    if (requestedFrame) return;
    requestedFrame = requestAnimationFrame(() => {
      requestedFrame = 0;
      const selectors = detailPlayerSelectors();
      if (selectors) {
        setPlayer(detailPlayer(selectors));
      } else if (showingDetailPage || (!pointingAtPanel && !state)) {
        setPlayer(underPointer());
      }
      showingDetailPage = Boolean(selectors);
      place();
    });
  }

  addEventListener("pointermove", event => {
    if (event.pointerType === "touch") return;
    const path = event.composedPath();
    pointingAtPanel = path.includes(panel);
    pointer = { x: event.clientX, y: event.clientY, direct: path.find(node => node instanceof HTMLVideoElement) };
    refreshSoon();
  }, { capture: true, passive: true });

  addEventListener("pointerout", event => {
    if (event.relatedTarget) return;
    pointingAtPanel = false;
    pointer = null;
    refreshSoon();
  }, { capture: true, passive: true });

  addEventListener("scroll", refreshSoon, { capture: true, passive: true });
  addEventListener("resize", refreshSoon);
  addEventListener("pageshow", refreshSoon);
  document.addEventListener("yt-navigate-finish", refreshSoon);
  addEventListener("pagehide", () => { panel.style.visibility = "hidden"; });
  document.addEventListener("fullscreenchange", () => {
    const container = document.fullscreenElement;
    (container && !(container instanceof HTMLVideoElement) ? container : document.documentElement).append(panel);
    refreshSoon();
  });

  // The hovered video can be recreated during SPA navigation without new pointer events.
  const observer = new MutationObserver(refreshSoon);
  observer.observe(document.documentElement, { childList: true, subtree: true });

  function showState(next, label, detail = label) {
    clearTimeout(resetTimer);
    state = next;
    button.dataset.state = next;
    button.disabled = next === "pending";
    button.title = detail;
    button.setAttribute("aria-label", detail);
    feedback.textContent = label;
    if (next !== "pending" && next) {
      resetTimer = setTimeout(() => {
        showState("", "", "用 SavePop 下载最高画质 MP4");
        refreshSoon();
      }, next === "error" ? 4200 : 1600);
    }
  }

  button.addEventListener("click", async event => {
    if (!event.isTrusted || state === "pending") return;
    event.preventDefault();
    event.stopPropagation();
    const media = information(player);
    if (!media) {
      showState("error", "无法识别", "没有识别到可下载的视频");
      return;
    }
    showState("pending", "正在发送…");
    try {
      const response = await chrome.runtime.sendMessage({ action: "download", ...media });
      if (response?.ok) showState("success", "已交给 SavePop");
      else showState("error", "发送失败", response?.error || "SavePop 未接收请求");
    } catch {
      showState("error", "发送失败", "扩展连接已中断，请刷新页面后重试");
    }
  });

  chrome.runtime.onMessage.addListener((message, sender, respond) => {
    if (sender.id !== chrome.runtime.id || message?.action !== "inspect") return false;
    const media = information(player)
      || Array.from(document.querySelectorAll("video")).map(information).find(Boolean);
    const page = LuoDianMedia.videoPage(location.href);
    respond(media || (page ? { url: page, title: document.title } : null));
    return false;
  });
})();
