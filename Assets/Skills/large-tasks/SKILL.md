---
name: large-tasks
description: "Hacer encargos grandes por etapas, sin perder lo pedido aunque el modelo tenga poco contexto."
---

# Encargos grandes por etapas

Úsala cuando el trabajo no quepa de una vez: una web entera, muchos archivos, una migración o un documento muy largo.

## 1. Entender y repartir
1. Lee el encargo entero y saca la lista de entregables: páginas, archivos, funciones, imágenes, documentos.
2. Repártelos en 4 a 10 etapas. Cada etapa termina en algo que funciona y se puede comprobar, y todo entregable pertenece a una.
3. Ordénalas por dependencia: estructura y configuración, piezas comunes, partes principales, detalles, imágenes, revisión final.
4. Regístralas con `plan_add`. Una buena etapa dice qué entrega: «hogar.html e industrial.html enlazadas y con su contenido», no «hacer páginas».

## 2. Hacer una etapa cada vez
1. Escribe sus pasos con `todo_write`.
2. Lee solo lo necesario: `fs_glob` y `code_outline` antes que archivos completos, y partes concretas de los grandes.
3. Escribe un archivo por llamada. Si es largo, crea primero el esqueleto y añade secciones con `workspace_edit_file`.
4. Comprueba la etapa: sintaxis, pruebas o la página abierta.
5. Ciérrala con `plan_complete` y sigue con la siguiente sin esperar.

No adelantes trabajo de otras etapas ni rehagas las cerradas, salvo que una comprobación falle.

## 3. Lo que no debe perderse
Nexora conserva el encargo y las etapas, y resume lo demás al cerrar cada una. Lo que otra etapa necesite saber debe estar en el proyecto, no en la conversación: rutas en el README, colores y datos en su archivo de configuración, decisiones en un comentario breve.

## 4. Con un modelo local
- Etapas más pequeñas: uno a tres archivos.
- Archivos de menos de unas 300 líneas.
- Si una llamada llega cortada, repítela con la mitad del contenido.
- Para revisar muchas partes usa `subagent_run` en lectura: cada subagente gasta su propio contexto. Con un solo modelo cargado no irá más rápido.
- Dos intentos fallidos de lo mismo: cambia de método o parte el problema.

## 5. Cierre
Compara los archivos reales con la lista de entregables. Di qué está hecho y comprobado, qué falta y por qué. No des por terminado un encargo con etapas abiertas.
