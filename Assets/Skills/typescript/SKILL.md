---
name: typescript
description: "Programar o corregir JavaScript y TypeScript, también en Node.js: módulos, APIs, asincronía y tipos."
---

# JavaScript y TypeScript

**Antes de escribir:** lee `package.json` y `tsconfig.json`. Usa el gestor del archivo de bloqueo: `package-lock.json` → npm, `pnpm-lock.yaml` → pnpm, `yarn.lock` → yarn, `bun.lock` → bun. Mira si el proyecto usa ESM o CommonJS y no los mezcles.

**Código**
- En TypeScript, `strict`. `unknown` en lugar de `any`; uniones con un campo discriminante en vez de muchos opcionales.
- Los tipos no validan en ejecución: comprueba lo que llega de fuera (formularios, API, `JSON.parse`) con Zod o a mano.
- `const` por defecto, `===`, `??` para valores ausentes (`||` también descarta `0` y `""`).
- Tareas independientes con `Promise.all`; ninguna promesa sin `await` ni `catch`.
- `fetch` no falla con un 404: revisa `response.ok` y pon un límite con `AbortSignal.timeout`.

**Errores típicos**
- `forEach` con `async`: no espera. Usa `for...of` o `Promise.all`.
- `sort()` ordena números como texto y modifica el original.
- `new Date("2026-01-05")` es UTC y puede mostrar el día anterior.
- Escuchas y temporizadores que no se retiran.
- `innerHTML` con datos del usuario.

**Comprobar:** `npx tsc --noEmit`, el lint, las pruebas y la compilación del `package.json`. Sin TypeScript, `node --check archivo.js` y ejecutarlo.

Sigue la versión y el estilo que ya usa el proyecto antes que estas recomendaciones. Si dudas de una API, consulta su documentación oficial con `web_search` y `web_fetch`.
