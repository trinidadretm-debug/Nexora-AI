---
name: verify
description: "Comprobar de verdad que un cambio funciona ejecutando la aplicación, no solo leyendo el código."
---

# Verificar

1. Enumera qué debería notar el usuario tras el cambio.
2. Ejecuta las comprobaciones del proyecto: compilación, análisis y pruebas (`workspace_run_check`).
3. Usa la aplicación como lo haría una persona:
   - web: `server_start` con `{port}` y después `panel_browser` (abrir, rellenar, pulsar, capturar);
   - API: `http_request` con un caso correcto y otro erróneo;
   - consola: ejecuta el comando con datos reales;
   - escritorio: ábrela y mira la ventana, si tienes control gráfico.
4. Prueba también lo que podría haberse roto cerca, y un caso vacío o no válido.
5. Mira los registros y los errores de la página aunque parezca que va bien.
6. Si algo falla, corrígelo y repite desde el paso 2. Detén los servidores que abriste.

**Entrega:** qué comprobaste, con qué resultado, y qué no pudiste probar. No digas que funciona si no lo has visto funcionar.
