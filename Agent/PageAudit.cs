using System.Text;
using System.Text.Json;

namespace NexoraAI.Agent;

/// <summary>
/// Mira una página local como la vería una persona, en tamaño de escritorio y de móvil, con sus dos temas y el menú abierto: la recorre entera y busca fallos que no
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

          const visible = (w, e) => { const s = w.getComputedStyle(e), b = e.getBoundingClientRect(); if (s.display === 'none' || s.visibility !== 'visible' || b.width < 2 || b.height < 2 || b.right <= 0 || b.left >= w.innerWidth || b.bottom <= 0 || b.top >= w.innerHeight) return false; for (let p = e; p; p = p.parentElement) if (+w.getComputedStyle(p).opacity < .05) return false; return true; };

          // Los tres tamaños se revisan a la vez, uno al lado de otro: de uno en uno se tardaba el triple.
          const sizes = [[1280, 800, 'escritorio'], [1024, 768, 'ventana mediana'], [390, 800, 'móvil']];
          const scale = Math.min(innerWidth / sizes.reduce((sum, [width]) => sum + width, 0), innerHeight / 800, 1);

          async function look(width, height, size, left) {
            const frame = document.createElement('iframe');
            // Tiene que verse en pantalla: fuera de ella no se disparan las animaciones de entrada.
            frame.style.cssText = `position:fixed!important;left:${left * scale}px;top:0;width:${width}px;height:${height}px;max-width:none;max-height:none;border:0;z-index:2147483647;background:#fff;transform-origin:0 0;transform:scale(${scale})`;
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
              if (size === 'escritorio') { await links(w, d); await classes(w, d); await slides(w, d); }
              // El otro tema de la web y el menú abierto: ahí se escondían textos ilegibles que nadie había mirado.
              const swap = otherTheme(d), menu = size === 'móvil' ? await openMenu(w, d, size) : null;
              if (menu) read(w, d, `${size}, menú abierto`, menu);
              if (swap) {
                // Sin transiciones: a mitad de una, el texto ya tiene el color nuevo y el fondo todavía no.
                const still = d.createElement('style'); still.textContent = '*,*::before,*::after{transition:none!important}'; d.head.append(still);
                swap.apply(); await wait(400);
                read(w, d, `${size}, tema ${swap.name}`, null);
                if (menu) read(w, d, `${size}, menú abierto, tema ${swap.name}`, menu);
                swap.undo(); still.remove();
              }
              return true;
            } finally { frame.remove(); }
          }

          // Contraste de un texto con el fondo que tiene detrás; null si se lee bien o no se puede saber.
          function faint(style, chain, e, d) {
            const s = style(e), ink = rgba(s.color);
            if (!ink || ink[3] <= .5 || chain.reduce((o, p) => o * +style(p).opacity, 1) <= .6 || /text/.test(s.webkitBackgroundClip || '') || s.webkitTextFillColor !== s.color) return null;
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
            const against = blend || (back ? [back] : []); if (!against.length) return null;
            const a = light(ink), r = Math.max(...against.map(c => { const z = light(c); return (Math.max(a, z) + .05) / (Math.min(a, z) + .05); }));
            return r < 2 ? [e, r, holder] : null;
          }
          const sayFaint = (w, d, size, list) => { for (const [e, r, holder] of list.slice(0, 6)) add(`Texto casi ilegible en ${name(e)}: «${short(e.textContent)}» (contraste ${r.toFixed(1)}; mínimo 4,5)${cause(w, d, e, holder)}`, size); };
          const ownText = e => [...e.childNodes].some(n => n.nodeType === 3 && n.data.trim().length > 1);
          const upTo = (e, d) => { const list = []; for (let p = e; p && p !== d.documentElement; p = p.parentElement) list.push(p); return list; };

          // Solo la legibilidad: de toda la página o de los enlaces de un menú recién abierto.
          function read(w, d, size, only) {
            const css = new Map(), style = e => css.get(e) || (css.set(e, w.getComputedStyle(e)), css.get(e));
            const all = only ? only.flatMap(e => [e, ...e.querySelectorAll('*')]) : [...d.body.querySelectorAll('*')];
            const list = [];
            for (const e of all.filter(e => ownText(e) && !/^(SCRIPT|STYLE|NOSCRIPT|TEMPLATE|OPTION|TITLE)$/.test(e.tagName) && !e.closest('svg,[aria-hidden=true],[hidden]')).slice(0, 3000)) {
              const s = style(e), b = e.getBoundingClientRect(); if (s.display === 'none' || s.visibility !== 'visible' || b.width < 2 || b.height < 2) continue;
              const chain = upTo(e, d);
              if (!only && chain.some(p => style(p).pointerEvents === 'none' || /slide|carousel-item|tab-pane|modal|dropdown|submenu|tooltip|toast|sr-only|visually-hidden|skip/i.test(typeof p.className === 'string' ? p.className : ''))) continue;
              const hit = faint(style, chain, e, d); if (hit) list.push(hit);
            }
            sayFaint(w, d, size, list);
          }

          // Webs con tema claro y oscuro: el atributo o la clase que usa su CSS para cambiarlo.
          function otherTheme(d) {
            let css = ''; const walk = rules => { for (const r of rules) { if (r.selectorText) css += r.selectorText + '\n'; if (r.styleSheet) { try { walk(r.styleSheet.cssRules); } catch { } } else if (r.cssRules && r.cssRules.length) walk(r.cssRules); } };
            for (const sheet of d.styleSheets) { try { walk(sheet.cssRules); } catch { } }
            const label = v => v === 'light' ? 'claro' : 'oscuro', roots = [d.documentElement, d.body];
            for (const attr of ['data-theme', 'data-bs-theme', 'data-color-scheme', 'data-mode']) {
              const known = new Set([...css.matchAll(new RegExp(`\\[${attr}=["']?(light|dark)["']?\\]`, 'g'))].map(m => m[1])); if (!known.size) continue;
              const root = roots.find(e => e.hasAttribute(attr)) || roots[0], before = root.getAttribute(attr);
              const next = before === 'dark' ? 'light' : before === 'light' ? 'dark' : [...known][0];
              return { name: label(next), apply: () => root.setAttribute(attr, next), undo: () => before === null ? root.removeAttribute(attr) : root.setAttribute(attr, before) };
            }
            const found = /(?:^|[\s,])(html|body|:root)?\.((dark|light)(?:-mode|-theme)?)(?=[\s,.:]|$)/m.exec(css); if (!found) return null;
            const [, , cls, kind] = found, has = roots.filter(e => e.classList.contains(cls)), targets = has.length ? has : found[1] === 'body' ? [d.body] : found[1] ? [d.documentElement] : roots;
            const flip = () => targets.forEach(e => e.classList.toggle(cls));
            return { name: label(has.length ? (kind === 'dark' ? 'light' : 'dark') : kind), apply: flip, undo: flip };
          }

          // Pulsa el botón del menú como en un móvil y devuelve los enlaces que aparecen.
          async function openMenu(w, d, size) {
            w.scrollTo({ top: 0, behavior: 'instant' });
            const looks = e => /burger|hamburg|menu-?(toggle|btn|button|icon)|nav(bar)?-?toggle|toggle-?(menu|nav)|(^|\s)(menú|menu)(\s|$)/i.test(`${e.id} ${typeof e.className === 'string' ? e.className : ''} ${e.getAttribute('aria-label') || ''} ${e.textContent.trim().slice(0, 20)}`);
            const button = [...d.querySelectorAll('button,[role=button]')].find(e => visible(w, e) && !e.closest('form') && !(e.tagName === 'A' && !/^#?$/.test(e.getAttribute('href') || '')) && looks(e)); if (!button) return null;
            const items = [...d.querySelectorAll('a[href],nav button')], before = new Set(items.filter(e => visible(w, e)));
            button.click(); await wait(700);
            const shown = items.filter(e => !before.has(e) && visible(w, e));
            if (!shown.length) {
              if ([...d.querySelectorAll('nav a[href]')].filter(e => !visible(w, e)).length > 1 && ![...before].some(e => e.closest('nav') && !visible(w, e))) add(`El botón del menú (${name(button)}) no muestra ningún enlace al pulsarlo.`, size);
              return null;
            }
            // Sin fondo propio, el texto del menú se mezcla con la página que tiene debajo.
            const links = shown.filter(e => e.tagName === 'A'), solid = p => { const s = w.getComputedStyle(p), c = rgba(s.backgroundColor); return s.backgroundImage !== 'none' || c && c[3] > .5 || (s.backdropFilter || 'none') !== 'none'; };
            const bare = links.filter(e => { const b = e.getBoundingClientRect(), x = b.left + b.width / 2, y = b.top + b.height / 2; let floats = false; for (let p = e; p && p !== d.body && p !== d.documentElement; p = p.parentElement) { const r = p.getBoundingClientRect(); if (solid(p) && r.left <= x && r.right >= x && r.top <= y && r.bottom >= y) return false; floats = floats || /absolute|fixed/.test(w.getComputedStyle(p).position); } return floats; });
            if (bare.length > 1 && bare.length > links.length / 2) add(`El menú abierto no tiene fondo: sus enlaces («${short(bare.map(e => e.textContent).join(' · '))}») se mezclan con la página de debajo.`, size);
            return shown;
          }

          // Diapositivas que son la misma imagen, aunque el archivo tenga otro nombre: el carrusel parece parado.
          async function slides(w, d) {
            const picture = e => { const m = /url\(["']?([^"')]+)/.exec(w.getComputedStyle(e).backgroundImage); if (m) return m[1]; const img = e.querySelector('img'); return img ? img.currentSrc || img.src : ''; };
            const print = async u => { try { const r = await Promise.race([fetch(u), wait(4000)]); if (!r || !r.ok) return u; const data = new Uint8Array(await r.arrayBuffer()); let h = 5381; for (const b of data) h = (h * 33 ^ b) >>> 0; return data.length + ':' + h; } catch { return u; } };
            const groups = new Map(); for (const e of d.querySelectorAll('[class*="slide"],.carousel-item')) if (e.parentElement && /(^|[\s_-])(slide|carousel-item)(\s|$)/.test(typeof e.className === 'string' ? e.className : '')) (groups.get(e.parentElement) || groups.set(e.parentElement, []).get(e.parentElement)).push(e);
            for (const [box, all] of [...groups].slice(0, 6)) {
              const list = all.filter(e => !/clone|duplicate/i.test(e.className)).slice(0, 12), urls = list.map(picture);
              if (list.length < 2 || urls.some(u => !u || new URL(u, w.location.href).origin !== w.location.origin && !u.startsWith('data:'))) continue;
              if (new Set(list.map(e => e.textContent.replace(/\s+/g, ' ').trim())).size > 1) continue;
              const prints = await Promise.all(urls.map(print)), repeated = prints.length - new Set(prints).size;
              if (repeated) add(`El carrusel ${name(box)} repite imagen: ${repeated + 1} de sus ${list.length} diapositivas son iguales (${[...new Set(urls)].slice(0, 4).map(u => u.startsWith('data:') ? 'imagen incrustada' : decodeURI(u.split('/').pop())).join(', ')}).`, 'todas');
            }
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
              const hit = faint(style, chain, e, d); if (hit) pale.push(hit);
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
            sayFaint(w, d, size, pale);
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
              let left = 0; const looks = sizes.map(([width, height, size]) => { const at = left; left += width; return look(width, height, size, at); });
              const ok = (await Promise.all(looks)).every(Boolean);
              // Se nombra dónde pasa, sin repetir los demás casos cuando ya falla a la vista en todos los tamaños.
              const where = s => { const plain = sizes.map(z => z[2]).filter(z => s.has(z)); if (s.has('todas') || plain.length === 3) return ''; const theme = /, (tema \S+)$/, others = [...s].filter(z => !plain.includes(z)); const themed = others.filter(z => sizes.some(k => z.startsWith(k[2] + ', tema '))); if (!plain.length && themed.length === 3) return ` (${theme.exec(themed[0])[1]})`; return ` (${(plain.length ? plain : others).join(' y ')})`; };
              store[id] = ok ? { title, painted, pages: [...pages], problems: [...problems].slice(0, 25).map(([t, s]) => t + where(s)) } : { failed: true };
            } catch (e) { store[id] = { failed: String(e) }; }
          })();
          return 'started';
        }
        """;
}
