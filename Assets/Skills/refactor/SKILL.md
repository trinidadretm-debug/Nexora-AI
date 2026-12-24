---
name: refactor
description: "Reorganizar código existente (renombrar, extraer, dividir archivos) conservando su comportamiento."
---

# Refactorización segura

1. Escribe en una frase qué problema resuelve el cambio de estructura. Si no lo hay, no lo hagas.
2. Localiza todos los usos con `code_find_symbol` y `fs_regex_search`, incluidos textos, plantillas, rutas y configuración.
3. Si falta cobertura, añade primero pruebas que describan el comportamiento actual.
4. Avanza por pasos que compilen: crear lo nuevo, mover los usos, borrar lo viejo. Comprueba en cada paso.
5. No mezcles correcciones ni funciones nuevas. Si encuentras un error, anótalo para el final.
6. Cambios en una API pública o en datos guardados: pregunta antes si hay que mantener compatibilidad.

**Entrega:** estructura anterior y nueva, comprobaciones realizadas y errores encontrados sin tocar.
