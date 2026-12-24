---
name: docker
description: "Crear o corregir Dockerfile y docker compose para desarrollar o desplegar el proyecto."
---

# Docker

1. Comprueba con `docker version` que está instalado y en marcha. Si no, dilo: puedes preparar los archivos, pero no probarlos.
2. **Dockerfile:** imagen oficial con versión fija, construcción en varias etapas, dependencias antes que el código para aprovechar la caché, usuario sin privilegios y `HEALTHCHECK`.
3. `.dockerignore` con `.git`, `node_modules`, `.env` y resultados de compilación.
4. **Compose:** volúmenes con nombre para los datos, `depends_on` con comprobación de salud, puertos en `127.0.0.1` y poco comunes (9000 en adelante).
5. Claves por variables de entorno o secretos; nunca dentro de la imagen. Añade `.env.example` sin valores reales.
6. Prueba: construir, arrancar, abrir la app y leer los registros. Para con `docker compose down`.

No ejecutes `down -v`, `system prune` ni borres volúmenes sin permiso: se pierden datos.
