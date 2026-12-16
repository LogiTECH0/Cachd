
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cachd.Core;
using CefSharp;
using CefSharp.Wpf;

namespace Cachd.Browser.Services;

public sealed class OfflineSnapshotService
{
    private readonly string _storageDirectory;
    private readonly OfflineFormStateStore _formStateStore;
    public OfflineSnapshotService()
    {
        _storageDirectory = Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData),
            "Cachd",
            "OfflinePages"
        );

        Directory.CreateDirectory(_storageDirectory);
        _formStateStore = new OfflineFormStateStore(Path.Combine(_storageDirectory, "FormState"));
    }

    public void MarkVisited(string url, DateTimeOffset visitedAt)
    {
        var path = OfflineSnapshotResolver.FindSnapshotPath(_storageDirectory, url);
        if (path is null)
            return;

        var metadata = OfflineSnapshotResolver.ReadMetadata(path);
        if (metadata is null
            || metadata.LastVisitedAt is { } lastVisited && lastVisited >= visitedAt)
            return;

        try
        {
            var metadataPath = path + ".json";
            var temporaryPath = metadataPath + ".tmp";
            File.WriteAllText(temporaryPath,
                JsonSerializer.Serialize(metadata with { LastVisitedAt = visitedAt }), Encoding.UTF8);
            File.Move(temporaryPath, metadataPath, overwrite: true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Cachd Offline] Could not update snapshot visit time: {ex.Message}");
        }
    }

    public int RemoveExpired(int retentionDays, IReadOnlyCollection<NavigationEvent> history)
    {
        if (retentionDays <= 0 || !Directory.Exists(_storageDirectory))
            return 0;

        var cutoff = DateTimeOffset.UtcNow.AddDays(-retentionDays);
        var removed = 0;
        foreach (var path in Directory.EnumerateFiles(_storageDirectory, "*.mhtml", SearchOption.TopDirectoryOnly))
        {
            var metadata = OfflineSnapshotResolver.ReadMetadata(path);
            if (metadata is null)
                continue;

            var lastVisited = history
                .Where(item => SamePage(item.Url, metadata.Url))
                .Select(item => (DateTimeOffset?)item.VisitedAt)
                .Max() ?? metadata.LastVisitedAt ?? metadata.SavedAt;
            if (metadata.LastVisitedAt is { } savedVisit && savedVisit > lastVisited)
                lastVisited = savedVisit;

            if (lastVisited >= cutoff)
                continue;

            DeleteSnapshotFiles(path);
            _formStateStore.Clear(metadata.Url);
            removed++;
        }

        return removed;
    }

    public int ClearAll()
    {
        if (!Directory.Exists(_storageDirectory))
            return 0;

        var paths = Directory.EnumerateFiles(_storageDirectory, "*.mhtml", SearchOption.TopDirectoryOnly).ToArray();
        var removed = 0;
        foreach (var path in paths)
        {
            DeleteSnapshotFiles(path);
            removed++;
        }

        _formStateStore.ClearAll();
        return removed;
    }

    private static bool SamePage(string first, string second)
        => Uri.TryCreate(first, UriKind.Absolute, out var firstUri)
            && Uri.TryCreate(second, UriKind.Absolute, out var secondUri)
            && Uri.Compare(firstUri, secondUri, UriComponents.HttpRequestUrl,
                UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0;

    private static void DeleteSnapshotFiles(string path)
    {
        foreach (var file in new[] { path, path + ".json", Path.ChangeExtension(path, ".html") })
        {
            try
            {
                if (File.Exists(file))
                    File.Delete(file);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Cachd Offline] Could not remove snapshot file: {ex.Message}");
            }
        }
    }

    public async Task<string?> SaveAsync(
        ChromiumWebBrowser browser,
        bool loadCompletionSignaled = false)
    {
        System.Diagnostics.Debug.WriteLine(
            $"[Cachd Offline] MHTML save - IsInitialized: {browser.IsBrowserInitialized}, IsLoading: {browser.IsLoading}");

        if (!browser.IsBrowserInitialized || (browser.IsLoading && !loadCompletionSignaled))
        {
            System.Diagnostics.Debug.WriteLine(
                $"[Cachd Offline] MHTML save - Browser not ready");
            return null;
        }

        if (browser.IsLoading && loadCompletionSignaled)
        {
            System.Diagnostics.Debug.WriteLine(
                "[Cachd Offline] Browser still reports loading after the completed-load event; capturing the current document.");
        }

        var cefBrowser = browser.GetBrowser();
        var url = cefBrowser.MainFrame?.Url;

        System.Diagnostics.Debug.WriteLine(
            $"[Cachd Offline] MHTML save - URL: {url}");

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            System.Diagnostics.Debug.WriteLine(
                $"[Cachd Offline] MHTML save - Invalid URL");
            return null;
        }

        if (uri.Scheme is not ("http" or "https"))
        {
            System.Diagnostics.Debug.WriteLine(
                $"[Cachd Offline] MHTML save - Invalid scheme: {uri.Scheme}");
            return null;
        }

        try
        {
            await PrepareResourcesForSnapshotAsync(browser);
            if (!string.Equals(
                    cefBrowser.MainFrame?.Url,
                    uri.AbsoluteUri,
                    StringComparison.OrdinalIgnoreCase))
            {
                System.Diagnostics.Debug.WriteLine(
                    "[Cachd Offline] Snapshot preparation cancelled because navigation changed.");
                return null;
            }

            System.Diagnostics.Debug.WriteLine(
                $"[Cachd Offline] MHTML save - Calling DevTools");

            var response = await browser
                .GetDevToolsClient()
                .Page
                .CaptureSnapshotAsync(CefSharp.DevTools.Page.CaptureSnapshotFormat.Mhtml);

            if (!string.Equals(
                    cefBrowser.MainFrame?.Url,
                    uri.AbsoluteUri,
                    StringComparison.OrdinalIgnoreCase))
            {
                System.Diagnostics.Debug.WriteLine(
                    "[Cachd Offline] Snapshot discarded because navigation changed during capture.");
                return null;
            }

            System.Diagnostics.Debug.WriteLine(
                $"[Cachd Offline] MHTML save - Data length: {response.Data?.Length ?? 0}");

            if (string.IsNullOrWhiteSpace(response.Data))
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[Cachd Offline] MHTML save - Empty response data");
                return null;
            }

            var normalizedUrl = uri.AbsoluteUri;
            var hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(normalizedUrl))
            );

            var filePath = Path.Combine(
                _storageDirectory,
                $"{hash}.mhtml"
            );

            if (!OfflineSnapshotResolver.IsValidSnapshotArchive(response.Data, normalizedUrl))
                return null;

            var stagingDirectory = Path.Combine(_storageDirectory, ".pending", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stagingDirectory);
            try
            {
                var stagedArchivePath = Path.Combine(stagingDirectory, Path.GetFileName(filePath));
                var stagedHtmlPath = Path.ChangeExtension(stagedArchivePath, ".html");
                await File.WriteAllTextAsync(stagedArchivePath, response.Data, Encoding.UTF8);

                if (MhtmlParser.IsChromiumErrorArchive(stagedArchivePath))
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[Cachd Offline] Chromium error page was not saved as {normalizedUrl}.");
                    return null;
                }

                var stagedInteractiveHtml = EnsureInteractiveHtml(stagedArchivePath, "[]");

                var stagedMetadataPath = Path.Combine(stagingDirectory, Path.GetFileName(filePath) + ".json");
                var now = DateTimeOffset.UtcNow;
                var metadata = new OfflineSnapshotMetadata(normalizedUrl, now, now);
                await File.WriteAllTextAsync(
                    stagedMetadataPath,
                    JsonSerializer.Serialize(metadata),
                    Encoding.UTF8);

                File.Move(stagedArchivePath, filePath, overwrite: true);
                if (stagedInteractiveHtml is not null)
                    File.Move(stagedInteractiveHtml, Path.ChangeExtension(filePath, ".html"), overwrite: true);
                File.Move(stagedMetadataPath, filePath + ".json", overwrite: true);
            }
            finally
            {
                if (Directory.Exists(stagingDirectory))
                    Directory.Delete(stagingDirectory, recursive: true);
            }

            if (!File.Exists(Path.ChangeExtension(filePath, ".html")))
                System.Diagnostics.Debug.WriteLine($"[Cachd Offline] Interactive HTML copy unavailable for {filePath}");

            System.Diagnostics.Debug.WriteLine(
                $"[Cachd Offline] Snapshot saved: {url}"
            );

            System.Diagnostics.Debug.WriteLine(
                $"[Cachd Offline] File: {filePath}"
            );

            return filePath;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[Cachd Offline] Snapshot error: {ex.Message} | {ex.StackTrace}"
            );

            return null;
        }
    }

    private static async Task PrepareResourcesForSnapshotAsync(ChromiumWebBrowser browser)
    {
        const string prepareScript = """
            (() => {
              window.__cachdSnapshotPreparationComplete = false;
              (async () => {
                try {
                  const images = Array.from(document.images);
                  for (const image of images) {
                    if (image.loading === 'lazy') image.loading = 'eager';
                  }

                  const fontStylesheets = await Promise.all(Array.from(document.styleSheets, async sheet => {
                    try {
                      return {
                        css: Array.from(sheet.cssRules, rule => rule.cssText).join('\n'),
                        base: sheet.href || document.baseURI
                      };
                    } catch {
                      if (!sheet.href) return { css: '', base: document.baseURI };
                      try {
                        const response = await fetch(sheet.href, { signal: AbortSignal.timeout(2500) });
                        return {
                          css: response.ok ? await response.text() : '',
                          base: sheet.href
                        };
                      } catch {
                        return { css: '', base: sheet.href };
                      }
                    }
                  }));
                  const fontFaces = fontStylesheets.flatMap(sheet =>
                    Array.from(sheet.css.matchAll(/@font-face\s*\{[^}]*\}/gi), match => ({
                      face: match[0], base: sheet.base
                    })));
                  const embeddedFontFaces = await Promise.all(fontFaces.map(async ({ face, base }) => {
                    const urls = Array.from(face.matchAll(/url\(\s*(['"]?)(.*?)\1\s*\)/gi));
                    let embedded = false;
                    let result = face;
                    for (const match of urls) {
                      const source = match[2].trim();
                      if (!source || /^(data:|blob:)/i.test(source)) continue;
                      let fontUrl;
                      try { fontUrl = new URL(source, base).href; } catch { continue; }
                      try {
                        const response = await fetch(fontUrl, { signal: AbortSignal.timeout(2500) });
                        if (!response.ok) continue;
                        const bytes = new Uint8Array(await response.arrayBuffer());
                        let binary = '';
                        for (let offset = 0; offset < bytes.length; offset += 0x8000)
                          binary += String.fromCharCode(...bytes.subarray(offset, offset + 0x8000));
                        const extension = new URL(fontUrl).pathname.split('.').pop().toLowerCase();
                        const mime = response.headers.get('content-type')?.split(';')[0]
                          || ({woff2:'font/woff2', woff:'font/woff', ttf:'font/ttf', otf:'font/otf', eot:'application/vnd.ms-fontobject'}[extension])
                          || 'application/octet-stream';
                        const dataUrl = `data:${mime};base64,${btoa(binary)}`;
                        result = result.replace(match[0], `url("${dataUrl}")`);
                        embedded = true;
                      } catch { }
                    }
                    return embedded ? result : '';
                  }));
                  const embeddedFaces = embeddedFontFaces.filter(Boolean);
                  if (embeddedFaces.length) {
                    const style = document.createElement('style');
                    style.setAttribute('data-cachd-embedded-fonts', 'v1');
                    style.textContent = embeddedFaces.join('\n');
                    (document.head || document.documentElement).appendChild(style);
                    await Promise.race([
                      Promise.allSettled(embeddedFaces.map(face => {
                        const family = face.match(/font-family\s*:\s*(['"]?)([^;'"]+)\1/i)?.[2]?.trim();
                        const weight = face.match(/font-weight\s*:\s*([^;]+);?/i)?.[1]?.trim() || '400';
                        return family ? document.fonts.load(`${weight} 16px "${family}"`) : Promise.resolve();
                      })),
                      new Promise(resolve => setTimeout(resolve, 2500))
                    ]);
                  }

                  const visibleVideos = Array.from(document.querySelectorAll('video'))
                    .filter(video => {
                      const rect = video.getBoundingClientRect();
                      return rect.bottom > 0 && rect.right > 0
                        && rect.top < innerHeight && rect.left < innerWidth;
                    }).slice(0, 1);
                  for (const video of visibleVideos) {
                    if (video.readyState < HTMLMediaElement.HAVE_CURRENT_DATA) {
                      video.preload = 'auto';
                      video.load();
                    }
                  }

                  const timeout = milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds));
                  const imageAndFontLoads = Promise.allSettled([
                    document.fonts?.ready || Promise.resolve(),
                    ...images.filter(image => image.currentSrc || image.src)
                      .map(image => image.decode ? image.decode() : Promise.resolve())
                  ]);
                  const videoLoads = Promise.allSettled(visibleVideos.map(video =>
                    video.readyState >= HTMLMediaElement.HAVE_CURRENT_DATA
                      ? Promise.resolve()
                      : new Promise(resolve => {
                          video.addEventListener('loadeddata', resolve, { once: true });
                          video.addEventListener('error', resolve, { once: true });
                        })));

                  await Promise.race([imageAndFontLoads, timeout(3500)]);
                  await Promise.race([videoLoads, timeout(1800)]);
                } catch (error) {
                  console.warn('[Cachd Offline] Resource preparation failed', error);
                } finally {
                  window.__cachdSnapshotPreparationComplete = true;
                }
              })();
              return true;
            })();
            """;

        try
        {
            var frame = browser.GetBrowser()?.MainFrame;
            if (frame is null)
                return;

            var response = await frame.EvaluateScriptAsync(prepareScript);
            if (!response.Success)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[Cachd Offline] Could not start resource preparation: {response.Message}");
                return;
            }

            for (var attempt = 0; attempt < 60; attempt++)
            {
                var completed = await frame.EvaluateScriptAsync(
                    "window.__cachdSnapshotPreparationComplete === true");
                if (completed.Success && Equals(completed.Result, true))
                {
                    System.Diagnostics.Debug.WriteLine(
                        "[Cachd Offline] Lazy images, visible video, and fonts prepared for snapshot.");
                    return;
                }

                await Task.Delay(100);
            }

            System.Diagnostics.Debug.WriteLine(
                "[Cachd Offline] Resource preparation timed out; capturing currently loaded content.");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Cachd Offline] Could not prepare lazy resources: {ex.Message}");
        }
    }

    public static string? CreateFormStateScript(string mhtmlPath, string savedStateJson)
    {
        try
        {
            if (!File.Exists(mhtmlPath))
                return null;

            var sourceHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(mhtmlPath)));
            var sourceUrl = OfflineSnapshotResolver.ReadSnapshotContentLocation(mhtmlPath) ?? string.Empty;
            var wrappedScript = FormStateScript
                .Replace("__SNAPSHOT_ID__", Path.GetFileNameWithoutExtension(mhtmlPath), StringComparison.Ordinal)
                .Replace("__SOURCE_HASH__", sourceHash, StringComparison.Ordinal)
                .Replace("__SOURCE_URL_JSON__", JsonSerializer.Serialize(sourceUrl), StringComparison.Ordinal)
                .Replace("__INITIAL_STATE_JSON__", JsonSerializer.Serialize(savedStateJson), StringComparison.Ordinal);
            var match = Regex.Match(wrappedScript, @"<script\b[^>]*>(?<code>[\s\S]*?)</script\s*>", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups["code"].Value : null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[Cachd Offline] Could not create form state script for {mhtmlPath}: {ex.Message}");
            return null;
        }
    }

    public static string? EnsureInteractiveHtml(string mhtmlPath, string? savedStateJson = null)
    {
        try
        {
            if (!File.Exists(mhtmlPath))
                return null;

            savedStateJson ??= "[]";
            var htmlPath = Path.ChangeExtension(mhtmlPath, ".html");
            var sourceHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(mhtmlPath)));
            var stateHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(savedStateJson)));
            var marker = $"data-cachd-form-state-hash=\"{stateHash}\"";
            if (File.Exists(htmlPath))
            {
                var currentHtml = File.ReadAllText(htmlPath);
                if (currentHtml.Contains("data-cachd-local-form-state=\"v12\"", StringComparison.Ordinal)
                    && currentHtml.Contains($"data-cachd-source-hash=\"{sourceHash}\"", StringComparison.OrdinalIgnoreCase)
                    && currentHtml.Contains(marker, StringComparison.Ordinal))
                    return htmlPath;
            }

            var extractedHtml = MhtmlParser.ExtractHtmlWithResources(mhtmlPath);
            if (!MhtmlParser.IsHtmlDocument(extractedHtml)
                || MhtmlParser.IsChromiumErrorDocument(extractedHtml))
                return null;

            var script = CreateFormStateScript(mhtmlPath, savedStateJson);
            if (script is null)
                return null;

            var preparedHtml = PrepareInteractiveHtml(extractedHtml, script, sourceHash, stateHash);
            var temporaryPath = htmlPath + ".tmp";
            File.WriteAllText(temporaryPath, preparedHtml, Encoding.UTF8);
            File.Move(temporaryPath, htmlPath, overwrite: true);
            return htmlPath;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Cachd Offline] Could not prepare interactive HTML for {mhtmlPath}: {ex.Message}");
            return null;
        }
    }

    private static string PrepareInteractiveHtml(string html, string script, string sourceHash, string stateHash)
    {
        html = Regex.Replace(html, @"<(object|embed|applet|frame)\b[^>]*>[\s\S]*?</\1\s*>", "", RegexOptions.IgnoreCase);
        html = Regex.Replace(html, @"<(object|embed|applet|frame)\b[^>]*/?>", "", RegexOptions.IgnoreCase);
        html = Regex.Replace(html,
            @"<meta\b(?=[^>]*\bhttp-equiv\s*=\s*(?:['""]\s*)?content-security-policy(?:\s*['""])?)[^>]*>",
            "",
            RegexOptions.IgnoreCase);
        var scriptTag = $"<script data-cachd-local-form-state=\"v12\" data-cachd-source-hash=\"{sourceHash}\" data-cachd-form-state-hash=\"{stateHash}\">{script}</script>";
        var bodyEnd = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return bodyEnd >= 0 ? html.Insert(bodyEnd, scriptTag) : html + scriptTag;
    }

    private const string FormStateScript = """
        <script data-cachd-local-form-state="v12" data-cachd-source-hash="__SOURCE_HASH__">
        (() => {
          const storageKey = 'cachd-form-state-v2:__SNAPSHOT_ID__';
          const sourceUrl = __SOURCE_URL_JSON__;
          const initialStateJson = __INITIAL_STATE_JSON__;
          const excluded = /password|passwd|passcode|secret|token|auth|csrf|cookie|credit|card|cvv|cvc|ssn|social.?security|one.?time.?code|(^|[^a-z])otp([^a-z]|$)|(^|[^a-z])pin([^a-z]|$)/i;
          const controls = () => Array.from(document.querySelectorAll('input, textarea, select'));
          let bridgeSave = Promise.resolve();
          let saveTimer;
          const persistNative = (json) => {
            if (!window.CefSharp?.BindObjectAsync || !sourceUrl) return Promise.resolve();
            bridgeSave = bridgeSave.catch(() => {})
              .then(() => CefSharp.BindObjectAsync('cachdSystem'))
              .then(() => cachdSystem.saveOfflineFormState(sourceUrl, json))
              .then((saved) => { if (!saved) throw new Error('Native form state save rejected'); });
            return bridgeSave;
          };
          const eligible = (el) => {
            const type = (el.type || '').toLowerCase();
            const identity = `${el.name || ''} ${el.id || ''} ${el.autocomplete || ''}`;
            return !excluded.test(identity)
              && !['password', 'hidden', 'file', 'submit', 'button', 'reset', 'image'].includes(type)
              && !el.disabled;
          };
          const controlKey = (el) => {
            const labelledBy = (el.getAttribute('aria-labelledby') || '').split(/\s+/)
              .map(id => document.getElementById(id)?.textContent || '').join(' ');
            const question = el.closest('[role="listitem"]')?.querySelector('[role="heading"]')?.textContent || '';
            const label = el.labels?.[0]?.textContent || el.getAttribute('aria-label') || labelledBy || question;
            const normalizedLabel = label.trim().replace(/\s+/g, ' ').slice(0, 240);
            if (!el.id && !el.name && !el.autocomplete && !normalizedLabel) return null;
            const optionValue = ['checkbox', 'radio'].includes(el.type) ? el.value : '';
            return JSON.stringify([el.type || el.tagName.toLowerCase(), el.id || '', el.name || '', el.autocomplete || '', normalizedLabel, optionValue]);
          };
          const save = (flushNative = false) => {
            try {
              const state = controls().map((el, index) => {
                if (!eligible(el)) return null;
                const key = controlKey(el);
                if (el instanceof HTMLInputElement && ['checkbox', 'radio'].includes(el.type))
                  return { index, key, id: el.id, type: el.type, name: el.name, value: el.value, checked: el.checked };
                if (el instanceof HTMLSelectElement && el.multiple)
                  return { index, key, id: el.id, type: 'select-multiple', name: el.name,
                    values: Array.from(el.selectedOptions, option => option.value) };
                return { index, key, id: el.id, type: el.type || el.tagName.toLowerCase(), name: el.name,
                  value: String(el.value || '').slice(0, 50000) };
              });
              const json = JSON.stringify(state);
              if (json.length > 900000) throw new Error('Form data is too large');
              try { localStorage.setItem(storageKey, json); } catch { }
              clearTimeout(saveTimer);
              if (flushNative) return persistNative(json);
              saveTimer = setTimeout(() => persistNative(json).catch(error =>
                console.warn('[Cachd Offline] Form state sync failed', error)), 200);
              message.textContent = 'Form values saved on this device';
              return Promise.resolve();
            } catch (error) {
              message.textContent = 'Could not save form values';
              console.warn('[Cachd Offline] Form state save failed', error);
              if (flushNative) throw error;
            }
          };
          const host = document.createElement('div');
          host.style.cssText = 'all:initial!important;position:fixed!important;right:12px!important;bottom:12px!important;z-index:2147483647!important';
          const shadow = host.attachShadow({ mode: 'closed' });
          shadow.innerHTML = `<style>
            :host { all: initial; }
            .panel { display:flex; align-items:center; gap:10px; max-width:min(520px,calc(100vw - 24px)); box-sizing:border-box; padding:10px 12px; color:#E8E8E8; background:rgba(16,26,32,.97); border:1px solid #34434B; border-radius:12px; box-shadow:0 10px 32px rgba(0,0,0,.38); backdrop-filter:blur(14px); font:13px/1.4 'Segoe UI',Arial,sans-serif; }
            .indicator { width:8px; height:8px; flex:none; border-radius:50%; background:#D9B141; box-shadow:0 0 10px rgba(217,177,65,.35); }
            .message { min-width:0; color:#E8E8E8; overflow-wrap:anywhere; }
            button { flex:none; padding:6px 10px; color:#D9B141; background:#202B32; border:1px solid #34434B; border-radius:8px; font:500 12px 'Segoe UI',Arial,sans-serif; white-space:nowrap; cursor:pointer; transition:background .16s ease,border-color .16s ease; }
            button:hover { background:#26343B; border-color:#D9B141; }
            button:focus-visible { outline:2px solid #D9B141; outline-offset:2px; }
          </style><div class="panel"><span class="indicator" aria-hidden="true"></span><span class="message" role="status">Changes will be saved on this device</span><button type="button">Clear saved values</button></div>`;
          const message = shadow.querySelector('.message');
          const clear = shadow.querySelector('button');
          clear.addEventListener('click', () => {
            try {
              try { localStorage.removeItem(storageKey); } catch { }
              if (sourceUrl && window.CefSharp?.BindObjectAsync)
                CefSharp.BindObjectAsync('cachdSystem')
                  .then(() => cachdSystem.clearOfflineFormState(sourceUrl));
              for (const el of controls()) {
                if (!eligible(el)) continue;
                if (el instanceof HTMLInputElement && ['checkbox', 'radio'].includes(el.type)) el.checked = false;
                else if (el instanceof HTMLSelectElement) el.selectedIndex = -1;
                else el.value = '';
              }
              message.textContent = 'Saved values cleared';
            } catch (error) {
              message.textContent = 'Could not clear saved values';
              console.warn('[Cachd Offline] Form state clear failed', error);
            }
          });

          try {
            let localState = '';
            try { localState = localStorage.getItem(storageKey) || ''; } catch { }
            const saved = JSON.parse(localState || initialStateJson || '[]');
            if (saved.length) message.textContent = 'Restored saved values from this device';
            for (const item of saved) {
              const candidates = controls().filter(eligible);
              const el = item.key
                ? candidates.find(candidate => controlKey(candidate) === item.key)
                : (item.id || item.name)
                  ? candidates.find(candidate => candidate.type === item.type
                    && (!item.id || candidate.id === item.id)
                    && (!item.name || candidate.name === item.name))
                  : null;
              if (!el || el.type !== item.type || (el.name || '') !== item.name) continue;
              if (item.type === 'checkbox' || item.type === 'radio') el.checked = !!item.checked;
              else if (item.type === 'select-multiple') {
                const values = new Set(item.values || []);
                for (const option of el.options) option.selected = values.has(option.value);
              } else if (typeof item.value === 'string') el.value = item.value;
            }
            if (saved.length && sourceUrl)
              persistNative(JSON.stringify(saved)).catch(error =>
                console.warn('[Cachd Offline] Could not restore form state to local storage', error));
          } catch (error) {
            message.textContent = 'Local form storage is unavailable';
            console.warn('[Cachd Offline] Form state restore failed', error);
          }

          document.body.append(host);
          window.cachdReturnOnline = async () => {
            if (!sourceUrl) return;
            try {
              await save(true);
              await CefSharp.BindObjectAsync('cachdSystem');
              cachdSystem.returnToOnline(sourceUrl);
            } catch (error) {
              message.textContent = 'Could not transfer offline form changes';
              console.warn('[Cachd Offline] Could not return online with saved form data', error);
            }
          };
          document.addEventListener('input', () => save(), true);
          document.addEventListener('change', () => save(), true);
          document.addEventListener('submit', () => save(true), true);
          window.addEventListener('pagehide', () => save(true));
        })();
        </script>
        """;
}

