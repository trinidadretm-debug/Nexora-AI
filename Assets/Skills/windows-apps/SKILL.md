---
name: windows-apps
description: "Buscar y analizar las aplicaciones instaladas en el PC: versión, tamaño, firma, consumo, inicio y actualizaciones."
---

# Aplicaciones instaladas

1. **Buscar:** `app_list` con `search` y parte del nombre o del editor. `sort: size` para las más grandes, `sort: date` para las más recientes. Si no aparece, puede ser portátil: búscala con `terminal_run` en las carpetas que diga el usuario.
2. **Analizar:** `app_list` con `analyze`. Da carpeta, tamaño real, firma, procesos, arranque con Windows y servicios.
3. **Actualizaciones:** `app_list` con `updates`.
4. **Conocer una aplicación:** qué hace, si sigue mantenida o qué alternativas tiene, con `web_search` y su página oficial.
5. **Usarla:** ábrela con `computer_open` y sigue la habilidad `windows-control`.

**Interpretar con prudencia**
- Sin firma no significa peligrosa: muchos programas libres no la llevan. Una firma inválida o alterada sí merece atención.
- Si sospechas de un programa, explica el indicio concreto y propone analizarlo con Seguridad de Windows. No afirmes que es un virus sin prueba.
- No confundas componentes necesarios (Visual C++, .NET, controladores) con programas sobrantes.
- El tamaño declarado es aproximado y no incluye los datos del usuario.

**Cambios:** instalar con `app_install`. Actualizar con `winget upgrade --id <Id> --exact`. Desinstalar con `winget uninstall --id <Id> --exact`, solo si el usuario lo pide: nombra antes el programa exacto y avisa de que puede perder su configuración. Nunca borres a mano la carpeta de un programa.

**Entrega:** una tabla con lo que se preguntó y, si procede, recomendaciones ordenadas por utilidad. Distingue lo que has comprobado de lo que supones.
