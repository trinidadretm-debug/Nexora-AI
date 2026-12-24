---
name: commit
description: "Preparar y crear un commit de Git claro con los cambios actuales."
---

# Commit

1. `git_inspect` con status, diff y log para ver los cambios y el estilo de mensajes del proyecto.
2. Revisa lo que entra: nada de claves, `.env`, archivos generados ni pruebas temporales. Si ves una clave, para y avisa.
3. Si hay cambios sin relación entre sí, propón commits separados.
4. Añade los archivos por su nombre, no con `git add -A`.
5. Mensaje en el idioma y formato del repositorio. Primera línea de menos de 70 caracteres que diga qué cambia; cuerpo solo si hace falta explicar por qué.
6. Crea el commit y muestra el resultado con `git status`.

Si un gancho falla, corrige el motivo y crea el commit; no uses `--no-verify`. No hagas push, no reescribas commits anteriores y no cambies la configuración de Git salvo que te lo pidan.
