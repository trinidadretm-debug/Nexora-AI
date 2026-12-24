---
name: update-deps
description: "Actualizar dependencias del proyecto con seguridad, revisando cambios incompatibles."
---

# Actualizar dependencias

1. Parte de un estado limpio de Git con las pruebas en verde.
2. Lista lo atrasado y lo vulnerable: `npm outdated` y `npm audit`, `composer outdated`, `pip list --outdated`, `dotnet list package --outdated`.
3. Orden: vulnerables, parches, menores y, una por una, las mayores.
4. En cada versión mayor lee su guía de migración con `web_fetch` y busca en el proyecto lo que cambia.
5. Instala con el gestor del proyecto para conservar el archivo de bloqueo. Compila y prueba tras cada grupo.
6. Si algo se rompe y no es sencillo, vuelve a la versión anterior y anótalo.

No uses `--force` ni `--legacy-peer-deps` para ocultar conflictos.

**Entrega:** tabla con paquete, versión anterior, nueva y notas; y lo que queda pendiente con su motivo.
