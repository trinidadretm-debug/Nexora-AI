---
name: pr
description: "Preparar la rama y crear una pull request en GitHub con una descripción útil."
---

# Pull request

1. Comprueba rama, commits y diferencias con la rama base: `git log base..HEAD` y `git diff base...HEAD`. La descripción debe cubrir todos los commits, no solo el último.
2. Si estás en la rama principal, crea una rama con un nombre descriptivo.
3. Ejecuta las pruebas antes de publicar.
4. Escribe:
   - título breve con el resultado;
   - **Qué cambia y por qué**, en dos a cinco frases;
   - **Cómo se comprobó**, con pasos que otra persona pueda repetir;
   - riesgos o puntos que conviene mirar.
5. Enseña título, descripción y rama de destino, y pide el visto bueno con `ask_user`, salvo que ya te lo hayan dado. Publicar es visible para otras personas.
6. `git push -u origin rama` y `gh pr create`. Pasa la descripción en un archivo con `--body-file`. Devuelve el enlace.

No fusiones, no fuerces el push y no actives la fusión automática sin que te lo pidan. Si falta `gh` o la sesión, explica cómo iniciarla: el usuario introduce sus credenciales.
