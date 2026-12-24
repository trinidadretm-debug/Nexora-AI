---
name: react
description: "Crear o corregir componentes y páginas con React o Next.js: estado, efectos, datos y formularios."
---

# React y Next.js

**Antes de escribir:** versión de React, si es Next.js (carpeta `app` o `pages`) o Vite, y las bibliotecas de estado, datos y estilos que ya usa.

**Componentes**
- Pequeños y con una responsabilidad. Eleva el estado solo hasta donde haga falta.
- Lo que se puede calcular no va en `useState` ni en un efecto: se calcula al pintar.
- `useEffect` es para sincronizar con algo externo. Limpia siempre suscripciones, temporizadores y peticiones.
- Listas con `key` estable, no el índice si se pueden reordenar.
- `useMemo` y `useCallback` solo tras medir que hacen falta.

**Datos y formularios:** estados de carga, error y vacío. Cancela o ignora respuestas antiguas. Desactiva el envío mientras se procesa y muestra los errores junto al campo.

**Next.js con `app`:** componentes de servidor por defecto y `"use client"` solo en lo interactivo. Las variables `NEXT_PUBLIC_` son visibles para todos. Comprueba la sesión en cada acción de servidor y ruta, no solo en la página.

**Errores típicos:** cambiar el estado directamente, dependencias omitidas en efectos, bucles de renderizado, diferencias entre servidor y cliente (fechas, `window`), componentes definidos dentro de otros.

**Comprobar:** tipos, lint y compilación; después ábrelo con `server_start` y `panel_browser`, y mira la consola.

Sigue la versión y el estilo que ya usa el proyecto antes que estas recomendaciones. Si dudas de una API, consulta su documentación oficial con `web_search` y `web_fetch`.
