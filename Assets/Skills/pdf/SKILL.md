---
name: pdf
description: "Leer, unir, dividir, rellenar o crear archivos PDF."
---

# PDF

Comprueba primero si está la biblioteca: `python -c "import pypdf"`. Si falta, crea un entorno con `python -m venv .venv` e instálala ahí; si no hay Python, usa `app_install`. Escribe el código en un archivo `.py`, no en una sola línea.

- **Leer:** `pypdf` para texto; `pdfplumber` para tablas. Si una página sale vacía, probablemente está escaneada: hace falta OCR (Tesseract) o un modelo con visión.
- **Unir, dividir, girar:** `PdfReader` y `PdfWriter`.
- **Rellenar formularios:** lista los campos con `get_fields()` antes de escribir. No firmes ni marques aceptaciones por el usuario.
- **Crear:** `reportlab`, o escribe HTML e imprímelo con Edge: `msedge --headless --print-to-pdf=salida.pdf pagina.html`. Usa una tipografía con acentos y €.

Comprueba número de páginas y contenido del resultado. No reemplaces el original. No intentes romper contraseñas: pídesela al usuario solo para que abra el archivo.
