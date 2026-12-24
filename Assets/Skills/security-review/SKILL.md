---
name: security-review
description: "Buscar vulnerabilidades en el código propio o en los cambios pendientes y proponer correcciones."
---

# Revisión de seguridad

1. Dibuja las entradas (formularios, API, archivos, cabeceras, variables) y los destinos sensibles (SQL, comandos, archivos, HTML, red, sesiones).
2. Sigue cada dato no fiable hasta su destino y comprueba:
   - inyección SQL, de comandos y de plantillas; XSS; rutas con `..`; SSRF; deserialización;
   - autenticación y, sobre todo, autorización: ¿puede un usuario acceder al registro de otro cambiando un id?;
   - CSRF, redirecciones abiertas, subida de archivos;
   - contraseñas sin un hash adecuado, claves en el repositorio, datos privados en registros;
   - dependencias vulnerables: `npm audit`, `composer audit`, `pip-audit` o `dotnet list package --vulnerable`.
3. Confirma que cada hallazgo es alcanzable. Para probarlo usa solo el proyecto local, nunca servidores ajenos.

No muestres el valor de las claves que encuentres: indica archivo y línea, y recomienda cambiarlas.

**Entrega:** hallazgos ordenados por gravedad con `archivo:línea`, cómo se aprovecha, impacto y corrección. Corrige solo si te lo piden. Aclara que no sustituye una auditoría profesional.
