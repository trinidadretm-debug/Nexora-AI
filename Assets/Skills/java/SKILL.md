---
name: java
description: "Programar o corregir Java, también con Spring Boot, Maven o Gradle."
---

# Java

**Antes de escribir:** `pom.xml` o `build.gradle`, versión de Java y de Spring. Usa el envoltorio del proyecto: `.\mvnw.cmd` o `.\gradlew.bat`.

**Código**
- `record` para datos inmutables, `var` si el tipo es evidente, `switch` con expresiones y texto en bloque si la versión lo permite.
- `Optional` como valor de retorno, no como campo ni parámetro.
- `try-with-resources` para lo que se cierra. No te tragues excepciones: añade contexto y conserva la causa.
- `equals` y `hashCode` juntos. Textos con `equals`, nunca `==`.
- `BigDecimal` creado desde texto para dinero; `java.time` para fechas.

**Spring Boot**
- Inyección por constructor. Controlador fino, lógica en el servicio, acceso a datos en el repositorio.
- DTO con `@Valid`; no devuelvas entidades JPA directamente.
- `@Transactional` en el servicio. No actúa si el método se llama desde la misma clase.
- Vigila las consultas repetidas de relaciones perezosas: `join fetch` o `@EntityGraph`.
- Errores centralizados en `@RestControllerAdvice`.

**Errores típicos:** modificar una colección al recorrerla, `SimpleDateFormat` compartido, comparar `Integer` con `==`, hilos sin cerrar.

**Comprobar:** `mvnw test` o `gradlew test`, y arrancar la aplicación con el puerto en `--server.port`.

Sigue la versión y el estilo que ya usa el proyecto antes que estas recomendaciones. Si dudas de una API, consulta su documentación oficial con `web_search` y `web_fetch`.
