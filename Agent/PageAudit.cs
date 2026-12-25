using System.Text;
using System.Text.Json;

namespace NexoraAI.Agent;

/// <summary>
/// Mira una página local como la vería una persona, en tamaño de escritorio y de móvil: la recorre entera y busca fallos que no
/// dan ningún error (texto invisible, menú sin estilos, pie vacío, imágenes o enlaces rotos, texto cortado, poco contraste).
/// Un modelo local rara vez los descubre leyendo el código.
/// </summary>
internal static class PageAudit
{
    internal const int MaxPages = 20;

    internal sealed record Result(string Title, List<string> Problems, List<string> Pages, bool Painted);

    private const string NotPainted = "El navegador integrado no se está dibujando (Nexora minimizada o tapada): no se pudo comprobar si hay texto invisible. Repite check con la ventana a la vista.";

    /// <summary>Null si no se pudo revisar (la página no se deja abrir en un marco, el panel está oculto…).</summary>
    public static async Task<Result?> RunAsync(IPageBrowser page, Uri address, CancellationToken token)
    {
        // Cada revisión lleva su número: así no se lee el resultado de una anterior que tardó más de la cuenta.
        var id = Guid.NewGuid().ToString("N");
        if (await page.EvaluateAsync($"({Script})({JsonSerializer.Serialize(address.AbsoluteUri)}, '{id}')", token) != "\"started\"") return null;
        for (var i = 0; i < 200; i++)
        {
            await Task.Delay(300, token);
            using var json = JsonDocument.Parse(await page.EvaluateAsync($"(window.__nexoraAudit || {{}})['{id}'] || null", token));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) continue;
            if (root.TryGetProperty("failed", out _)) return null;
            List<string> Strings(string name) => root.GetProperty(name).EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToList();
            return new Result(root.GetProperty("title").GetString() ?? string.Empty, Strings("problems"), Strings("pages"), root.GetProperty("painted").GetBoolean());
        }
        return null;
    }

    public static string Describe(Result result, string? workspace = null) => (result.Problems.Count == 0
        ? "Revisión visual (escritorio y móvil): sin fallos detectados."
        : $"Revisión visual (escritorio y móvil): {result.Problems.Count} posibles fallos que ve el usuario:\n- " + string.Join("\n- ", result.Problems.Select(problem => Explain(problem, workspace)))) + (result.Painted ? string.Empty : "\n" + NotPainted);

    private const string MissingClasses = " con clases que no existen en el CSS: ";

    /// <summary>Si las clases que faltan están en un CSS del proyecto que la página no carga, lo dice: basta con enlazarlo.</summary>
    internal static string Explain(string problem, string? workspace)
    {
        var at = problem.IndexOf(MissingClasses, StringComparison.Ordinal);
        if (at < 0 || string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace)) return problem;
        var rest = problem[(at + MissingClasses.Length)..];
        var end = rest.IndexOf(". ", StringComparison.Ordinal);
        var names = (end < 0 ? rest : rest[..end]).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 6 };
            var hits = Directory.EnumerateFiles(workspace, "*.css", options)
                .Select(path => (Path: Path.GetRelativePath(workspace, path).Replace('\\', '/'), Info: new FileInfo(path)))
                .Where(file => !file.Path.Contains("node_modules/", StringComparison.OrdinalIgnoreCase) && file.Info.Length < 1_000_000).Take(200)
                .Select(file => (file.Path, Found: Read(file.Info.FullName) is var css ? names.Where(name => System.Text.RegularExpressions.Regex.IsMatch(css, @"\." + System.Text.RegularExpressions.Regex.Escape(name) + @"(?![\w-])")).ToList() : []))
                .Where(file => file.Found.Count > 0).OrderByDescending(file => file.Found.Count).Take(2).ToList();
            return hits.Count == 0 ? problem
                : problem + " Causa probable: " + string.Join("; ", hits.Select(file => $"{file.Path} sí define {string.Join(", ", file.Found)}, pero la página no carga ese archivo: enlázalo")) + ".";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return problem; }

        static string Read(string path) { try { return File.ReadAllText(path); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return string.Empty; } }
    }

    /// <summary>Revisa la página y todas las del mismo sitio que enlaza.</summary>
    public static async Task<Services.ToolExecution> SiteAsync(IPageBrowser page, Uri start, CancellationToken token, string? workspace = null)
    {
        var pending = new Queue<string>([start.GetLeftPart(UriPartial.Query)]);
        // «/» y «/index.html» son la misma página: revisarla dos veces duplicaba sus fallos.
        static string Key(string address) => Uri.TryCreate(address, UriKind.Absolute, out var link) && link.AbsolutePath.EndsWith("/index.html", StringComparison.OrdinalIgnoreCase)
            ? link.GetLeftPart(UriPartial.Path)[..^"index.html".Length] + link.Query : address;
        var seen = new HashSet<string>(pending.Select(Key), StringComparer.OrdinalIgnoreCase);
        var output = new StringBuilder();
        // Un fallo de la plantilla se repite en todas las páginas: se agrupa para no gastar contexto.
        var found = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        int reviewed = 0, clean = 0;
        var painted = true;
        while (pending.TryDequeue(out var next) && reviewed < MaxPages)
        {
            var url = new Uri(next);
            var name = url.AbsolutePath == "/" ? "/" : url.AbsolutePath.TrimStart('/');
            reviewed++;
            if (await RunAsync(page, url, token) is not { } result) { output.AppendLine($"{name}: no se pudo revisar; ábrela con open."); continue; }
            painted &= result.Painted;
            if (result.Problems.Count == 0) clean++;
            foreach (var problem in result.Problems)
            {
                if (!found.TryGetValue(problem, out var pages)) found[problem] = pages = [];
                pages.Add(name);
            }
            foreach (var link in result.Pages) if (seen.Add(Key(link))) pending.Enqueue(link);
        }
        output.Insert(0, $"Revisión visual de {reviewed} páginas en escritorio y móvil: {clean} sin fallos, {found.Count} fallos distintos.\n");
        foreach (var (problem, pages) in found.OrderByDescending(p => p.Value.Count)) output.AppendLine($"- [{(pages.Count == reviewed && reviewed > 2 ? "todas" : string.Join(", ", pages))}] {Explain(problem, workspace)}");
        if (!painted) output.AppendLine(NotPainted);
        if (found.Count > 0) output.AppendLine("Añade cada fallo real a tu lista de tareas con todo_write, corrígelo en su causa y repite check hasta que no quede ninguno. Mira también una captura: esto no juzga el diseño.");
        return new Services.ToolExecution(output.ToString(), Summary: found.Count == 0 ? $"{reviewed} páginas sin fallos visibles" : $"{found.Count} fallos visibles en {reviewed} páginas");
    }

    internal const string Script = """
        (address, id) => {
          const store = window.__nexoraAudit = window.__nexoraAudit || {};
          const wait = ms => new Promise(r => setTimeout(r, ms));
          const problems = new Map(), pages = new Set(); let title = '', painted = true;
          const add = (text, size) => { const s = problems.get(text) || new Set(); s.add(size); problems.set(text, s); };
          const short = t => { t = (t || '').replace(/\s+/g, ' ').trim(); return t.length > 60 ? t.slice(0, 59) + '…' : t; };
          const name = e => e.tagName.toLowerCase() + (e.id ? '#' + e.id : typeof e.className === 'string' && e.className.trim() ? '.' + e.className.trim().split(/\s+/).slice(0, 2).join('.') : '');
          const rgba = c => { const m = /rgba?\(([^)]+)\)/.exec(c); if (!m) return null; const v = m[1].split(/[ ,\/]+/).filter(Boolean).map(Number); return [v[0], v[1], v[2], v.length > 3 ? v[3] : 1]; };
          const light = c => { const f = v => { v /= 255; return v <= .03928 ? v / 12.92 : ((v + .055) / 1.055) ** 2.4; }; return .2126 * f(c[0]) + .7152 * f(c[1]) + .0722 * f(c[2]); };

          const hex = c => { const v = rgba(c); return v ? '#' + v.slice(0, 3).map(n => Math.round(n).toString(16).padStart(2, '0')).join('') : c; };
          // Peso de un selector (id, clase, etiqueta), para saber qué regla gana.
          const weight = s => { s = s.replace(/:where\([^)]*\)/g, ''); const n = r => (s.match(r) || []).length; const ids = n(/#[\w-]+/g), cls = n(/\.[\w-]+|\[[^\]]*\]|(?<!:):(?!not|is|has)[\w-]+/g); return ids * 1e4 + cls * 100 + (s.replace(/\[[^\]]*\]|[.#:]+[\w-]+/g, ' ').match(/[a-z][\w-]*/gi) || []).length; };
          // Reglas que ponen color a un elemento (o al padre del que lo hereda), de la que gana a la que menos pesa.
          function colorRules(w, d, e) {
            for (let n = e; n && n.nodeType === 1; n = n.parentElement) {
              const found = []; let order = 0;
              if (n.style && n.style.color) found.push({ text: `su atributo style`, rank: 1e8, order: 1e6 });
              const walk = (rules, file) => { for (const r of rules) {
                if (r.media && !w.matchMedia(r.media.mediaText).matches) continue;
                if (r.selectorText && r.style && r.style.color) {
                  let best = -1; for (const s of r.selectorText.split(/,(?![^(]*\))/)) try { if (n.matches(s.trim())) best = Math.max(best, weight(s)); } catch { }
                  if (best >= 0) found.push({ text: `${file} «${r.selectorText.length > 70 ? r.selectorText.slice(0, 69) + '…' : r.selectorText}»`, rank: best + (r.style.getPropertyPriority('color') ? 1e9 : 0), order: order++ });
                }
                if (r.styleSheet) { try { walk(r.styleSheet.cssRules, r.href); } catch { } } else if (r.cssRules && r.cssRules.length) walk(r.cssRules, file);
              } };
              for (const sheet of d.styleSheets) { try { walk(sheet.cssRules, sheet.href ? decodeURI(new URL(sheet.href).pathname.split('/').pop()) : 'un <style> de la página'); } catch { } }
              if (found.length) return { from: n, rules: found.sort((a, b) => b.rank - a.rank || b.order - a.order) };
            }
            return null;
          }
          const cause = (w, d, e, holder) => {
            const hit = colorRules(w, d, e); if (!hit) return '';
            const [first, second] = hit.rules;
            return `. Texto ${hex(w.getComputedStyle(e).color)}, lo pone ${first.text}${hit.from === e ? '' : ' en ' + name(hit.from)}${second && hit.from === e ? `, que gana a ${second.text}` : ''}${holder ? `; el fondo es de ${name(holder)}` : ''}`;
          };

          async function look(width, height, size) {
            const frame = document.createElement('iframe');
            const scale = Math.min(innerWidth / width, innerHeight / height, 1);
            // Tiene que verse en pantalla: fuera de ella no se disparan las animaciones de entrada.
            frame.style.cssText = `position:fixed!important;left:0;top:0;width:${width}px;height:${height}px;max-width:none;max-height:none;border:0;z-index:2147483647;background:#fff;transform-origin:0 0;transform:scale(${scale})`;
            const loaded = new Promise(r => frame.onload = r);
            frame.src = address; document.documentElement.append(frame);
            try {
              await Promise.race([loaded, wait(8000)]);
              const w = frame.contentWindow, d = frame.contentDocument;
              if (!d || !d.body || !/^http/.test(w.location.href)) return false;
              title = d.title;
              await wait(900);
              const page = d.scrollingElement || d.documentElement;
              for (let y = 0, n = 0; y < page.scrollHeight && n < 20; y += height * .6, n++) { w.scrollTo({ top: y, behavior: 'instant' }); await wait(110); }
              w.scrollTo({ top: 0, behavior: 'instant' }); await wait(1300);
              let frames = 0; const tick = () => { frames++; w.requestAnimationFrame(tick); }; tick(); await wait(200);
              if (frames < 3) painted = false;
              await inspect(w, d, size, frames > 2);
              if (size === 'escritorio') { await links(w, d); await classes(w, d); }
              return true;
            } finally { frame.remove(); }
          }

          async function inspect(w, d, size, painting) {
            const css = new Map(), style = e => css.get(e) || (css.set(e, w.getComputedStyle(e)), css.get(e));
            const parents = e => { const list = []; for (let p = e; p && p !== d.documentElement; p = p.parentElement) list.push(p); return list; };
            const own = e => [...e.childNodes].some(n => n.nodeType === 3 && n.data.trim().length > 1);
            const wide = d.documentElement.clientWidth;
            const texts = [...d.body.querySelectorAll('*')].filter(e => own(e) && !/^(SCRIPT|STYLE|NOSCRIPT|TEMPLATE|OPTION|TITLE)$/.test(e.tagName) && !e.closest('svg,[aria-hidden=true],[hidden]')).slice(0, 3000);
            const invisible = [], pale = [], cut = [];
            for (const e of texts) {
              const s = style(e), b = e.getBoundingClientRect();
              if (s.display === 'none' || s.visibility !== 'visible' || b.width < 2 || b.height < 2) continue;
              const chain = parents(e);
              // Menús, ventanas y diapositivas ocultos a propósito no admiten el ratón, están fijos o esperan su turno.
              if (chain.some(p => style(p).pointerEvents === 'none' || style(p).position === 'fixed' && +style(p).opacity < .05 || /slide|carousel-item|tab-pane|modal|dropdown|submenu|tooltip|toast|sr-only|visually-hidden|skip/i.test(typeof p.className === 'string' ? p.className : ''))) continue;
              const opacity = chain.reduce((o, p) => o * +style(p).opacity, 1);
              if (opacity < .05) { if (painting) invisible.push([e, chain.find(p => +style(p).opacity < .05) || e]); continue; }
              const ink = rgba(s.color);
              if (ink && ink[3] > .5 && opacity > .6 && !/text/.test(s.webkitBackgroundClip || '') && s.webkitTextFillColor === s.color) {
                let back = null, blend = null, holder = null;
                for (const p of chain.concat(d.documentElement)) {
                  const ps = style(p); if (ps.backgroundImage !== 'none') {
                    // En un degradado opaco se compara con todos sus colores.
                    const stops = /^linear-gradient/.test(ps.backgroundImage) && !/url\(|rgba\(/.test(ps.backgroundImage) ? (ps.backgroundImage.match(/rgb\([^)]+\)/g) || []).map(rgba) : [];
                    if (stops.length) { blend = stops; holder = p; } break;
                  }
                  const c = rgba(ps.backgroundColor); if (c && c[3] > .95) { back = c; holder = p; break; }
                  if (c && c[3] > .05 || /absolute|fixed|sticky/.test(ps.position)) { back = null; break; }
                  if (p === d.documentElement) back = [255, 255, 255, 1];
                }
                const against = blend || (back ? [back] : []);
                if (against.length) { const a = light(ink), r = Math.max(...against.map(c => { const z = light(c); return (Math.max(a, z) + .05) / (Math.min(a, z) + .05); })); if (r < 2) pale.push([e, r, holder]); }
              }
              if (b.right > wide + 6 && b.left < wide && !chain.some(p => /auto|scroll|hidden|clip/.test(style(p).overflowX) && p !== d.body)) cut.push(e);
            }
            const groups = new Map();
            for (const [e, root] of invisible) { const key = root.parentElement || root; (groups.get(key) || groups.set(key, []).get(key)).push(e); }
            const hidden = e => parents(e).reduce((o, p) => o * +w.getComputedStyle(p).opacity, 1) < .05;
            let told = 0;
            for (const [root, all] of [...groups].slice(0, 15)) {
              if (told >= 5) break;
              // Puede estar esperando a entrar en pantalla: se vuelve a él y solo cuenta si sigue sin verse.
              let list = all.filter(hidden); if (!list.length) continue;
              for (let still = 0, i = 0; still < 6 && i < 30 && list.length; i++) {
                const first = list[0]; first.scrollIntoView({ block: 'center', behavior: 'instant' }); await wait(250);
                list = list.filter(hidden); still = list[0] === first ? still + 1 : 0;
              }
              if (!list.length) continue;
              told++;
              add(`Texto invisible (opacity 0) dentro de ${name(root)}: «${short(list.map(e => e.textContent).join(' · '))}». Suele faltar el script o la clase que lo muestra.`, size);
            }
            w.scrollTo({ top: 0, behavior: 'instant' }); await wait(60);
            for (const [e, r, holder] of pale.slice(0, 6)) add(`Texto casi ilegible en ${name(e)}: «${short(e.textContent)}» (contraste ${r.toFixed(1)}; mínimo 4,5)${cause(w, d, e, holder)}`, size);
            if (page(d).scrollWidth > wide + 6) {
              // El que más sobresale, sin contar lo que un contenedor ya recorta. Se nombra el elemento y dónde está.
              let far = null, edge = wide + 6;
              for (const e of d.body.querySelectorAll('*')) {
                const right = e.getBoundingClientRect().right; if (right <= edge || style(e).display === 'none' || style(e).position === 'fixed') continue;
                if (parents(e).slice(1).some(p => p !== d.body && /auto|scroll|hidden|clip/.test(style(p).overflowX))) continue;
                far = e; edge = right;
              }
              let extra = '';
              // Un adorno ::before o ::after también ensancha la página y no aparece entre los elementos.
              if (!far) for (const e of [d.body, ...d.body.querySelectorAll('*')]) for (const kind of ['::before', '::after']) {
                const s = w.getComputedStyle(e, kind); if (s.content === 'none' || s.content === 'normal' || s.position !== 'absolute' || s.display === 'none') continue;
                if (parents(e).some(p => p !== d.body && /auto|scroll|hidden|clip/.test(style(p).overflowX))) continue;
                let base = e; while (base.parentElement && style(base).position === 'static') base = base.parentElement;
                const m = s.transform.startsWith('matrix(') ? s.transform.slice(7).split(',').map(parseFloat) : [1, 0, 0, 1, 0, 0], size = parseFloat(s.width) || 0;
                const right = base.getBoundingClientRect().left + (parseFloat(s.left) || 0) + size * (1 + Math.abs(m[0])) / 2 + m[4];
                if (right > edge) { far = e; edge = right; extra = kind; }
              }
              const where = far && far.closest('header,footer,section,nav');
              add(`La página se desborda a lo ancho en una ventana de ${wide} px${far ? `: ${name(far)}${extra}${where && where !== far ? ' (en ' + name(where) + ')' : ''} llega hasta ${Math.round(edge)} px` : cut.length ? ': ' + name(cut[0]) : ''}.`, size);
            }

            for (const img of d.images) {
              const src = img.getAttribute('src');
              if (src && !/^data:/.test(src) && img.complete && !img.naturalWidth && style(img).display !== 'none') add(`Imagen que no carga: ${src}`, size);
            }
            for (const r of w.performance.getEntriesByType('resource')) if (r.responseStatus >= 400) add(`Archivo que no existe o falla (HTTP ${r.responseStatus}): ${decodeURI(r.name.replace(w.location.origin, ''))}`, size);

            const shown = e => style(e).display !== 'none' && style(e).visibility === 'visible';
            for (const e of d.querySelectorAll('header,nav,main,footer,section')) {
              if (!shown(e) || e.innerText.trim() || e.querySelector('img,svg,canvas,video,iframe,input,button,i') || style(e).backgroundImage !== 'none') continue;
              add(`Zona vacía: ${name(e)} no muestra nada.`, size);
            }
            if (!d.body.innerText.trim()) add('La página está en blanco.', size);
            for (const nav of d.querySelectorAll('nav')) {
              const items = [...nav.querySelectorAll('a')].filter(a => a.getClientRects().length);
              if (items.length > 2 && items.filter(a => style(a).color === 'rgb(0, 0, 238)' || style(a).color === 'rgb(85, 26, 139)').length > items.length / 2
                || [...nav.querySelectorAll('li')].filter(l => l.getClientRects().length && style(l).display === 'list-item' && style(l).listStyleType === 'disc').length > 2)
                add(`Menú sin estilos: ${name(nav)} se ve como una lista o enlaces sin formato. Compara sus clases con las del CSS y con una página que se vea bien.`, size);
            }
            for (const bar of d.querySelectorAll('header')) {
              const b = bar.getBoundingClientRect(); if (b.height < 20 || b.height > 300 || b.top > 5) continue;
              const out = texts.filter(e => bar.contains(e) && shown(e) && !parents(e).some(p => p !== bar && bar.contains(p) && /absolute|fixed/.test(style(p).position))).filter(e => { const t = e.getBoundingClientRect(); return t.height > 2 && t.width > 2 && (t.bottom > b.bottom + 5 || t.top < b.top - 5); });
              if (out.length) add(`Contenido que se sale de la cabecera: «${short(out.map(e => e.textContent).join(' · '))}».`, size);
            }
            for (const a of d.querySelectorAll('a[href^="#"]')) { const to = decodeURIComponent(a.getAttribute('href').slice(1)); if (to && to !== 'top' && !d.getElementById(to) && !d.getElementsByName(to).length) add(`Enlace a una sección que no existe: #${to}`, size); }
          }
          const page = d => d.scrollingElement || d.documentElement;

          // Una cabecera o un pie copiados de otra página suelen traer clases que este CSS no tiene.
          async function classes(w, d) {
            let css = [...d.querySelectorAll('style')].map(s => s.textContent).join('\n');
            for (const l of d.querySelectorAll('link[rel~=stylesheet]')) { try { const r = await Promise.race([fetch(l.href), wait(4000)]); if (!r || !r.ok) return; css += await r.text(); } catch { return; } }
            if (!css) return;
            const known = c => new RegExp('\\.' + c.replace(/[^\w-]/g, '\\$&') + '(?![\\w-])').test(css);
            for (const area of d.querySelectorAll('header,footer')) {
              const missing = [...new Set([area, ...area.querySelectorAll('*')].flatMap(e => typeof e.className === 'string' ? e.className.split(/\s+/).filter(Boolean) : []))].filter(c => !known(c) && !/^(js-|is-|bi-)/.test(c));
              if (area.className && typeof area.className === 'string' && missing.some(c => area.classList.contains(c)) || missing.length > 2)
                add(`${area.tagName === 'HEADER' ? 'Cabecera' : 'Pie'} con clases que no existen en el CSS: ${missing.slice(0, 8).join(', ')}. Usa la misma estructura que en una página que se vea bien o carga el CSS que las define.`, 'todas');
            }
          }

          async function links(w, d) {
            const origin = w.location.origin, seen = new Set();
            for (const a of d.querySelectorAll('a[href]')) {
              const u = new URL(a.href, w.location.href);
              // Solo páginas estáticas: pedir otra dirección podría cerrar sesión o borrar algo.
              if (u.origin !== origin || u.search || !/(\.html?|\/)$/i.test(u.pathname)) continue;
              seen.add(origin + u.pathname);
            }
            await Promise.all([...seen].slice(0, 60).map(async u => { try { const r = await fetch(u, { method: 'HEAD' }); if (r.status === 404) add(`Enlace a una página que no existe: ${u.slice(origin.length)}`, 'escritorio'); else if (r.ok) pages.add(u); } catch { } }));
          }

          (async () => {
            try {
              const ok = await look(1280, 800, 'escritorio') && await look(1024, 768, 'ventana mediana') && await look(390, 800, 'móvil');
              store[id] = ok ? { title, painted, pages: [...pages], problems: [...problems].slice(0, 25).map(([t, s]) => s.size === 3 || s.has('todas') ? t : `${t} (${[...s].join(' y ')})`) } : { failed: true };
            } catch (e) { store[id] = { failed: String(e) }; }
          })();
          return 'started';
        }
        """;
}
