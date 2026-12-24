---
name: accessibility
description: "Revisar y corregir la accesibilidad de una web según WCAG 2.2 AA."
---

# Accesibilidad

1. **Estructura:** un `h1`, encabezados en orden, `main`, `nav` y `button` de verdad en vez de `div` con clic. `lang` en la página.
2. **Teclado:** recorre todo con Tab. Foco visible, orden lógico, sin trampas; Esc cierra los diálogos y el foco vuelve a su sitio.
3. **Nombres:** cada campo con `label`, cada botón de icono con nombre, imágenes con `alt` útil o vacío si decoran.
4. **Contraste:** 4,5:1 en texto y 3:1 en texto grande y controles. La información no depende solo del color.
5. **Formularios:** errores en texto junto al campo y anunciados (`aria-describedby`, `role="alert"`).
6. **Movimiento y tamaño:** funciona con zoom al 200 % y respeta `prefers-reduced-motion`. Objetivos de 24 px como mínimo.
7. ARIA solo cuando el HTML no basta.

Comprueba con `panel_browser` y corrige primero lo que impide usar la página. Indica lo que requiere probar con un lector de pantalla real.
