---
name: web-test
description: "Probar una web en el navegador: formularios, navegación, errores de consola y diseño."
---

# Probar una web

1. Levántala con `server_start` usando `{port}`. Si necesita MySQL, antes `lab_start`.
2. Abre con `panel_browser` y lee la página antes de pulsar: los números de elemento cambian tras cada acción.
3. Recorre los flujos principales como una persona: entrar, crear, editar, borrar, buscar.
4. En cada formulario: datos correctos, vacío, no válidos, texto muy largo, acentos y doble envío.
5. Revisa enlaces, el botón atrás, recargar a mitad y los errores de la página y de `server_logs`.
6. Haz una captura de las pantallas importantes y mírala: textos cortados, solapes, contraste.
7. Detén los servidores al acabar.

Usa cuentas y datos de prueba. No envíes formularios de sitios reales ni hagas compras.

**Entrega:** tabla con flujo, resultado esperado, obtenido y pasos para repetir cada fallo.
