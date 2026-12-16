(() => {
  "use strict";

  const youtubeHost = /^(?:[\w-]+\.)*(?:youtube\.com|youtube-nocookie\.com)$|^youtu\.be$/;
  const bilibiliHost = /^(?:[\w-]+\.)*bilibili\.com$/;
  const directMedia = /\.(?:mp4|m4v|m3u8|mpd)$/i;
  const maxUrlLength = 8192; // Matches BridgeFrames.MaxSourceLength.

  function webUrl(value) {
    if (typeof value !== "string" || value.length > maxUrlLength || /[\u0000-\u001F\u007F-\u009F]/.test(value)) return null;
    try {
      const url = new URL(value);
      if ((url.protocol === "https:" || url.protocol === "http:") && !url.username && !url.password) {
        url.hash = "";
        return url.href.length <= maxUrlLength ? url : null;
      }
    } catch {
      // Empty media elements and blob URLs do not provide a usable HTTP address.
    }
    return null;
  }

  function videoPage(value) {
    const url = webUrl(value);
    if (!url) return null;

    if (youtubeHost.test(url.hostname)) {
      const [section, item] = url.pathname.split("/").filter(Boolean);
      const id = url.hostname === "youtu.be" ? section
        : section === "watch" ? url.searchParams.get("v")
        : ["shorts", "embed", "live"].includes(section) ? item
        : null;
      return id && /^[\w-]{11}$/.test(id) ? `https://www.youtube.com/watch?v=${id}` : null;
    }

    if (bilibiliHost.test(url.hostname)) {
      const match = /^\/video\/(BV[a-zA-Z0-9]+|av\d+)\/?$/i.exec(url.pathname);
      const playerId = url.hostname === "player.bilibili.com" && url.pathname === "/player.html"
        ? (url.searchParams.get("bvid") || `av${url.searchParams.get("aid") || ""}`)
        : "";
      const id = match?.[1] || playerId;
      if (/^(?:BV[a-zA-Z0-9]+|av\d+)$/i.test(id || "")) {
        const part = url.searchParams.get("p") || url.searchParams.get("page");
        return `https://www.bilibili.com/video/${id}${part && /^[1-9]\d*$/.test(part) ? `?p=${part}` : ""}`;
      }
      const episode = /^\/bangumi\/play\/(ep\d+)\/?$/i.exec(url.pathname);
      return episode ? `https://www.bilibili.com/bangumi/play/${episode[1]}` : null;
    }

    return directMedia.test(url.pathname) ? url.href : null;
  }

  function downloadAddress(page, source) {
    const pageUrl = webUrl(page);
    const known = videoPage(page);
    if (known) return known;

    // Use the page with the extractor on recognized services, so the current playback
    // quality does not limit the highest quality that can be downloaded.
    if (!pageUrl || youtubeHost.test(pageUrl.hostname) || bilibiliHost.test(pageUrl.hostname)) {
      return null;
    }
    const mediaUrl = webUrl(source);
    if (mediaUrl && directMedia.test(mediaUrl.pathname)) return mediaUrl.href;
    return pageUrl.href;
  }

  globalThis.LuoDianMedia = Object.freeze({ webUrl, videoPage, downloadAddress });
})();
