---
name: database
description: "Diseñar tablas, escribir migraciones u optimizar consultas SQL sin arriesgar los datos."
---

# Base de datos

Trabaja en el laboratorio: `lab_start` (importa el `.sql` del proyecto) y `lab_sql`. No toques la base real del usuario salvo que lo pida.

**Diseño:** clave primaria en todas las tablas, claves foráneas con su acción al borrar, `NOT NULL` por defecto, restricciones únicas para las reglas de negocio, `utf8mb4`, decimales para dinero.

**Migraciones**
1. Usa la herramienta del proyecto. No edites migraciones ya aplicadas.
2. Cambios destructivos en dos pasos: añadir lo nuevo y copiar los datos; borrar lo viejo en otra versión.
3. Prueba subir y bajar con datos. Recomienda una copia de seguridad antes de producción.

**Consultas**
1. `EXPLAIN` antes y después. Crea índices para filtros, uniones y orden; en los compuestos, primero las columnas de igualdad.
2. Pide solo las columnas necesarias y evita consultas dentro de bucles.
3. Siempre parámetros, nunca concatenar valores.
4. Varios cambios que deben ir juntos, en una transacción. Antes de un `UPDATE` o `DELETE`, ejecuta el `SELECT` con el mismo `WHERE`.
