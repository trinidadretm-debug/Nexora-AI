---
name: excel
description: "Crear, leer, limpiar o modificar hojas de cálculo Excel (.xlsx) y CSV."
---

# Hojas de cálculo

Comprueba primero si está la biblioteca: `python -c "import openpyxl"`. Si falta, crea un entorno con `python -m venv .venv` e instálala ahí; si no hay Python, usa `app_install`. Escribe el código en un archivo `.py`, no en una sola línea.

1. No modifiques el original: guarda una copia con otro nombre, salvo que te lo pidan.
2. Al leer, mira hojas, encabezados, tipos y filas vacías antes de calcular. En CSV detecta separador y codificación (`;` y coma decimal son habituales en español).
3. Usa fórmulas de Excel para lo que deba recalcularse; los supuestos, en celdas aparte. `openpyxl` escribe en inglés: `=SUM(A1:A9)`.
4. Formato: encabezado en negrita y fijo, ancho de columnas, números y fechas con su formato. Los identificadores con ceros delante, como texto.
5. `openpyxl` no calcula fórmulas y puede perder gráficos o macros al guardar: avisa si el archivo los tiene.
6. Vuelve a abrir el resultado y comprueba filas, totales y que no haya `#REF!` ni `#DIV/0!`.

**Entrega:** ruta del archivo, qué contiene y qué filas dudosas encontraste.
