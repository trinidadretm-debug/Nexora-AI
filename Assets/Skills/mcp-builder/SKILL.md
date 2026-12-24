---
name: mcp-builder
description: "Crear un servidor MCP para que los agentes usen una API o un programa."
---

# Servidor MCP

1. Lee la documentación de la API y la versión actual del SDK oficial (TypeScript o Python) con `web_fetch`; cambia a menudo.
2. Diseña pocas herramientas que resuelvan tareas completas, no una por cada ruta de la API.
3. Cada herramienta: nombre claro con verbo, descripción que diga cuándo usarla, parámetros con tipo y descripción, y anotaciones de solo lectura o destructiva.
4. Respuestas cortas y útiles, con paginación. Los errores explican cómo corregir la llamada.
5. Claves por variables de entorno. Valida las entradas y limita rutas y dominios.
6. En stdio, la salida estándar es solo para el protocolo: los registros van a la de errores.
7. Pruébalo con `npx @modelcontextprotocol/inspector` y luego añádelo a Nexora en **Servidores MCP → +**.

**Entrega:** código, README con la configuración `mcp.json` y las pruebas realizadas.
