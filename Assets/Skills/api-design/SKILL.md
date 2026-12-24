---
name: api-design
description: "Diseñar o implementar una API REST coherente, validada y documentada."
---

# API REST

1. Sigue las convenciones que ya tenga el proyecto. Si es nueva, define recursos, campos y quién puede hacer qué.
2. Rutas con sustantivos en plural y métodos con su sentido: GET no modifica, PUT y DELETE se pueden repetir.
3. Códigos: 200/201/204, 400 petición mal formada, 401 sin sesión, 403 sin permiso, 404, 409 conflicto, 422 datos no válidos. Nunca 200 con un error dentro.
4. Un único formato de error con código, mensaje y campo. Sin trazas internas.
5. Valida todo en el servidor y comprueba que el recurso pertenece a quien lo pide.
6. Listas siempre con paginación y un máximo. Fechas ISO 8601 en UTC; dinero en la unidad mínima o decimal, nunca coma flotante.
7. Los cambios incompatibles van en una versión nueva.
8. Prueba cada ruta con `http_request`: caso correcto, no válido y sin permiso. Documenta con ejemplos o actualiza el OpenAPI.
