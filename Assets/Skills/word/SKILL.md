---
name: word
description: "Crear, leer o modificar documentos de Word (.docx) con estilos y tablas."
---

# Documentos de Word

Comprueba primero si está la biblioteca: `python -c "import docx"`. Si falta, crea un entorno con `python -m venv .venv` e instálala ahí; si no hay Python, usa `app_install`. Escribe el código en un archivo `.py`, no en una sola línea. El paquete se instala como `python-docx`.

1. Parte de la plantilla o del documento existente si lo hay; así conservas la marca.
2. Usa estilos (`Heading 1`, `List Bullet`), no negrita y tamaño a mano: el índice depende de ellos.
3. Al modificar, cambia el texto dentro de los `runs` para no perder el formato. Un texto puede estar partido en varios.
4. Márgenes de 2,5 cm, una tipografía legible, tablas con encabezado repetido, número de página.
5. `python-docx` no gestiona el control de cambios: si el archivo lo usa, avisa antes de tocarlo.
6. Comprueba el resultado volviendo a leerlo. Si está Word o LibreOffice, conviértelo a PDF y míralo.

Guarda con otro nombre salvo que te pidan reemplazarlo.
