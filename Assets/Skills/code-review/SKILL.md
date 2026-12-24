---
name: code-review
description: "Revisar cambios o código en busca de errores reales antes de darlos por buenos."
---

# Revisión de código

1. Delimita qué se revisa. Sin indicación, los cambios sin confirmar: `git_inspect` con status y diff. Si no hay cambios, pregunta por el archivo o la rama.
2. Lee cada archivo tocado completo y los usos de lo que cambia (`code_find_symbol`). Un diff aislado engaña.
3. Busca, por este orden:
   - resultados incorrectos: condiciones invertidas, límites, nulos, orden de operaciones, concurrencia;
   - datos perdidos, recursos sin cerrar y errores que se tragan;
   - entradas externas sin validar y permisos;
   - contratos rotos con quien llama a ese código;
   - normas del proyecto (`AGENTS.md`) y pruebas que faltan para lo que cambió.
4. Verifica cada sospecha antes de escribirla: sigue el flujo o reprodúcela. Si no puedes explicar con qué entrada falla, descártala.

No modifiques archivos salvo que te lo pidan. No informes de gustos de estilo.

**Entrega:** los hallazgos del más grave al menos grave, cada uno con `archivo:línea`, qué falla, con qué datos y la corrección propuesta. Si no hay ninguno, dilo y explica qué miraste.
