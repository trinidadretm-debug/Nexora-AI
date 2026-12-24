---
name: slides
description: "Crear o modificar presentaciones de PowerPoint (.pptx) claras y bien diseñadas."
---

# Presentaciones

Comprueba primero si está la biblioteca: `python -c "import pptx"`. Si falta, crea un entorno con `python -m venv .venv` e instálala ahí; si no hay Python, usa `app_install`. Escribe el código en un archivo `.py`, no en una sola línea. El paquete se instala como `python-pptx`.

1. Define público, duración y la idea que deben recordar. Escribe primero el guion: una línea por diapositiva.
2. El título de cada diapositiva es la conclusión, no el tema: «Las ventas subieron un 12 %», no «Ventas».
3. Una idea por diapositiva, 40 palabras como mucho; los detalles, a las notas.
4. Usa la plantilla del usuario si existe. Si no, formato 16:9, dos colores, cuerpo de 18 pt o más, márgenes iguales.
5. Gráficos nativos y editables, con el dato importante resaltado. Imágenes propias o de `image_generate` si está disponible.
6. Comprueba que nada se sale ni se solapa. Con LibreOffice o PowerPoint, exporta a imagen y mírala.
