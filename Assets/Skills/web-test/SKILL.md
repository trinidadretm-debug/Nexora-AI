---
name: web-test
description: "Probar una web en el navegador: formularios, navegación, errores de consola y diseño."
---

# Probar una web

1. Levántala con `server_start` usando `{port}`. Si necesita MySQL, antes `lab_start`.
2. Abre con `panel_browser` y lee la página antes de pulsar: los números de elemento cambian tras cada acción.
3. Pasa `panel_browser` con `check`: recorre todas las páginas en escritorio y móvil y lista textos invisibles, menús sin estilo, zonas vacías, contraste, desbordes, imágenes y enlaces rotos. Corrige la causa, no cada síntoma, y repítelo hasta que salga limpio.
4. Recorre los flujos principales como una persona: entrar, crear, editar, borrar, buscar.
5. En cada formulario: datos correctos, vacío, no válidos, texto muy largo, acentos y doble envío.
6. Revisa enlaces, el botón atrás, recargar a mitad y los errores de la página y de `server_logs`.
7. Haz una captura de las pantallas importantes y mírala: textos cortados, solapes, contraste.
8. Detén los servidores al acabar.

Usa cuentas y datos de prueba. No envíes formularios de sitios reales ni hagas compras.

**Entrega:** tabla con flujo, resultado esperado, obtenido y pasos para repetir cada fallo.

## Sitios con varias páginas
- Una página nueva copia la cabecera, el menú y el pie de una página que ya se ve bien, no de otra sin comprobar.
- Abre cada página nueva y mira una captura antes de crear la siguiente: un error copiado se multiplica.
- Busca clases del HTML que no existan en el CSS, atributos `data-` que ningún script use, secciones vacías y enlaces a páginas que no existen.
- Con tema claro y oscuro, comprueba cada página en los dos, incluidos menú, botones y pie, y que el botón para cambiarlo esté en todas.
