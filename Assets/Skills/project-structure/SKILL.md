---
name: project-structure
description: "Organizar un proyecto nuevo o seguir la estructura de carpetas y archivos que dio el usuario."
---

# Estructura del proyecto

## Si el usuario dio una estructura
Es obligatoria, no una sugerencia.
1. Cópiala entera a `todo_write`, agrupada por bloques: páginas, estilos, código, imágenes, documentación.
2. Usa exactamente sus nombres, mayúsculas, extensiones y niveles. No añadas carpetas, no fusiones archivos y no cambies `hogar.html` por `home.html`.
3. Crea cada archivo con contenido real y conectado: enlazado en el menú, importado y con sus rutas correctas. Un archivo vacío o de relleno no cuenta.
4. Si algo es contradictorio o técnicamente imposible, pregunta con `ask_user`; no lo cambies en silencio.
5. Antes de terminar, compara la lista con `fs_glob` y abre las páginas para comprobar que ningún enlace, estilo o imagen falla.

## Si no la dio
**Proyecto existente:** respeta su organización. Coloca lo nuevo donde estaría lo parecido.

**Proyecto nuevo:** decide la organización antes de escribir, resúmela en pocas líneas y síguela. Punto de partida según el tipo:

| Tipo | Organización |
|---|---|
| Web estática | páginas en la raíz; `assets/css`, `assets/js`, `assets/images/<tema>`, `assets/icons`; `favicon.svg`, `sitemap.xml`, `robots.txt`, `README.md` |
| PHP sin marco | `public/` (lo único visible: `index.php`, `assets/`), `src/`, `config/`, `templates/`, `database/`, `tests/` |
| React o Vite | `src/pages`, `src/components`, `src/features/<tema>`, `src/services`, `src/hooks`, `src/styles`, `public/` |
| API | `src/routes`, `src/controllers`, `src/services`, `src/models`, `src/middleware`, `config/`, `tests/` |
| Python | `src/<paquete>/`, `tests/`, `pyproject.toml`, `README.md` |
| Android | paquetes por función: `ui/<pantalla>`, `data`, `domain`; textos en `res/values/strings.xml` |
| Laravel, Next.js, Django, Flutter, .NET | la que crea su propio generador; no inventes otra |

**Reglas**
- Una responsabilidad por archivo. Si uno pasa de unas 400 líneas o mezcla temas, divídelo.
- En la raíz, solo lo que las herramientas esperan ahí.
- Nombres claros, en un mismo idioma y estilo: `kebab-case` en webs, lo habitual de cada lenguaje en el resto.
- Lo repetido (cabecera, pie, datos de contacto, colores) en un solo lugar.
- Secretos fuera del código: `.env` ignorado por git y `.env.example` sin valores.
- Proporcionada: un script pequeño no necesita diez carpetas.

## Entrega
Árbol final real, qué contiene cada parte y, si lo pedido no se pudo completar, qué falta y por qué.
