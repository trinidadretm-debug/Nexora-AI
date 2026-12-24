---
name: release-notes
description: "Redactar el registro de cambios o las notas de una versión a partir del historial de Git."
---

# Notas de versión

1. Encuentra la última etiqueta (`git describe --tags --abbrev=0`) y lee los commits y diferencias hasta ahora.
2. Quédate con lo que nota el usuario. Agrupa en **Novedades**, **Mejoras**, **Correcciones** y **Cambios que requieren acción**.
3. Escribe qué puede hacer ahora la persona, no el detalle interno. Una línea por punto.
4. Pon arriba lo que rompe compatibilidad, con los pasos para actualizar.
5. Propón el número: mayor si rompe algo, menor si añade funciones, parche si solo corrige.
6. Sigue el formato de `CHANGELOG.md` si existe.

No inventes: si un commit no se entiende, mira su diferencia. No crees etiquetas ni publiques sin permiso.
