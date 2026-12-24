---
name: test
description: "Escribir o ampliar pruebas automáticas, también con desarrollo guiado por pruebas (TDD)."
---

# Pruebas

1. Detecta el marco y las convenciones con `project_detect` y leyendo dos pruebas existentes. No añadas otro marco si ya hay uno; si no hay ninguno, propón el habitual del lenguaje.
2. Enumera los comportamientos que importan: caso normal, límites, vacío o nulo, error esperado y el fallo que motivó el cambio.
3. Escribe pruebas por comportamiento, no por detalle interno. Nombre que diga qué debe pasar; una razón para fallar por prueba.
4. Usa datos reales y pequeños. Simula solo lo externo (red, reloj, pagos). Con MySQL usa `lab_start`, nunca la base del usuario.
5. Comprueba que cada prueba puede fallar: ejecútala antes del cambio o rompe el código un momento y restáuralo.

**TDD, si te lo piden:** prueba que falla → código mínimo para que pase → limpiar con todo en verde. Un comportamiento cada vez.

Si una prueba falla, no la cambies para que pase sin saber si el error está en el código. No dependas del orden, de esperas fijas ni de la fecha actual.
