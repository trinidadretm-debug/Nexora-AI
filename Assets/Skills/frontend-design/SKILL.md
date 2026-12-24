---
name: frontend-design
description: "Diseñar o mejorar la interfaz de una web o aplicación con un aspecto cuidado y propio."
---

# Diseño de interfaz

1. Antes de programar, decide: para quién es, qué debe hacer primero y qué carácter tiene. Si el proyecto ya tiene estilo, síguelo.
2. Elige un sistema corto y respétalo con variables CSS: dos tipografías como mucho, un color principal, neutros con un matiz, escala de tamaños y de espacios.
3. Jerarquía: una acción principal por pantalla; lo secundario pesa menos. El espacio separa mejor que las cajas.
4. Evita lo genérico: degradado morado, tres tarjetas iguales con iconos, emojis como iconos, todo centrado, sombras en todo. Usa textos reales del tema, no «Lorem ipsum».
5. Diseña todos los estados: vacío, cargando, error, texto largo, foco, desactivado.
6. Móvil primero: sin desplazamiento horizontal a 360 px, zonas táctiles de 44 px. Contraste mínimo 4,5:1 y respeto a `prefers-reduced-motion`.
7. Si hace falta una ilustración y está disponible, usa `image_generate`.
8. Mírala con `panel_browser` (captura), critícala como lo haría un diseñador y corrige al menos una vez.
