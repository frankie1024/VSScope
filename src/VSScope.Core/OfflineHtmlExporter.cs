using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace VSScope.Core;

public enum HtmlPackageMode
{
    Auto,
    SingleFileEmbedded,
    FolderLinked
}

public sealed record ComparisonHtmlImage(string OutputName, string FilePath, string? RelativeHref = null);

public sealed record ComparisonHtmlGroup(string Name, uint FrameNumber, IReadOnlyList<ComparisonHtmlImage> Images);

public static class OfflineHtmlExporter
{
    public const int AutoEmbedFrameThreshold = 10;

    public static bool ShouldEmbed(int groupCount, HtmlPackageMode preference) => preference switch
    {
        HtmlPackageMode.SingleFileEmbedded => true,
        HtmlPackageMode.FolderLinked => false,
        _ => groupCount <= AutoEmbedFrameThreshold
    };

    public static async Task WriteAsync(
        string htmlPath,
        string title,
        IReadOnlyList<ComparisonHtmlGroup> groups,
        bool embedImages,
        bool isChinese = false,
        CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(htmlPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

        var safeTitle = string.IsNullOrWhiteSpace(title)
            ? (isChinese ? "VSScope 对比报告" : "VSScope Comparison")
            : title.Trim();
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        const string marker = "__VSSCOPE_DATA_JSON__";
        var idx = HtmlTemplate.IndexOf(marker, StringComparison.Ordinal);
        var prefix = HtmlTemplate[..idx]
            .Replace("__VSSCOPE_LANG__", isChinese ? "zh-CN" : "en", StringComparison.Ordinal)
            .Replace("__VSSCOPE_TITLE__", HtmlEscape(safeTitle), StringComparison.Ordinal)
            .Replace("__LBL_SWITCH__", isChinese ? "切换" : "Switch", StringComparison.Ordinal)
            .Replace("__LBL_WIPE__", isChinese ? "卷帘" : "Wipe", StringComparison.Ordinal)
            .Replace("__LBL_DIFF__", isChinese ? "差异" : "Diff", StringComparison.Ordinal)
            .Replace("__LBL_HEAT__", isChinese ? "热力图" : "Heatmap", StringComparison.Ordinal)
            .Replace("__LBL_FIT__", isChinese ? "适应" : "Fit", StringComparison.Ordinal)
            .Replace("__LBL_NEAREST__", isChinese ? "最近邻" : "Nearest", StringComparison.Ordinal)
            .Replace("__LBL_FOOTER__", isChinese
                ? "←/→ 切换帧 · 1-9 / 点击切换源 · 滚轮缩放 · 拖拽平移"
                : "←/→ Frame · 1-9 / Click Switch Source · Wheel Zoom · Drag Pan", StringComparison.Ordinal);
        var suffix = HtmlTemplate[(idx + marker.Length)..]
            .Replace("__LBL_DIFF_ERR__", isChinese
                ? "差异与热力图模式需要单文件内嵌 HTML 或通过本地 HTTP 服务打开。"
                : "Diff/Heatmap requires single-file embedded HTML or a local HTTP server.", StringComparison.Ordinal);

        var tmpPath = $"{htmlPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                await WriteTextAsync(fs, prefix, utf8, ct).ConfigureAwait(false);
                await WritePayloadJsonAsync(fs, safeTitle, groups, embedImages, utf8, ct).ConfigureAwait(false);
                await WriteTextAsync(fs, suffix, utf8, ct).ConfigureAwait(false);
            }
            File.Move(tmpPath, htmlPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    private static async Task WritePayloadJsonAsync(
        Stream output,
        string title,
        IReadOnlyList<ComparisonHtmlGroup> groups,
        bool embedImages,
        UTF8Encoding utf8,
        CancellationToken ct)
    {
        var header = $"{{\"title\":{SafeJson(title)},\"embedded\":{(embedImages ? "true" : "false")},\"generatedAt\":{SafeJson(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))},\"groups\":[";
        await WriteTextAsync(output, header, utf8, ct).ConfigureAwait(false);

        const int chunkSize = 48 * 1024;
        byte[]? readBuf = embedImages ? ArrayPool<byte>.Shared.Rent(chunkSize) : null;
        byte[]? b64Buf = embedImages ? ArrayPool<byte>.Shared.Rent(Base64.GetMaxEncodedToUtf8Length(chunkSize)) : null;
        try
        {
            for (var g = 0; g < groups.Count; g++)
            {
                ct.ThrowIfCancellationRequested();
                var grp = groups[g];
                var gHead = (g > 0 ? "," : string.Empty) + $"{{\"name\":{SafeJson(grp.Name)},\"frame\":{grp.FrameNumber.ToString(CultureInfo.InvariantCulture)},\"images\":[";
                await WriteTextAsync(output, gHead, utf8, ct).ConfigureAwait(false);

                for (var i = 0; i < grp.Images.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var img = grp.Images[i];
                    var iHead = (i > 0 ? "," : string.Empty) + $"{{\"name\":{SafeJson(img.OutputName)},\"src\":";
                    await WriteTextAsync(output, iHead, utf8, ct).ConfigureAwait(false);

                    if (embedImages)
                    {
                        await WritePngDataUriAsync(output, img.FilePath, readBuf!, chunkSize, b64Buf!, utf8, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        var href = BuildSafeImageHref(img.RelativeHref, img.FilePath);
                        await WriteTextAsync(output, SafeJson(href), utf8, ct).ConfigureAwait(false);
                    }

                    await WriteTextAsync(output, "}", utf8, ct).ConfigureAwait(false);
                }

                await WriteTextAsync(output, "]}", utf8, ct).ConfigureAwait(false);
            }

            await WriteTextAsync(output, "]}", utf8, ct).ConfigureAwait(false);
        }
        finally
        {
            if (readBuf is not null) ArrayPool<byte>.Shared.Return(readBuf);
            if (b64Buf is not null) ArrayPool<byte>.Shared.Return(b64Buf);
        }
    }

    private static async Task WritePngDataUriAsync(
        Stream output,
        string pngPath,
        byte[] readBuf,
        int chunkSize,
        byte[] b64Buf,
        UTF8Encoding utf8,
        CancellationToken ct)
    {
        await WriteTextAsync(output, "\"data:image/png;base64,", utf8, ct).ConfigureAwait(false);
        await using var input = new FileStream(pngPath, FileMode.Open, FileAccess.Read, FileShare.Read, chunkSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffered = 0;
        while (true)
        {
            var n = await input.ReadAsync(readBuf.AsMemory(buffered, chunkSize - buffered), ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (buffered > 0)
                {
                    Base64.EncodeToUtf8(readBuf.AsSpan(0, buffered), b64Buf, out _, out var written, isFinalBlock: true);
                    await output.WriteAsync(b64Buf.AsMemory(0, written), ct).ConfigureAwait(false);
                }
                break;
            }

            buffered += n;
            var triplets = (buffered / 3) * 3;
            if (triplets == 0) continue;

            Base64.EncodeToUtf8(readBuf.AsSpan(0, triplets), b64Buf, out _, out var encoded, isFinalBlock: false);
            await output.WriteAsync(b64Buf.AsMemory(0, encoded), ct).ConfigureAwait(false);
            var rem = buffered - triplets;
            if (rem > 0) Buffer.BlockCopy(readBuf, triplets, readBuf, 0, rem);
            buffered = rem;
        }
        await WriteTextAsync(output, "\"", utf8, ct).ConfigureAwait(false);
    }

    private static Task WriteTextAsync(Stream s, string text, UTF8Encoding utf8, CancellationToken ct) =>
        text.Length == 0 ? Task.CompletedTask : s.WriteAsync(utf8.GetBytes(text), ct).AsTask();

    private static string BuildSafeImageHref(string? relativeHref, string filePath)
    {
        if (!string.IsNullOrWhiteSpace(relativeHref))
        {
            var segments = relativeHref.Replace('\\', '/').Split('/');
            return string.Join('/', segments.Select(static s => s is "" or "." or ".." ? s : Uri.EscapeDataString(s)));
        }
        try
        {
            return new Uri(Path.GetFullPath(filePath)).AbsoluteUri;
        }
        catch
        {
            return filePath.Replace('\\', '/');
        }
    }

    private static string SafeJson(string value) =>
        $"\"{JsonEncodedText.Encode(value, JavaScriptEncoder.Default)}\"";

    private static string HtmlEscape(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);

    private const string HtmlTemplate = """
<!DOCTYPE html>
<html lang="__VSSCOPE_LANG__">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1" />
<title>__VSSCOPE_TITLE__</title>
<style>
  :root { --bg:#0f1116; --panel:#171a22; --border:#2a2f3d; --text:#eef1f7; --muted:#98a2b3; --accent:#3b82f6; }
  * { box-sizing:border-box; user-select:none; }
  html,body { margin:0; height:100%; background:var(--bg); color:var(--text); font-family:"Segoe UI",system-ui,sans-serif; overflow:hidden; }
  .app { display:grid; grid-template-rows:auto 1fr auto; height:100vh; }
  .topbar { display:flex; align-items:center; gap:8px; padding:8px 14px; background:var(--panel); border-bottom:1px solid var(--border); flex-wrap:wrap; }
  .title { font-weight:600; font-size:14px; margin-right:6px; }
  .grp { display:inline-flex; gap:4px; align-items:center; }
  button { background:#222735; color:var(--text); border:1px solid var(--border); border-radius:6px; padding:4px 10px; font-size:12px; cursor:pointer; }
  button:hover { border-color:#4b556b; }
  button.active { background:var(--accent); border-color:var(--accent); color:#fff; }
  .spacer { flex:1; }
  .stage { position:relative; overflow:hidden; background:#0a0c10; cursor:grab; }
  .stage.dragging { cursor:grabbing; }
  .wrap { position:absolute; left:0; top:0; transform-origin:0 0; }
  .wrap img,.wrap canvas { display:block; max-width:none; }
  .pix img,.pix canvas { image-rendering:pixelated; }
  .wipe { position:absolute; inset:0; overflow:hidden; pointer-events:none; }
  .wline { position:absolute; top:0; bottom:0; width:2px; background:rgba(255,255,255,.92); box-shadow:0 0 8px rgba(0,0,0,.85); pointer-events:none; }
  .badge { position:absolute; bottom:12px; left:12px; background:rgba(12,14,18,.84); border:1px solid rgba(255,255,255,.2); border-radius:6px; padding:5px 10px; font-size:12px; pointer-events:none; z-index:5; }
  .badge-r { left:auto; right:12px; }
  .footer { display:flex; align-items:center; justify-content:space-between; gap:12px; padding:6px 14px; background:var(--panel); border-top:1px solid var(--border); font-size:12px; color:var(--muted); }
  .frames { display:flex; gap:6px; overflow-x:auto; max-width:65vw; }
</style>
</head>
<body>
<div class="app">
  <div class="topbar">
    <span class="title" id="title"></span>
    <div class="grp" id="modes">
      <button data-m="flip" class="active">__LBL_SWITCH__</button>
      <button data-m="wipe">__LBL_WIPE__</button>
      <button data-m="diff">__LBL_DIFF__</button>
      <button data-m="heat">__LBL_HEAT__</button>
    </div>
    <div class="grp" id="sources"></div>
    <span class="spacer"></span>
    <div class="grp">
      <button id="fitBtn">__LBL_FIT__</button>
      <button id="oneBtn">1:1</button>
      <button id="pixBtn" class="active">__LBL_NEAREST__</button>
    </div>
  </div>
  <div class="stage pix" id="stage">
    <div class="wrap" id="wrap">
      <img id="imgA" alt="A" />
      <div class="wipe" id="wipeBox" style="display:none"><img id="imgB" alt="B" /></div>
      <canvas id="diffCvs" style="display:none"></canvas>
    </div>
    <div class="wline" id="wline" style="display:none"></div>
    <div class="badge" id="badgeL"></div>
    <div class="badge badge-r" id="badgeR" style="display:none"></div>
  </div>
  <div class="footer">
    <div class="frames" id="frames"></div>
    <span>__LBL_FOOTER__</span>
  </div>
</div>
<script>
const DATA = __VSSCOPE_DATA_JSON__;
let gIdx = 0, sIdx = 0, mode = "flip", split = 0.5, scale = 1, ox = 0, oy = 0, drag = false, dx = 0, dy = 0, moved = false;
const stage = document.getElementById("stage"), wrap = document.getElementById("wrap");
const imgA = document.getElementById("imgA"), imgB = document.getElementById("imgB"), wipeBox = document.getElementById("wipeBox"), wline = document.getElementById("wline");
const diffCvs = document.getElementById("diffCvs"), badgeL = document.getElementById("badgeL"), badgeR = document.getElementById("badgeR");
const sourcesEl = document.getElementById("sources"), framesEl = document.getElementById("frames");
document.getElementById("title").textContent = DATA.title;

function applyXform() {
  wrap.style.transform = `translate(${ox}px,${oy}px) scale(${scale})`;
  if (mode === "wipe" && imgA.naturalWidth) {
    imgB.style.width = `${imgA.naturalWidth}px`;
    imgB.style.height = `${imgA.naturalHeight}px`;
    const px = Math.round(imgA.naturalWidth * split);
    wipeBox.style.clipPath = `inset(0 0 0 ${px}px)`;
    wline.style.left = `${ox + px * scale}px`;
  }
}
function fitView() {
  if (!imgA.naturalWidth) return;
  const r = stage.getBoundingClientRect();
  scale = Math.min(r.width / imgA.naturalWidth, r.height / imgA.naturalHeight);
  ox = (r.width - imgA.naturalWidth * scale) / 2;
  oy = (r.height - imgA.naturalHeight * scale) / 2;
  applyXform();
}
function oneToOne() {
  const r = stage.getBoundingClientRect();
  scale = 1 / (window.devicePixelRatio || 1);
  ox = (r.width - imgA.naturalWidth * scale) / 2;
  oy = (r.height - imgA.naturalHeight * scale) / 2;
  applyXform();
}
function renderDiff() {
  const grp = DATA.groups[gIdx];
  if (!grp || grp.images.length < 2 || !imgA.naturalWidth || !imgB.naturalWidth) return;
  const w = imgA.naturalWidth, h = imgA.naturalHeight;
  diffCvs.width = w; diffCvs.height = h;
  const ctx = diffCvs.getContext("2d");
  try {
    const tA = document.createElement("canvas"); tA.width = w; tA.height = h; tA.getContext("2d").drawImage(imgA, 0, 0, w, h);
    const tB = document.createElement("canvas"); tB.width = w; tB.height = h; tB.getContext("2d").drawImage(imgB, 0, 0, w, h);
    const dA = tA.getContext("2d").getImageData(0, 0, w, h).data, dB = tB.getContext("2d").getImageData(0, 0, w, h).data;
    const out = ctx.createImageData(w, h), d = out.data;
    const heat = mode === "heat";
    for (let i = 0; i < d.length; i += 4) {
      const dr = Math.abs(dA[i] - dB[i]), dg = Math.abs(dA[i+1] - dB[i+1]), db = Math.abs(dA[i+2] - dB[i+2]);
      if (!heat) {
        d[i] = Math.min(255, dr * 4); d[i+1] = Math.min(255, dg * 4); d[i+2] = Math.min(255, db * 4); d[i+3] = 255;
      } else {
        const v = Math.min(1, ((dr + dg + db) / 765) * 6);
        d[i] = Math.round(Math.min(1, v * 2) * 255);
        d[i+1] = Math.round((v < 0.5 ? v * 2 : 2 - v * 2) * 255);
        d[i+2] = Math.round(Math.max(0, 1 - v * 2) * 255);
        d[i+3] = 255;
      }
    }
    ctx.putImageData(out, 0, 0);
  } catch {
    ctx.fillStyle = "#111"; ctx.fillRect(0, 0, w, h);
    ctx.fillStyle = "#f59e0b"; ctx.font = "16px sans-serif";
    ctx.fillText("__LBL_DIFF_ERR__", 24, 48);
  }
}
function loadGroup(resetFit) {
  const grp = DATA.groups[gIdx];
  if (!grp || !grp.images || grp.images.length === 0) return;
  const multi = grp.images.length > 1;
  if (!multi && mode !== "flip") mode = "flip";
  document.querySelectorAll("#modes button").forEach(b => {
    const needsMulti = b.dataset.m !== "flip";
    b.disabled = needsMulti && !multi;
    b.style.opacity = b.disabled ? "0.4" : "";
    b.classList.toggle("active", b.dataset.m === mode);
  });
  sIdx = Math.min(sIdx, Math.max(0, grp.images.length - 1));
  sourcesEl.innerHTML = "";
  grp.images.forEach((im, i) => {
    const b = document.createElement("button");
    b.textContent = `${i + 1}: ${im.name}`;
    if (i === sIdx) b.classList.add("active");
    b.onclick = () => { sIdx = i; loadGroup(false); };
    sourcesEl.appendChild(b);
  });
  framesEl.querySelectorAll("button").forEach((b, i) => b.classList.toggle("active", i === gIdx));
  const cur = grp.images[sIdx], bIdx = grp.images.length > 1 ? (sIdx === 0 ? 1 : sIdx) : 0, bSrc = grp.images[bIdx];
  const isDiff = mode === "diff" || mode === "heat", isWipe = mode === "wipe";
  imgA.style.display = isDiff ? "none" : "block";
  wipeBox.style.display = isWipe ? "block" : "none";
  wline.style.display = isWipe ? "block" : "none";
  diffCvs.style.display = isDiff ? "block" : "none";
  badgeR.style.display = (isWipe || isDiff) && grp.images.length > 1 ? "block" : "none";
  badgeL.textContent = mode === "flip" ? `${grp.name} · ${cur.name}` : `${grp.name} · A: ${grp.images[0].name}`;
  badgeR.textContent = `B: ${bSrc.name}`;
  imgA.onload = () => { if (resetFit) fitView(); else applyXform(); if (isDiff) renderDiff(); };
  imgB.onload = () => { if (isDiff) renderDiff(); applyXform(); };
  const targetA = mode === "flip" ? cur.src : grp.images[0].src;
  imgA.src = targetA;
  imgB.src = bSrc.src;
  if (imgA.complete && imgA.naturalWidth) {
    if (resetFit) fitView(); else applyXform();
    if (isDiff && imgB.complete && imgB.naturalWidth) renderDiff();
  }
}
DATA.groups.forEach((g, i) => {
  const b = document.createElement("button");
  b.textContent = g.name;
  b.onclick = () => { gIdx = i; loadGroup(false); };
  framesEl.appendChild(b);
});
document.querySelectorAll("#modes button").forEach(b => b.onclick = () => {
  mode = b.dataset.m;
  document.querySelectorAll("#modes button").forEach(x => x.classList.toggle("active", x === b));
  loadGroup(false);
});
document.getElementById("fitBtn").onclick = fitView;
document.getElementById("oneBtn").onclick = oneToOne;
document.getElementById("pixBtn").onclick = e => { stage.classList.toggle("pix"); e.target.classList.toggle("active"); };
stage.addEventListener("wheel", e => {
  e.preventDefault();
  const r = stage.getBoundingClientRect(), mx = e.clientX - r.left, my = e.clientY - r.top;
  const f = e.deltaY < 0 ? 1.18 : 1 / 1.18, ns = Math.min(16, Math.max(0.1, scale * f));
  ox = mx - (mx - ox) * (ns / scale); oy = my - (my - oy) * (ns / scale); scale = ns; applyXform();
}, { passive: false });
stage.addEventListener("pointerdown", e => { drag = true; moved = false; dx = e.clientX - ox; dy = e.clientY - oy; stage.classList.add("dragging"); });
window.addEventListener("pointermove", e => {
  if (mode === "wipe" && !drag && imgA.naturalWidth) {
    const r = stage.getBoundingClientRect();
    split = Math.min(1, Math.max(0, (e.clientX - r.left - ox) / (imgA.naturalWidth * scale)));
    applyXform();
  }
  if (!drag) return;
  if (Math.hypot(e.clientX - dx - ox, e.clientY - dy - oy) > 3) moved = true;
  ox = e.clientX - dx; oy = e.clientY - dy; applyXform();
});
window.addEventListener("pointerup", () => {
  if (drag && !moved && mode === "flip" && DATA.groups[gIdx]?.images.length > 1) {
    sIdx = (sIdx + 1) % DATA.groups[gIdx].images.length; loadGroup(false);
  }
  drag = false; stage.classList.remove("dragging");
});
window.addEventListener("keydown", e => {
  if (!DATA.groups || DATA.groups.length === 0) return;
  if (e.key === "ArrowLeft") { gIdx = (gIdx - 1 + DATA.groups.length) % DATA.groups.length; loadGroup(false); }
  else if (e.key === "ArrowRight") { gIdx = (gIdx + 1) % DATA.groups.length; loadGroup(false); }
  else if (e.key >= "1" && e.key <= "9") {
    const n = parseInt(e.key, 10) - 1;
    if (DATA.groups[gIdx] && n < DATA.groups[gIdx].images.length) { sIdx = n; loadGroup(false); }
  }
});
window.addEventListener("resize", fitView);
loadGroup(true);
</script>
</body>
</html>
""";
}
